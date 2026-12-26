using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Text;
using ClassManager.App.Services;
using ClassManager.App.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace ClassManager.App.ViewModels;

/// <summary>
/// 讲评课件页 ViewModel：选择试题/答案 → 调用内嵌引擎生成讲评课件 pptx，实时展示进度与引擎日志。
/// </summary>
public sealed partial class Exam2PptViewModel : ObservableObject
{
    private readonly IShell _shell;
    private readonly IExam2PptService _engine;
    private readonly Exam2PptSettingsStore _settingsStore;
    private readonly Exam2PptSettings _settings;
    private readonly StringBuilder _log = new();

    private CancellationTokenSource? _cts;

    public Exam2PptViewModel(IShell shell) : this(shell, new Exam2PptSettingsStore()) { }

    public Exam2PptViewModel(IShell shell, Exam2PptSettingsStore settingsStore)
    {
        _shell = shell;
        _engine = AppServices.Exam2Ppt;
        _settingsStore = settingsStore;
        _settings = _settingsStore.Load();
        BackgroundImagePath = _settings.BackgroundImagePath;
        UpdateBackgroundText();
        Subject = Subjects.Contains(_settings.Subject) ? _settings.Subject : "通用";
        LayoutIndex = _settings.LayoutIndex is 0 or 1 ? _settings.LayoutIndex : 0;
        _apiStore = new ExamLessonStore(Path.GetDirectoryName(settingsStore.SettingsPath)!);
        SetProfile(_apiStore.Load());
        UseAiNormalize = _api != null && _settings.UseAiNormalize;
        UseAiReview = _api != null && _settings.UseAiReview;
    }

    /// <summary>试题原卷，支持 Word 和 PDF。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExamName))]
    private string _examPath = string.Empty;

    /// <summary>答案解析，支持 Word 和 PDF。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AnswerName))]
    private string _answerPath = string.Empty;

    public string ExamName => Path.GetFileName(ExamPath);
    public string AnswerName => Path.GetFileName(AnswerPath);

    /// <summary>参考模板 pptx（可选）。</summary>
    [ObservableProperty]
    private string _templatePath = string.Empty;

    /// <summary>输出 pptx 路径。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputName))]
    private string _outputPath = string.Empty;

    /// <summary>生成阅读材料页。</summary>
    [ObservableProperty]
    private bool _generateMaterial = true;

    /// <summary>生成【导语】页。</summary>
    [ObservableProperty]
    private bool _generateGuide = true;

    /// <summary>答案面板写【解析】。</summary>
    [ObservableProperty]
    private bool _writeAnalysis = true;

    /// <summary>题目页显示答案面板。</summary>
    [ObservableProperty]
    private bool _showAnswerPanel = true;

    /// <summary>完成后自动打开课件。</summary>
    [ObservableProperty]
    private bool _openAfterDone = true;

    /// <summary>是否正在生成。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>进度百分比。</summary>
    [ObservableProperty]
    private double _progressPercent;

    /// <summary>阶段文字。</summary>
    [ObservableProperty]
    private string _stageText = "就绪";

    /// <summary>自定义背景图路径（空 = 默认背景）。</summary>
    [ObservableProperty]
    private string _backgroundImagePath = string.Empty;

    /// <summary>背景的简短描述。</summary>
    [ObservableProperty]
    private string _backgroundText = "背景：默认";

    /// <summary>引擎日志。</summary>
    [ObservableProperty]
    private string _logText = string.Empty;

    /// <summary>开始按钮是否可用。</summary>
    public bool CanStart => !IsBusy;

    /// <summary>取消按钮是否可用。</summary>
    public bool CanCancel => IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanCancel));
    }

    partial void OnExamPathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var name = Path.GetFileNameWithoutExtension(value);
            var detected = Subjects.Skip(1).FirstOrDefault(name.Contains);
            if (detected == null && name.Contains("诉讼")) detected = "政治";
            if (detected != null) Subject = detected;
            CompletedOutputPath = ScrollFile = "";
            var suggested = SuggestOutputPath(value);
            if (string.IsNullOrWhiteSpace(OutputPath) || LooksLikeSuggested(OutputPath))
            {
                OutputPath = suggested;
            }
        }
    }

    [RelayCommand]
    private void BrowseExam()
    {
        var path = PickPaper("选择试题原卷（Word 或 PDF）", ExamPath);
        if (path is not null)
        {
            ExamPath = path;
        }
    }

    [RelayCommand]
    private void BrowseAnswer()
    {
        var path = PickPaper("选择答案解析（Word 或 PDF）", AnswerPath);
        if (path is not null)
        {
            AnswerPath = path;
        }
    }

    [RelayCommand]
    private void BrowseTemplate()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择参考模板（可选，仅用于提取背景图）",
            Filter = "PowerPoint 演示文稿 (*.pptx)|*.pptx",
        };

        if (Directory.Exists(Path.GetDirectoryName(TemplatePath)))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(TemplatePath);
        }

        if (dialog.ShowDialog() == true)
        {
            TemplatePath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择课件输出位置",
            Filter = "PowerPoint 演示文稿 (*.pptx)|*.pptx",
            DefaultExt = ".pptx",
            FileName = string.IsNullOrWhiteSpace(OutputPath)
                ? "（讲评课件）.pptx"
                : Path.GetFileName(OutputPath),
        };

        var dir = Path.GetDirectoryName(OutputPath);
        if (Directory.Exists(dir))
        {
            dialog.InitialDirectory = dir;
        }

        if (dialog.ShowDialog() == true)
        {
            OutputPath = dialog.FileName;
        }
    }

    [RelayCommand]
    private void ClearExam() => ExamPath = string.Empty;

    [RelayCommand]
    private void ClearAnswer() => AnswerPath = string.Empty;

    [RelayCommand]
    private void ClearTemplate() => TemplatePath = string.Empty;


    public IReadOnlyList<string> Subjects => ExamSubjectCatalog.Names;
    private readonly ExamLessonStore _apiStore;
    private ExamLessonProfile? _profile;
    private ExamLessonApi? _api;
    private ExamLessonNotes? _notes;
    private ExamLessonReview? _review;
    private ExamPreparation _preparation = null!;
    [ObservableProperty] private bool _deepLesson;
    [ObservableProperty] private bool _useAiReview;
    partial void OnUseAiReviewChanged(bool value)
    {
        // 开启核对时默认避免重复整理，老师仍可按需重新勾选。
        if (value) UseAiNormalize = false;
    }
    [ObservableProperty] private string _apiSummary = "";
    [ObservableProperty] private string _lastLogPath = "";

    private void SetProfile(ExamLessonProfile? profile)
    {
        _profile = profile;
        _api = profile == null ? null : new ExamLessonApi(profile);
        _notes = _api == null ? null : new ExamLessonNotes(_api);
        _review = _api == null ? null : new ExamLessonReview(_api);
        // 老师可能先校对 Word 再配置个人 API。沿用同一份底稿，避免再次扫描、丢失手改。
        _preparation ??= new ExamPreparation(() => _api ?? throw new InvalidOperationException("请先配置课件个人接口。"),
            () => _review ?? throw new InvalidOperationException("请先配置课件个人接口。"));
        ApiSummary = profile == null ? "本地生成免费。AI 功能需配置个人接口。" :
            $"个人模型 · {profile.Model}。"+(_api!.CanSeeImages ? $"识图 · {profile.VisionModel}。" : "未配置识图模型，核对仅处理文字。");
        if (profile == null) UseAiNormalize = DeepLesson = UseAiReview = false;
    }

    [RelayCommand]
    private void ConfigureApi()
    {
        if (IsBusy) return;
        var window = new ExamLessonSettingsWindow(_profile) { Owner = Application.Current?.MainWindow };
        if (window.ShowDialog() != true) return;
        try
        {
            _apiStore.Save(window.Profile);
            SetProfile(window.Profile);
            _shell.ShowToast("讲评课件", _api == null ? "已清除个人接口。" : "个人接口已保存，未发送测试请求。", ControlAppearance.Success);
        }
        catch (Exception ex) { _shell.ShowToast("保存失败", ex.Message, ControlAppearance.Caution); }
    }

    [RelayCommand]
    private void OpenLessonLog()
    {
        if (File.Exists(LastLogPath)) OpenWithShell(LastLogPath);
        else _shell.SetStatus("生成后可在备课资料中查看日志。");
    }

    [ObservableProperty] private string _subject = "通用";
    [ObservableProperty] private int _layoutIndex;
    [ObservableProperty] private string _materialsFolder = "";
    [ObservableProperty] private string _scrollFile = "";
    public bool IsReading => LayoutIndex == 1;
    public bool IsClassic => !IsReading;
    public bool HasMaterials => MaterialsFolder.Length > 0;
    public bool HasScrollFile => ScrollFile.Length > 0;
    public string AnswerHint => IsReading ? "答案解析（可选）" : "答案解析";
    public string LayoutHint => IsReading
        ? "左侧读材料，右侧看题。另存一份可独立滚动的互动课堂。"
        : "使用经典逐题排版，可在下方设置背景和配色。";

    partial void OnSubjectChanged(string value)
    {
        LayoutIndex = value is "语文" or "英语" or "历史" or "地理" or "政治" ? 1 : 0;
        IsScienceStyle = value is "数学" or "物理" or "化学" or "生物" or "信息技术";
    }

    partial void OnLayoutIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsReading));
        OnPropertyChanged(nameof(IsClassic));
        OnPropertyChanged(nameof(AnswerHint));
        OnPropertyChanged(nameof(LayoutHint));
    }

    partial void OnMaterialsFolderChanged(string value) => OnPropertyChanged(nameof(HasMaterials));
    partial void OnScrollFileChanged(string value) => OnPropertyChanged(nameof(HasScrollFile));

    [RelayCommand] private void OpenMaterials() => OpenWithShell(MaterialsFolder);
    [RelayCommand] private void OpenScroll() => OpenWithShell(ScrollFile);

    [RelayCommand]
    private async Task PreviewSampleAsync(string? mode)
    {
        try
        {
            var folder = Path.Combine(Path.GetTempPath(), "ClassManager", "阅读样板", Guid.NewGuid().ToString("N"));
            var path = Path.Combine(folder, "阅读讲评样板.pptx");
            await Task.Run(() => ExamReadingWriter.Write(mode == "html" ? ExamLessonSample.Create() : ExamReadingSample.Create(), new Exam2PptOptions { OutputPath = path }));
            OpenWithShell(mode == "html" ? ExamReadingWriter.ScrollPath(path) : path);
        }
        catch (Exception ex)
        {
            _shell.ShowToast("样板预览失败", ex.Message, ControlAppearance.Caution);
        }
    }

    /// <summary>仅发送所选学科的分卷规范和段落摘录。</summary>
    [ObservableProperty]
    private bool _useAiNormalize;

    /// <summary>
    /// 用理科模板（数学 / 物理 / 化学）。
    /// <para>
    /// 文科（语文 / 英语）用深红 + 米黄 + 楷体，理科用深藏蓝 + 冷白 + 宋体。
    /// 默认文科，保持和以前一样的观感。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _isScienceStyle;

    /// <summary>
    /// 模板选择（0 = 文科，1 = 理科）。给 ComboBox 用。
    /// <para>
    /// 不用 bool 直接绑：这里是「两种模板二选一」，索引更直白；
    /// 而且两个 RadioButton 双向绑同一个 bool 会互相回写形成无限递归，
    /// 会把布局线程卡死（实测 Loaded 永不触发）。
    /// </para>
    /// </summary>
    public int StyleIndex
    {
        get => IsScienceStyle ? 1 : 0;
        set
        {
            var science = value == 1;

            if (IsScienceStyle != science)
            {
                IsScienceStyle = science;
            }
        }
    }

    partial void OnIsScienceStyleChanged(bool value) => OnPropertyChanged(nameof(StyleIndex));

    /// <summary>打开背景设置窗口（预览 + 选择图片 / 使用默认背景）。</summary>
    [RelayCommand]
    private async Task ConfigureBackgroundAsync()
    {
        if (IsBusy)
        {
            return;
        }

        // 默认背景在引擎目录里，先确保引擎已解压，预览才有东西可看
        await _engine.EnsureEngineAsync(null, CancellationToken.None).ConfigureAwait(true);

        var defaultBackground = Path.Combine(_engine.EngineRoot, "assets", "slide_bg.png");
        if (!File.Exists(defaultBackground))
        {
            defaultBackground = string.Empty;
        }

        var window = new BackgroundSettingsWindow(
            string.IsNullOrWhiteSpace(BackgroundImagePath) ? null : BackgroundImagePath,
            string.IsNullOrEmpty(defaultBackground) ? null : defaultBackground)
        {
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return;
        }

        BackgroundImagePath = window.SelectedPath ?? string.Empty;
        _settings.BackgroundImagePath = BackgroundImagePath;
        _settingsStore.Save(_settings);
        UpdateBackgroundText();
        _shell.ShowToast("背景已设置", BackgroundText, ControlAppearance.Success);
    }

    private void UpdateBackgroundText()
    {
        BackgroundText = string.IsNullOrWhiteSpace(BackgroundImagePath)
            ? "背景：默认（引擎自带）"
            : $"背景：{Path.GetFileName(BackgroundImagePath)}";
    }

    private enum Operation { Generate, Review, Preview }

    [RelayCommand] private Task StartAsync() => RunAsync(Operation.Generate);
    [RelayCommand] private Task PrepareWordAsync() => RunAsync(Operation.Review);
    [RelayCommand] private Task PreviewStructureAsync() => RunAsync(Operation.Preview);

    private async Task RunAsync(Operation operation)
    {
        if (IsBusy) return;
        if (!ValidateInputs(operation, out var error))
        {
            _shell.ShowToast("无法开始", error, ControlAppearance.Caution);
            return;
        }

        bool reading = IsReading;
        var extended = reading && DeepLesson && operation != Operation.Review && ShowAnswerPanel && WriteAnalysis
            && GenerateMaterial && !string.IsNullOrWhiteSpace(AnswerPath);
        if ((extended || UseAiNormalize || UseAiReview) && _api == null)
        {
            ConfigureApi();
            if (_api == null) return;
        }
        int before = _api?.Calls ?? 0;
        if (UseAiReview) _review?.BeginRun();
        long sent = _api?.InputTokens ?? 0, received = _api?.OutputTokens ?? 0;
        bool preview = operation == Operation.Preview;
        if (operation == Operation.Generate)
        {
            CompletedOutputPath = ScrollFile = "";
            // 避免自动命名的课件或网页覆盖老师修改过的旧版本。
            var name = Path.GetFileNameWithoutExtension(OutputPath);
            var parent = Path.GetDirectoryName(OutputPath)!;
            for (var i = 2; File.Exists(OutputPath) || (reading && File.Exists(ExamReadingWriter.ScrollPath(OutputPath))); i++)
                OutputPath = Path.Combine(parent, $"{name} ({i}).pptx");
        }
        LastLogPath = "";
        _log.Clear();
        LogText = "";
        AppendLogLines([$"{DateTime.Now:yyyy-MM-dd HH:mm:ss} · {Subject} · {(reading ? "分栏" : "经典")} · {operation}",
            $"原卷 {Path.GetFileName(ExamPath)}  /  答案 {Path.GetFileName(AnswerPath)}"]);
        if (reading && DeepLesson && !extended && operation != Operation.Review)
            AppendLogLines(["深度讲解需要同时包含材料、解析、答案。当前仅使用本地课堂功能。"]);
        ProgressPercent = 3;
        StageText = "准备试卷…";
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var progress = new Progress<string>(message =>
        {
            if (_cts?.Token != token || token.IsCancellationRequested) return;
            AppendLogLines([message]);
            StageText = message.Length <= 28 ? message : "正在处理试卷，详见日志…";
        });
        var engineProgress = new Progress<Exam2PptProgress>(p =>
        {
            if (_cts?.Token != token || token.IsCancellationRequested) return;
            ProgressPercent = Math.Max(ProgressPercent, 45 + p.Percent * .54);
            StageText = DescribeStage(p.StageIndex, p.Message);
        });
        var scratch = Path.Combine(Path.GetTempPath(), $"cm-lesson-{Guid.NewGuid():N}");
        int localAttention = 0;
        try
        {
            _settings.Subject = Subject;
            _settings.LayoutIndex = LayoutIndex;
            _settings.UseAiNormalize = UseAiNormalize;
            _settings.UseAiReview = UseAiReview;
            _settingsStore.Save(_settings);
            var files = await _preparation.PrepareAsync(ExamPath, AnswerPath, OutputPath, Subject, UseAiNormalize, UseAiReview, progress, token);
            MaterialsFolder = _preparation.Folder;
            localAttention = _preparation.AttentionCount;
            token.ThrowIfCancellationRequested();
            AppendLogLines([files.Exam, files.Answer]);
            if (operation == Operation.Review)
            {
                ProgressPercent = 100;
                StageText = "Word 已备好，校对保存后直接生成" +
                    (localAttention > 0 ? $"，{localAttention} 处文字区域待复核" : "");
                OpenWithShell(MaterialsFolder);
                return;
            }

            ProgressPercent = 45;
            StageText = "正在解析试卷…";
            Directory.CreateDirectory(scratch);
            var options = new Exam2PptOptions
            {
                ExamDocxPath = files.Exam,
                AnswerDocxPath = files.Answer,
                OutputPath = preview ? Path.Combine(scratch, "预览.pptx") : OutputPath,
                TemplatePath = string.IsNullOrWhiteSpace(TemplatePath) ? null : TemplatePath,
                BackgroundImagePath = string.IsNullOrWhiteSpace(BackgroundImagePath) ? null : BackgroundImagePath,
                Style = IsScienceStyle ? "science" : "liberal",
                SkipMaterial = !GenerateMaterial,
                SkipGuide = !GenerateGuide,
                SkipAnalysis = !WriteAnalysis,
                SkipAnswer = !ShowAnswerPanel || files.Answer.Length == 0,
                DumpJsonPath = preview ? Path.Combine(MaterialsFolder, $"解析结构-{Guid.NewGuid():N}.json") : null
            };

            Exam2PptResult result;
            if (reading)
            {
                var parsed = await new ExamReadingParser(_engine).ParseAsync(files.Exam, files.Answer, scratch, progress, token);
                parsed = parsed with { Subject = Subject, ReviewDirectory = _preparation.ExamReviewDirectory };
                localAttention += await ExamContentAudit.VerifyAsync(files.Exam, parsed, MaterialsFolder, progress, token);
                if (UseAiReview)
                {
                    StageText = "核对课件内容…";
                    await _review!.VerifyOutputAsync(files.Exam, parsed, MaterialsFolder, progress, token);
                }
                int previous = 0;
                foreach (var group in parsed.Groups)
                {
                    var summary = string.Join("、", group.Questions.Select(q => q.Number));
                    AppendLogLines([$"{group.Title} · {group.Questions.Count} 题（{summary}）"]);
                    foreach (var q in group.Questions)
                    {
                        if (int.TryParse(q.Number, out int number))
                        {
                            if (previous > 0 && number > previous + 1)
                                AppendLogLines([$"题号从 {previous} 跳到 {number}，请核对是否有漏题。"]);
                            previous = number;
                        }
                        int expected = group.Kind == "七选五" ? 7 : group.Kind == "完形填空" ? 4 : 0;
                        if ((expected > 0 && q.Options.Count != expected) || q.Options.Count == 1 ||
                            q.Options.Select(o => o.FirstOrDefault()).Distinct().Count() < q.Options.Count ||
                            (q.Answer is [>= 'A' and <= 'H'] && q.Options.Count > 0 && !q.Options.Any(o => o.StartsWith(q.Answer))))
                            AppendLogLines([$"请核对第 {q.Number} 题选项，可能有合并或重复。"]);
                        if (!options.SkipAnswer && string.IsNullOrWhiteSpace(q.Answer) && q.AnswerImages.Count == 0)
                            AppendLogLines([$"第 {q.Number} 题没有匹配到参考答案。"]);
                    }
                }
                if (extended)
                {
                    StageText = "准备课堂讲解…";
                    parsed = await _notes!.EnrichAsync(parsed, Subject, progress, token);
                }
                ProgressPercent = 75;
                StageText = "排版阅读课件…";
                result = await Task.Run(() => ExamReadingWriter.Write(parsed, options, token), token);
            }
            else
            {
                var checkedPaper = await new ExamReadingParser(_engine).ParseAsync(files.Exam, files.Answer, scratch, progress, token, classic: true);
                localAttention += await ExamContentAudit.VerifyAsync(files.Exam, checkedPaper, MaterialsFolder, progress, token);
                if (UseAiReview)
                {
                    await _review!.VerifyOutputAsync(files.Exam, checkedPaper, MaterialsFolder, progress, token);
                }
                result = await _engine.GenerateAsync(options, engineProgress, token);
            }
            token.ThrowIfCancellationRequested();
            if (!preview || !reading) AppendLogLines(result.LogLines);
            if (!result.Ok)
                throw new InvalidOperationException(_engine.LastEngineError ?? result.Message);
            ProgressPercent = 100;
            if (preview)
            {
                var previewPath = options.DumpJsonPath!;
                if (reading)
                {
                    previewPath = Path.ChangeExtension(previewPath, ".html");
                    File.Move(ExamReadingWriter.ScrollPath(result.OutputPath), previewPath);
                }
                if (!File.Exists(previewPath)) throw new InvalidDataException("未生成预览文件。");
                StageText = "预览已存入备课资料" + (localAttention > 0 ? $"，{localAttention} 处待复核" : "");
                OpenWithShell(previewPath);
                return;
            }
            CompletedOutputPath = result.OutputPath;
            if (reading) ScrollFile = ExamReadingWriter.ScrollPath(result.OutputPath);
            StageText = $"已生成 {result.SlideCount} 页" + (reading ? "（含隐藏页）" : "");
            int attention = localAttention + (UseAiReview ? _review!.AttentionCount : 0);
            if (attention > 0)
                StageText += $"，{attention} 处待复核";
            if (result.MissingQuestions.Count > 0)
                AppendLogLines(["未匹配到答案的题号：" + string.Join("、", result.MissingQuestions)]);
            _shell.SetStatus($"讲评课件已生成：{Path.GetFileName(result.OutputPath)}");
            _shell.ShowToast("生成成功", StageText + (result.MissingQuestions.Count > 0
                ? $"，{result.MissingQuestions.Count} 题缺少答案" : ""),
                attention > 0 ? ControlAppearance.Caution : ControlAppearance.Success);
            if (OpenAfterDone) OpenWithShell(result.OutputPath);
        }
        catch (OperationCanceledException)
        {
            StageText = "已取消";
            AppendLogLines(["已取消，已完成的 Word 保留在备课资料中。"]);
        }
        catch (Exception ex)
        {
            StageText = "处理失败，请查看日志";
            AppendLogLines(["[失败] " + ex.Message]);
            _shell.ShowToast("处理失败", ex.Message, ControlAppearance.Danger);
        }
        finally
        {
            if (Directory.Exists(_preparation.Folder))
            {
                MaterialsFolder = _preparation.Folder;
                AppendLogLines([StageText, _api == null || _api.Calls == before ? "本次没有调用 AI。"
                    : $"个人接口 {_api.Calls - before} 次，服务报告输入 {_api.InputTokens - sent}、输出 {_api.OutputTokens - received} tokens。"]);
                try
                {
                    var log = Path.Combine(MaterialsFolder, $"讲评-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
                    File.WriteAllText(log, LogText, Encoding.UTF8);
                    LastLogPath = log;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { AppendLogLines(["未能保存日志，可点击复制日志。"]); }
            }
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch (IOException) { }
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
        StageText = "正在取消…";
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        var dir = Path.GetDirectoryName(OutputPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            OpenWithShell(dir);
            return;
        }

        _shell.ShowToast("提示", "输出目录还不存在，请先选择输出位置。", ControlAppearance.Caution);
    }

    [RelayCommand]
    private void ShowHelp()
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ClassManager", "讲评说明"));
            var path = Path.Combine(folder.FullName, "讲评课件与学科规范.txt");
            File.WriteAllText(path, $"""
                讲评课件 · {Subject}

                1. 原卷、答案可分别使用 PDF 或 .docx。扫描件在本机识别，首次缺少组件时需要联网下载。
                2. AI 整理、核对和深度讲解只用个人接口。AI 核对会对照原卷与课件内容，识图模型还接收扫描原页和题图。按服务商标准计费。
                3. 在个人 API 中填写识图模型后，启用“AI 核对与去杂图”可自动去除纯密封线、姓名栏及扫描广告。未配置识图模型时只核对文字结构。原稿保留，记录在备课资料中。
                4. 点“先整理 Word”，核对题号、公式、图表及原页。保存整理稿后直接生成，不要重新导入未改动的原卷。
                5. 经典版使用自选背景和配色。分栏版可以不导入答案，随 PPTX 附带同名离线网页。
                6. 放映时点“下一段”翻材料，“下页”翻题图或长题干，方向键切换题目。网页可用滚轮、调整字号、点击图片放大。
                7. 分享给学生前请取消“包含答案”，隐藏页和网页里的答案都可以被查看。

                原卷规范

                {ExamSubjectCatalog.ReadSpec(Subject, false)}

                答案规范

                {ExamSubjectCatalog.ReadSpec(Subject, true)}
                """, Encoding.UTF8);
            OpenWithShell(path);
        }
        catch (Exception ex)
        {
            _shell.ShowToast("打开说明失败", ex.Message, ControlAppearance.Caution);
        }
    }

    internal static bool PaperFile(string path) => path.EndsWith(".docx", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public void ApplyDroppedFiles(IReadOnlyList<string> paths)
    {
        if (IsBusy) return;
        var documents = paths.Where(PaperFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool IsKey(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return name.Contains("答案") || name.Contains("解析") || name.Contains("answer", StringComparison.OrdinalIgnoreCase);
        }
        if (documents.Count >= 2)
        {
            AnswerPath = documents.FirstOrDefault(IsKey) ?? documents[1];
            ExamPath = documents.First(p => p != AnswerPath);
        }
        else if (documents.Count == 1)
        {
            var file = documents[0];
            if (IsKey(file) || (ExamPath != "" && AnswerPath == "" && !Path.GetFileName(file).Contains("原卷")))
                AnswerPath = file;
            else ExamPath = file;
        }
        var template = paths.FirstOrDefault(p => p.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase));
        if (template != null)
        {
            TemplatePath = template;
            LayoutIndex = 0;
        }
    }

    private bool ValidateInputs(Operation operation, out string error)
    {
        if (!File.Exists(ExamPath) || !PaperFile(ExamPath))
        {
            error = "请选择试题原卷（Word 或 PDF）。";
            return false;
        }
        if ((operation != Operation.Review && !IsReading && string.IsNullOrWhiteSpace(AnswerPath))
            || (AnswerPath.Length != 0 && (!File.Exists(AnswerPath) || !PaperFile(AnswerPath))))
        {
            error = "请选择答案解析（Word 或 PDF）。";
            return false;
        }
        if (operation != Operation.Review && IsClassic && TemplatePath.Length != 0 && !File.Exists(TemplatePath))
        {
            error = "参考模板文件不存在。";
            return false;
        }
        if (!OutputPath.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            error = "请指定 .pptx 输出位置。";
            return false;
        }
        var dir = Path.GetDirectoryName(OutputPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            error = "输出路径缺少目录。";
            return false;
        }
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { error = $"输出目录不可写：{ex.Message}"; return false; }
        error = "";
        return true;
    }

    private static string SuggestOutputPath(string examPath)
    {
        var dir = Path.GetDirectoryName(examPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(examPath);
        return Path.Combine(dir, $"{name}（讲评课件）.pptx");
    }

    private static bool LooksLikeSuggested(string path)
    {
        return Path.GetFileNameWithoutExtension(path).EndsWith("（讲评课件）", StringComparison.Ordinal);
    }

    private static string DescribeStage(int stage, string message)
    {
        // 优先展示引擎原始语义化行，其次回落到阶段名
        if (message.Contains("排版第", StringComparison.Ordinal))
        {
            return message.Trim();
        }

        return stage switch
        {
            1 => "① 读取解析…",
            2 => "② 读取试题原卷…",
            3 => "③ 准备版式素材…",
            4 => "④ 排版生成…",
            _ => message.Trim(),
        };
    }

    private void AppendLogLines(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        foreach (var line in lines)
        {
            _log.AppendLine(line);
        }

        LogText = _log.ToString();
    }

    private static string? PickPaper(string title, string current)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "试卷文件 (*.docx;*.pdf)|*.docx;*.pdf|Word 文档 (*.docx)|*.docx|PDF 文件 (*.pdf)|*.pdf",
        };

        var dir = Path.GetDirectoryName(current);
        if (Directory.Exists(dir))
        {
            dialog.InitialDirectory = dir;
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // 忽略：打开失败不影响主流程
        }
    }
}
