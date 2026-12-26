using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Controls;

namespace ClassManager.App.ViewModels;

/// <summary>
/// 点名页 ViewModel：模式 / 统计 / 名单行 / 搜索 / 结果 / 重置 / 统计弹窗。
/// </summary>
public sealed partial class RollCallViewModel : ObservableObject
{
    private readonly IShell _shell;
    private readonly IRollCallService _roll;

    /// <summary>名单行集合。</summary>
    public ObservableCollection<StudentRow> Students { get; } = new();

    /// <summary>过滤后的视图（按 SearchText 模糊匹配，忽略大小写）。</summary>
    public ICollectionView FilteredStudents { get; }

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private RollCallMode _mode = RollCallMode.Random;

    [ObservableProperty]
    private string _resultText = "等待点名...";

    /// <summary>是否已有一次点名结果（用于结果区「大屏」样式与空态切换）。</summary>
    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private int _total;

    [ObservableProperty]
    private int _called;

    [ObservableProperty]
    private int _remaining;

    [ObservableProperty]
    private double _completionPercent;

    private readonly ISettingsService _settings;
    private readonly Func<int, CancellationToken, Task> _delay;
    private CancellationTokenSource? _animation;
    private string _settledText = "等待点名...";
    private bool _settledHasResult;
    public event EventHandler? ResultRevealed;
    public IReadOnlyList<RollEffectMode> EffectModes { get; } = Enum.GetValues<RollEffectMode>();
    [ObservableProperty] private RollEffectMode _effectMode;
    [ObservableProperty] private bool _soundEnabled;
    [ObservableProperty] private bool _isRolling;
    [ObservableProperty] private StudentRow? _currentStudent;
    [ObservableProperty] private bool _followResult = true;
    public bool CanRoll => HasData && !IsRolling;
    public string RollButtonText => IsRolling ? "正在点名…" : Mode switch
    { RollCallMode.Sequential => "顺序点名", RollCallMode.UncalledOnly => "点未点名学生", _ => "随机点名" };

    partial void OnIsRollingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRoll));
        OnPropertyChanged(nameof(RollButtonText));
        RollCommand.NotifyCanExecuteChanged();
    }
    partial void OnEffectModeChanged(RollEffectMode value)
    { if (_settings is not null) { _settings.Current.RollEffect = value; _settings.Save(); } }
    partial void OnSoundEnabledChanged(bool value)
    { if (_settings is not null) { _settings.Current.RollSound = value; _settings.Save(); } }

    public RollCallViewModel(IShell shell) : this(shell, AppServices.RollCall, AppServices.Settings) { }
    public RollCallViewModel(IShell shell, IRollCallService roll, ISettingsService settings,
        Func<int, CancellationToken, Task>? delay = null)
    {
        _shell = shell;
        _roll = roll;
        _settings = settings;
        _delay = delay ?? ((milliseconds, ct) => Task.Delay(milliseconds, ct));
        _effectMode = settings.Current.RollEffect;
        _soundEnabled = settings.Current.RollSound;

        FilteredStudents = CollectionViewSource.GetDefaultView(Students);
        FilteredStudents.Filter = FilterPredicate;

        AppServices.RosterImported += OnRosterImported;

        // 悬浮球点名后，把页面上的「已点」标记刷一遍
        AppServices.RollCallChanged += OnRollCallChangedExternally;
        LoadFromService();
    }

    /// <summary>是否有名单数据（按名单人数判断：全员 tag=0 时名单仍在，只是没有可抽的人）。</summary>
    public bool HasData => _roll.Students.Count > 0;

    /// <summary>模式文案（供界面辅助说明）。</summary>
    public string ModeHint => Mode switch
    {
        RollCallMode.Random => "随机抽取，允许重复点到",
        RollCallMode.Sequential => "按名单顺序依次点，点完从头开始",
        _ => "只从未点到的学生中抽取",
    };

    partial void OnSearchTextChanged(string value) => FilteredStudents.Refresh();

    partial void OnModeChanged(RollCallMode value)
    {
        CancelAnimation();
        _roll.Mode = value;
        OnPropertyChanged(nameof(RollButtonText));
        OnPropertyChanged(nameof(ModeHint));
    }

    partial void OnTotalChanged(int value)
    { OnPropertyChanged(nameof(HasData)); OnPropertyChanged(nameof(CanRoll)); RollCommand.NotifyCanExecuteChanged(); }

    [RelayCommand]
    private Task Import() => _shell.ImportRosterAsync();

    [RelayCommand(CanExecute = nameof(CanRoll))]
    private async Task RollAsync()
    {
        if (!CanRoll) return;
        using var animation = new CancellationTokenSource();
        _animation = animation;
        IsRolling = true;
        try
        {
            var animated = EffectMode != RollEffectMode.None && (Application.Current is null || UiMotion.Enabled);
            if (animated && Mode != RollCallMode.Sequential)
            {
                var called = _roll.History.Select(r => r.StudentName).ToHashSet(StringComparer.Ordinal);
                var candidates = BuildCandidates(called);
                if (candidates.Count == 0)
                {
                    var allCalled = _roll.IsAllCalled;
                    _shell.ShowToast(allCalled ? "点名完成" : "没有可抽取的学生",
                        allCalled ? "所有学生都已点到！" : "名单里没有可被抽到的学生（tag 均为 0）",
                        ControlAppearance.Info);
                    return;
                }
                CurrentStudent = null;
                var intervals = EffectMode == RollEffectMode.Lively ? new[] { 30, 35, 45, 55, 70, 90, 120, 160 } : new[] { 35, 45, 60, 85, 110, 140 };
                foreach (var interval in intervals)
                {
                    animation.Token.ThrowIfCancellationRequested();
                    ResultText = candidates[Random.Shared.Next(candidates.Count)].Name;
                    HasResult = true;
                    await _delay(interval, animation.Token);
                }
            }
            animation.Token.ThrowIfCancellationRequested();
            // 候选快切不操作真实记录，动画结束只提交一次。
            _roll.Mode = Mode;
            var result = _roll.Roll();
            if (result is null)
            {
                var allCalled = _roll.IsAllCalled;
                _shell.ShowToast(allCalled ? "点名完成" : "没有可抽取的学生",
                    allCalled ? "所有学生都已点到！" : "名单里没有可被抽到的学生（tag 均为 0）",
                    ControlAppearance.Info);
                return;
            }
            _settledText = result.Student.Name;
            _settledHasResult = true;
            ResultText = _settledText;
            HasResult = true;
            RefreshCalledStates();
            UpdateStats();
            CurrentStudent = Students.FirstOrDefault(s => s.Name == result.Student.Name);
            if (FollowResult && CurrentStudent is not null && !FilteredStudents.Contains(CurrentStudent)) SearchText = string.Empty;
            _shell.SetStatus($"点到: {result.Student.Name} - {result.Timestamp:HH:mm:ss}");
            ResultRevealed?.Invoke(this, EventArgs.Empty);
            if (SoundEnabled) { try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ResultText = _settledText;
            HasResult = _settledHasResult;
            if (_settledHasResult && CurrentStudent is null) CurrentStudent = Students.FirstOrDefault(s => s.Name == _settledText);
            if (ReferenceEquals(_animation, animation)) { _animation = null; IsRolling = false; }
        }
    }

    public void CancelAnimation() => _animation?.Cancel();

    [RelayCommand]
    private async Task ResetRoll()
    {
        if (!HasData)
        {
            return;
        }

        var confirm = new Wpf.Ui.Controls.MessageBox
        {
            Title = "确认重置",
            Content = "确定要重置所有点名记录吗？",
            PrimaryButtonText = "是",
            CloseButtonText = "否",
        };

        var result = await confirm.ShowDialogAsync();
        if (result != Wpf.Ui.Controls.MessageBoxResult.Primary)
        {
            return;
        }

        CancelAnimation();
        _roll.Reset();
        _settledText = "等待点名...";
        _settledHasResult = false;
        CurrentStudent = null;
        ResultText = "等待点名...";
        HasResult = false;
        RefreshCalledStates();
        UpdateStats();
        _shell.SetStatus("点名记录已重置");
        _shell.ShowToast("已重置", "点名记录已清空", ControlAppearance.Success);
    }

    [RelayCommand]
    private void ShowStats()
    {
        if (!HasData)
        {
            _shell.ShowToast("提示", "没有学生数据", ControlAppearance.Caution);
            return;
        }

        var window = new RollCallStatsWindow(_roll)
        {
            Owner = Application.Current?.MainWindow,
        };
        window.ShowDialog();
    }

    [RelayCommand]
    private void ClearResult()
    {
        CancelAnimation();
        _settledText = "等待点名...";
        _settledHasResult = false;
        CurrentStudent = null;
        ResultText = "等待点名...";
        HasResult = false;
    }

    private void OnRosterImported(object? sender, ImportResult result)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            CancelAnimation();
            _settledText = "等待点名...";
            _settledHasResult = false;
            CurrentStudent = null;
            ResultText = _settledText;
            HasResult = false;
            LoadFromService();
        });
    }

    private void LoadFromService()
    {
        Students.Clear();
        var index = 1;
        foreach (var student in _roll.Students)
        {
            Students.Add(new StudentRow(index++, student.Name, student.Score));
        }

        UpdateStats();
    }

    /// <summary>外部（悬浮球）点了名，刷新一次页面状态。</summary>
    private void OnRollCallChangedExternally()
    {
        try
        {
            CancelAnimation();
            if (_roll.History.LastOrDefault() is { } latest)
            {
                _settledText = latest.StudentName;
                _settledHasResult = true;
                ResultText = _settledText;
                HasResult = true;
                CurrentStudent = Students.FirstOrDefault(s => s.Name == latest.StudentName);
                ResultRevealed?.Invoke(this, EventArgs.Empty);
            }
            else ClearResult();
            RefreshCalledStates();
            UpdateStats();
        }
        catch
        {
            // 页面可能还没准备好
        }
    }

    private void RefreshCalledStates()
    {
        var calledNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in _roll.History)
        {
            calledNames.Add(record.StudentName);
        }

        foreach (var row in Students)
        {
            row.IsCalled = calledNames.Contains(row.Name);
        }
    }

    /// <summary>滚动动画里出现的候选名单（与 RollCallService 的抽取规则保持一致：tag=0 不进常规候选）。</summary>
    private List<Student> BuildCandidates(HashSet<string> called)
    {
        if (Mode == RollCallMode.UncalledOnly)
        {
            var uncalled = _roll.Students.Where(s => !called.Contains(s.Name)).ToList();
            var normal = uncalled.Where(s => s.Tag != 0).ToList();
            return normal.Count > 0 ? normal : uncalled;
        }

        return _roll.Students.Where(s => s.Tag != 0).ToList();
    }

    private void UpdateStats()
    {
        var state = _roll.State;
        Total = state.Total;
        Called = state.Called;
        Remaining = state.Remaining;
        CompletionPercent = state.CompletionPercent;
        OnPropertyChanged(nameof(HasData));
    }

    private bool FilterPredicate(object obj)
    {
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            return true;
        }

        return obj is StudentRow row
            && row.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }
}
