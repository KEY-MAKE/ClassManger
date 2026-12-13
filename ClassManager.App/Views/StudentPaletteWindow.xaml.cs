using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Wpf.Ui.Controls;

namespace ClassManager.App.Views;

/// <summary>独立名单浮窗：继续用跨窗口拖拽；过滤随排座、清空和撤销实时更新。</summary>
public partial class StudentPaletteWindow : FluentWindow
{
    private readonly IEnumerable<StudentChip> _source;
    private readonly ICollectionView _view;
    private readonly HashSet<StudentChip> _observed = new();
    private Point _dragStart;
    private bool _dragArmed;
    private bool _refreshQueued;
    private bool _placementQueued;

    public StudentPaletteWindow(IEnumerable<StudentChip> chips, ICommand? undoCommand = null)
    {
        _source = chips;
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(chips);
        _view.Filter = item => item is StudentChip chip
            && (UnseatedOnly.IsChecked != true || !chip.IsSeated)
            && (string.IsNullOrWhiteSpace(SearchBox.Text) || chip.Name.Contains(SearchBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        ChipList.ItemsSource = _view;
        if (chips is INotifyCollectionChanged collection) CollectionChangedEventManager.AddHandler(collection, OnCollectionChanged);
        ObserveChips();
        if (undoCommand is not null) InputBindings.Add(new KeyBinding(undoCommand, Key.Z, ModifierKeys.Control));
        Loaded += (_, _) => WindowPlacement.KeepVisible(this);
        LocationChanged += (_, _) =>
        {
            if (_placementQueued || !IsLoaded) return;
            _placementQueued = true;
            Dispatcher.BeginInvoke(() => { _placementQueued = false; WindowPlacement.KeepVisible(this); }, DispatcherPriority.Background);
        };
        Closed += (_, _) =>
        {
            if (_source is INotifyCollectionChanged changes) CollectionChangedEventManager.RemoveHandler(changes, OnCollectionChanged);
            foreach (var chip in _observed) PropertyChangedEventManager.RemoveHandler(chip, OnChipChanged, nameof(StudentChip.IsSeated));
        };
        RefreshFilter();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) { ObserveChips(); QueueRefresh(); }
    private void ObserveChips()
    {
        foreach (var old in _observed.Except(_source).ToList())
        { PropertyChangedEventManager.RemoveHandler(old, OnChipChanged, nameof(StudentChip.IsSeated)); _observed.Remove(old); }
        foreach (var chip in _source.Except(_observed).ToList())
        { PropertyChangedEventManager.AddHandler(chip, OnChipChanged, nameof(StudentChip.IsSeated)); _observed.Add(chip); }
    }
    private void OnChipChanged(object? sender, PropertyChangedEventArgs e) => QueueRefresh();
    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() => { _refreshQueued = false; RefreshFilter(); }, DispatcherPriority.Background);
    }
    private void RefreshFilter()
    {
        if (_view is null) return;
        _view.Refresh();
        SummaryText.Text = $"共 {_source.Count()} 人 · 未排 {_source.Count(c => !c.IsSeated)} 人";
    }
    private void OnSearchTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => RefreshFilter();
    private void OnFilterChanged(object sender, RoutedEventArgs e) => RefreshFilter();
    private void OnChipMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    { _dragStart = e.GetPosition(this); _dragArmed = true; }
    private void OnChipMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragArmed = false;
        if (sender is FrameworkElement { DataContext: StudentChip chip }) DragDrop.DoDragDrop(this, chip.Name, DragDropEffects.Copy);
    }
}
