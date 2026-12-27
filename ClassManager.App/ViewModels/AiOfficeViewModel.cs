using System.Collections.ObjectModel;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Controls;
using Microsoft.Win32;

namespace ClassManager.App.ViewModels;

/// <summary>AI 办公页 ViewModel：多会话、流式对话、本地文件工具（工作区沙箱 + 写前确认）。</summary>
public sealed partial class AiOfficeViewModel : ObservableObject
{
    // 任务不再有轮次上限、也没有请求次数上限：模型调到不再调工具为止，
    // 中间不打断（长任务本来就要几十轮）。退出的安全网只有三条：
    // ① 模型不再调工具（说完了）② 用户点「停止」（CancellationToken）③ 异常捕获。

    /// <summary>
    /// 连续异常（输出被截断 / DSML 泄漏）的最大纠错重试次数。
    /// </summary>
    private const int MaxAnomalyRetries = 2;



    private readonly IShell _shell;
    private readonly IAiChatService _chat;
    private readonly AiStore _store;

    private AiSettings _settings;
    private AiFileTools _tools;
    private List<AiMessage> _history = new();

    /// <summary>
    /// 当前会话的产物卡（role = "artifact"）。单独一份、不进 <c>_history</c>：
    /// 回传模型时不能多出一条它不认识的角色；落盘时再按时间嵌回消息列表。
    /// </summary>
    private readonly List<AiMessage> _artifacts = new();

    /// <summary>本次任务已经发了几次模型请求（只计数，不设上限）。</summary>
    private int _taskApiCalls;

    /// <summary>本次任务是否调用过联网工具（状态条上的「本地 / 联网」）。</summary>
    private bool _taskNetworked;

    /// <summary>计划进度（吸顶常驻，不随消息滚动）。</summary>
    public ObservableCollection<PlanStep> PlanSteps { get; } = new();

    public bool HasPlan => PlanSteps.Count > 0;

    /// <summary>计划完成度：2/4。</summary>
    public string PlanProgressText =>
        $"{PlanSteps.Count(s => s.State == PlanStep.StateDone)}/{PlanSteps.Count}";

    /// <summary>状态条文字：本地 · 高三(2)班 · 本轮 3 次请求 · 未联网。</summary>
    public string StatusBarText =>
        ComposeStatusBarText(_taskNetworked, WorkspaceName, _taskApiCalls);

    /// <summary>状态条文案（纯函数，便于单测）。请求次数只记数，不带分母。</summary>
    public static string ComposeStatusBarText(bool networked, string workspaceName, int calls) =>
        $"{workspaceName} · 本轮 {calls} 次请求 · {(networked ? "已使用网页检索" : "未使用网页检索")}";


    /// <summary>工作区目录名（只显示最后一级，全路径太长会把状态条撑爆）。</summary>
    public string WorkspaceName
    {
        get
        {
            try
            {
                var name = Path.GetFileName(WorkspacePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return string.IsNullOrEmpty(name) ? "工作区" : name;
            }
            catch
            {
                return "工作区";
            }
        }
    }

    /// <summary>状态条左侧的圆点：联网时提醒一句，本地时是绿的。</summary>
    public string StatusBarGlyph => "";

    // ===== 上下文预算 =====
    // 模型窗口不确定，两级处理：到 48K 先轻量压缩，还压不住到 64K 丢最早几轮。
    private const int ContextBudgetTokens = 48_000;
    private const int ContextHardLimitTokens = 64_000;

    /// <summary>折叠早期对话时保留的最近消息数。</summary>
    private const int KeepRecentMessages = 16;

    /// <summary>这么新的工具结果不截断。</summary>
    private const int KeepRecentToolRounds = 6;

    /// <summary>旧工具结果截断后保留的字符数。</summary>
    private const int OldToolKeepChars = 600;

    /// <summary>折叠摘要里每条消息占多少字符。</summary>
    private const int SummaryItemChars = 90;

    /// <summary>
    /// 粗估 token 数：中文 1 字 1 token，其他 3 字符 1 token（保守）。
    /// 只用于判断要不要压缩，宁可比真实值偏高。
    /// </summary>
    private static int EstimateTokens(IReadOnlyList<AiMessage> messages)
    {
        var total = 0;

        foreach (var message in messages)
        {
            total += 4 + EstimateText(message.Content);

            if (!string.IsNullOrEmpty(message.Reasoning))
            {
                total += EstimateText(message.Reasoning) / 2;
            }

            foreach (var call in message.ToolCalls ?? new List<AiToolCall>())
            {
                total += 8 + EstimateText(call.Arguments);
            }
        }

        return total;
    }

    private static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var cjk = 0;

        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                cjk++;
            }
        }

        return cjk + (text.Length - cjk) / 3;
    }

    /// <summary>
    /// 上下文超预算时自动压缩。
    /// <para>
    /// <b>只改 <see cref="AiMessage.Content"/>（回传给模型的），不动 <see cref="AiMessage.DisplayContent"/>（界面显示的）</b>，
    /// 所以界面上历史一条不少，发出去的内容会瘦。
    /// </para>
    /// <para>
    /// 三级：① 旧工具结果截短 → ② 早期对话折叠成摘要 → ③ 还超就丢最早几轮。
    /// 工具调用与结果必须成对，所以裁剪一律按「轮」为单位。
    /// </para>
    /// </summary>
    private void CompactHistoryIfNeeded()
    {
        if (_history.Count == 0)
        {
            return;
        }

        var before = EstimateTokens(_history);

        if (before < ContextBudgetTokens)
        {
            return;
        }

        var actions = new List<string>();

        var trimmed = TrimOldToolResults();
        if (trimmed > 0)
        {
            actions.Add($"截短 {trimmed} 条旧工具结果");
        }

        if (EstimateTokens(_history) >= ContextBudgetTokens && _history.Count > KeepRecentMessages)
        {
            if (FoldOldMessages())
            {
                actions.Add($"折叠 {_history.Count} 条早期消息");
            }
        }

        if (EstimateTokens(_history) >= ContextHardLimitTokens)
        {
            var dropped = DropOldestRounds();
            if (dropped > 0)
            {
                actions.Add($"丢弃最早 {dropped} 轮");
            }
        }

        var after = EstimateTokens(_history);
        StatusText = $"上下文已压缩：约 {before:N0} → {after:N0} tokens（{string.Join("；", actions)}）";
    }

    /// <summary>截短较旧的工具结果，最近几轮保持原样。</summary>
    private int TrimOldToolResults()
    {
        var cutoff = Math.Max(0, _history.Count - KeepRecentToolRounds * 2);
        var count = 0;

        for (var i = 0; i < cutoff; i++)
        {
            var message = _history[i];

            if (message.Role != "tool" || (message.Content?.Length ?? 0) <= OldToolKeepChars)
            {
                continue;
            }

            var original = message.Content!.Length;
            message.Content = message.Content![..OldToolKeepChars]
                              + $"{Environment.NewLine}…（已省略 {original - OldToolKeepChars} 字）";
            count++;
        }

        return count;
    }

    /// <summary>把早期消息折叠成一条摘要，不调模型（省一次请求，也不会失败）。</summary>
    private bool FoldOldMessages()
    {
        var keepFrom = Math.Max(0, _history.Count - KeepRecentMessages);

        // 往前扩到轮边界（user 消息是轮首），别把一轮劈开
        while (keepFrom > 0 && _history[keepFrom].Role != "user")
        {
            keepFrom--;
        }

        if (keepFrom <= 1)
        {
            return false;
        }

        var summary = BuildSummary(_history.Take(keepFrom).ToList());

        _history = _history.Skip(keepFrom).ToList();
        _history.Insert(0, new AiMessage
        {
            Role = "user",
            Content = "【早前对话摘要（原文已压缩，供你回忆上下文）】" + Environment.NewLine + summary,
            DisplayContent = "【早前对话摘要】",
        });

        return true;
    }

    private static string BuildSummary(IReadOnlyList<AiMessage> old)
    {
        var builder = new System.Text.StringBuilder();

        foreach (var message in old)
        {
            var text = message.DisplayContent ?? message.Content;

            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();

            while (flat.Contains("  "))
            {
                flat = flat.Replace("  ", " ");
            }

            if (flat.Length > SummaryItemChars)
            {
                flat = flat[..SummaryItemChars] + "…";
            }

            var who = message.Role switch
            {
                "user" => "用户",
                "assistant" => "你",
                "tool" => "工具",
                _ => "系统",
            };

            builder.Append("- ").Append(who).Append("：").AppendLine(flat);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>丢最早几轮（以 user 为轮首）。</summary>
    private int DropOldestRounds()
    {
        var rounds = 0;
        var dropUntil = 0;

        for (var i = 0; i < _history.Count && rounds < 4; i++)
        {
            if (_history[i].Role == "user" && i > 0)
            {
                rounds++;
                dropUntil = i;
            }
        }

        if (dropUntil <= 1)
        {
            return 0;
        }

        _history = _history.Skip(dropUntil).ToList();
        return rounds;
    }
    private CancellationTokenSource? _cts;
    private bool _writesApprovedForSession;
    private readonly object _persistLock = new();

    public AiOfficeViewModel(IShell shell) : this(shell, AppServices.Ai, AppServices.AiStore)
    {
    }

    private readonly IAgentPythonEnvironment _pythonEnvironment;
    private int _pythonWarmupStarted;

    public AiOfficeViewModel(IShell shell, IAiChatService chat, AiStore store, IAgentPythonEnvironment? pythonEnvironment = null)
    {
        _shell = shell;
        _chat = chat;
        _store = store;
        _pythonEnvironment = pythonEnvironment ?? new AgentPythonEnvironment();
        AppServices.AiModelsRefreshed += OnAiModelsRefreshed;
        InitializeExperience();

        _settings = _store.LoadSettings();
        _tools = CreateTools();

        WorkspacePath = _settings.WorkspaceDirectory;
        IsFullDisk = _settings.PermissionMode == AiPermissionMode.FullDisk;

        // 把内置的《试卷格式规范.md》放到工作区，AI 用 read_file 就能读到，
        // 用户不用每次上传 —— 这是「按规范改试卷」的前提。
        EnsureExamSpecInWorkspace(WorkspacePath);

        // 按最近使用排序：文件的物理顺序不代表新旧，之前直接取 [0] 会选中旧会话
        var restored = _store.LoadConversations()
            .OrderByDescending(c => c.UpdatedAt)
            .ToList();

        foreach (var conversation in restored)
        {
            Conversations.Add(conversation);
        }

        // 优先恢复「上次真正停留的那个会话」，而不是列表第一个
        var last = restored.FirstOrDefault(c => c.Id == _settings.LastConversationId);

        if (last is not null)
        {
            SelectedConversation = last;
        }
        else if (Conversations.Count > 0)
        {
            SelectedConversation = Conversations[0];
        }
        else
        {
            NewConversation();
        }

        UpdateStatusTexts();
        LoadModelChoices();
        RefreshModelBadge();
    }

    /// <summary>内置试卷规范在工作区里的文件名（用户看到的名字）。</summary>
    private const string ExamSpecFileName = "试卷格式规范.md";

    /// <summary>
    /// 把嵌入的《试卷格式规范.md》释放到工作区。
    /// <para>已存在就不覆盖 —— 用户可能按自己的习惯改过。</para>
    /// </summary>
    private static void EnsureExamSpecInWorkspace(string workspace)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspace))
            {
                return;
            }

            Directory.CreateDirectory(workspace);

            var target = Path.Combine(workspace, ExamSpecFileName);

            if (File.Exists(target))
            {
                return;
            }

            var assembly = typeof(AiOfficeViewModel).Assembly;

            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("ai.exam-spec.md", StringComparison.OrdinalIgnoreCase));

            if (resourceName is null)
            {
                return;
            }

            using var source = assembly.GetManifestResourceStream(resourceName);

            if (source is null)
            {
                return;
            }

            using var destination = File.Create(target);
            source.CopyTo(destination);
        }
        catch
        {
            // 释放失败不影响 AI 办公本身，模型会被告知「工作区没有这个文件」
        }
    }

    /// <summary>
    /// 按当前会话创建工具集。
    /// <para>
    /// <b>工作区隔离</b>：工作区模式下，每个对话给一个独立子目录
    /// （<c>工作区/_conversations/&lt;StorageKey&gt;/</c>），
    /// 这样在 A 对话里生成的文件不会出现在 B 对话里；删除记录后文件仍然保留。
    /// </para>
    /// <para>「完全访问」模式是用户明确授权的，不隔离 —— 沿用他选的那个根目录。</para>
    /// </summary>
    private IProgress<string> CreateToolProgress() => new Progress<string>(message =>
    {
        if (IsBusy && _cts is { IsCancellationRequested: false }) StatusText = message;
    });

    private AiFileTools CreateTools()
    {
        if (_settings.PermissionMode == AiPermissionMode.FullDisk)
        {
            return new AiFileTools(_settings, ConfirmWriteAsync, progress: CreateToolProgress());
        }

        var folder = ConversationFolder();

        try
        {
            Directory.CreateDirectory(folder);

            // 规范文件也放一份到会话目录：AI 现在能访问的是会话目录，
            // 只放根目录的话它 read_file 会找不到。
            EnsureExamSpecInWorkspace(folder);
        }
        catch
        {
            // 建不出来就退回根工作区，别让工具直接不可用
            return new AiFileTools(_settings, ConfirmWriteAsync, progress: CreateToolProgress());
        }

        var scoped = new AiSettings
        {
            WorkspaceDirectory = folder,
            PermissionMode = _settings.PermissionMode,
            LastConversationId = _settings.LastConversationId,
        };

        return new AiFileTools(scoped, ConfirmWriteAsync, progress: CreateToolProgress());
    }

    /// <summary>把服务里的模型目录铺到下拉框，默认选中首选模型。</summary>
    private void LoadModelChoices()
    {
        try
        {
            Models.Clear();

            foreach (var option in _chat.AvailableModels)
            {
                Models.Add(option);
            }

            if (Models.Count == 0)
            {
                return;
            }

            var primary = Models.FirstOrDefault(m =>
                string.Equals(m.Id, _chat.PrimaryModel, StringComparison.OrdinalIgnoreCase));

            SelectedModel = primary ?? Models[0];
        }
        catch
        {
            // 拿不到就让下拉框空着，AI 仍能用默认模型
        }
    }

    /// <summary>外部换了 key 之后，重新铺一遍模型选项。</summary>
    public void ReloadModels()
    {
        LoadModelChoices();
        RefreshModelBadge();
    }

    /// <summary>
    /// 首次进入 AI 办公：由程序直接检查并准备 Python（带 pip；没有就自动下载安装，仅首次）。
    /// 不让 AI 自己判断/调工具安装，也不要求老师手动装。只执行一次，后台进行，不阻塞界面。
    /// </summary>
    public void EnsurePythonRuntimeForFirstUse()
    {
        if (Interlocked.Exchange(ref _pythonWarmupStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<string>(PostStatusFromBackground);
                await _pythonEnvironment
                    .EnsureAsync(needsPip: true, progress, CancellationToken.None)
                    .ConfigureAwait(false);
                PostStatusFromBackground("Python 运行环境已就绪");
            }
            catch (Exception ex)
            {
                PostStatusFromBackground("Python 环境准备失败：" + ex.Message);
            }
        });
    }

    private void PostStatusFromBackground(string message)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher;

            if (dispatcher is null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            dispatcher.BeginInvoke(new Action(() =>
            {
                try { StatusText = message; } catch { }
            }));
        }
        catch
        {
            // 页面已关闭等情况忽略
        }
    }

    /// <summary>启动时在线拉到了新的模型列表 → 在 UI 线程重铺下拉框。</summary>
    private void OnAiModelsRefreshed()
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher;

            if (dispatcher is null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            dispatcher.BeginInvoke(new Action(ReloadModels));
        }
        catch
        {
            // 界面可能还没建好 / 已关闭
        }
    }

    /// <summary>刷新右下角的模型徽标。</summary>
    private void RefreshModelBadge()
    {
        try
        {
            var chat = _chat;
            var primary = chat.PrimaryModel;
            var used = chat.LastUsedModel;

            if (string.IsNullOrWhiteSpace(used))
            {
                ModelBadgeText = PrettyModelName(primary);
                return;
            }

            ModelBadgeText = string.Equals(used, primary, StringComparison.OrdinalIgnoreCase)
                ? PrettyModelName(used)
                : PrettyModelName(used) + "（备用）";
        }
        catch
        {
            ModelBadgeText = string.Empty;
        }
    }

    /// <summary>deepseek-v4.1-flash-1017 → DeepSeek-V4.1-Flash</summary>
    private static string PrettyModelName(string model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return "未知模型";
        }

        var parts = model.Split('-', StringSplitOptions.RemoveEmptyEntries).ToList();

        // 去掉结尾的纯数字段（-1017 这种日期后缀）
        while (parts.Count > 1 && parts[^1].All(char.IsDigit))
        {
            parts.RemoveAt(parts.Count - 1);
        }

        if (parts.Count == 0)
        {
            return model;
        }

        // 第一段首字母大写：deepseek → DeepSeek
        parts[0] = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];

        return string.Join('-', parts);
    }

    /// <summary>
    /// 优化当前输入框里的提示词（右下角星星按钮）。
    /// <para>
    /// 只做「改写」，不动用户的原意；失败就保留原文，不打断输入。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task OptimizePromptAsync()
    {
        if (!CanOptimize)
        {
            return;
        }

        var original = InputText.Trim();

        if (original.Length == 0)
        {
            return;
        }

        IsOptimizing = true;
        StatusText = "正在优化提示词…";

        try
        {
            // 注意：CompleteAsync 会自动加一条「AI 办公」的系统提示词（含工具说明），
            // 所以这里明确要求「不要调工具、只输出改写结果」，否则模型可能跑去干活。
            var instruction =
                "下面这一段是用户写的需求草稿。请把它改写成一条更清晰、更具体的指令，然后**只输出改写后的文本**。\n\n"
                + "规则：\n"
                + "1. 保留原意，不要增加用户没提到的需求；\n"
                + "2. 可以补充让指令更可执行的信息（比如要输出什么格式、要处理哪些文件），但不要编造具体数值或文件路径；\n"
                + "3. 不要在改写结果里解释你自己做了什么；\n"
                + "4. 不要调用任何工具，这是纯文本改写任务；\n"
                + "5. 原文已经足够清楚就原样返回。\n\n"
                + "原文：\n" + original;

            var history = new List<AiMessage>
            {
                new() { Role = "user", Content = instruction },
            };

            var reply = await _chat
                .CompleteAsync(history, Array.Empty<AiToolSpec>(), null, CancellationToken.None)
                .ConfigureAwait(true);

            if (!reply.Ok || string.IsNullOrWhiteSpace(reply.Content))
            {
                StatusText = "优化失败：" + AiErrorPhrases.Humanize(reply.Error ?? "模型没返回内容", brief: true);
                return;
            }

            var cleaned = reply.Content.Trim().Trim('"', '“', '”', '\'');

            // 防一手：模型偶尔会把整段解释也吐出来，太长就当失败保留原文
            if (cleaned.Length > original.Length * 4 + 200)
            {
                StatusText = "优化结果异常长，已保留原文";
                return;
            }

            if (InputText.Trim() == original)
            {
                InputText = cleaned;
                StatusText = "要求已整理得更清晰";
            }
            else StatusText = "你已修改输入，保留当前草稿";
            RefreshModelBadge();
        }
        catch (Exception ex)
        {
            StatusText = "优化出错：" + AiErrorPhrases.Humanize(ex.Message, brief: true);
        }
        finally
        {
            IsOptimizing = false;
        }
    }

    /// <summary>会话列表。</summary>
    public ObservableCollection<AiConversation> Conversations { get; } = new();

    /// <summary>当前会话的消息气泡。</summary>
    public ObservableCollection<ChatItem> Messages { get; } = new();

    /// <summary>待发送的附件（拖进对话区的文件）。</summary>
    public ObservableCollection<AiAttachment> Attachments { get; } = new();

    /// <summary>可按文本内联读取的扩展名。</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".json", ".xml", ".yaml", ".yml",
        ".cs", ".py", ".js", ".ts", ".jsx", ".tsx", ".html", ".htm", ".css",
        ".log", ".ini", ".bat", ".ps1", ".sh", ".sql", ".java", ".cpp", ".c", ".h",
        ".mermaid", ".config", ".editorconfig",
    };

    private const int MaxInlineChars = 20000;

    [ObservableProperty]
    private AiConversation? _selectedConversation;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;


    [ObservableProperty]
    private string _workspacePath = string.Empty;

    partial void OnWorkspacePathChanged(string value)
    {
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(StatusBarText));
    }

    [ObservableProperty]
    private bool _isFullDisk;

    [ObservableProperty]
    private string _usageText = string.Empty;

    [ObservableProperty]
    private string _permissionText = string.Empty;

    [ObservableProperty]
    private string _statusText = "就绪";

    /// <summary>发送按钮可用性（有文字或有附件即可发送）。</summary>
    public bool CanSend => !IsBusy && !IsAddingAttachments && !IsOptimizing && (!string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0);

    /// <summary>取消按钮可用性。</summary>
    public bool CanCancel => IsBusy;

    /// <summary>右下角显示的当前模型（主模型配额耗尽时会是 fallback 那个）。</summary>
    [ObservableProperty]
    private string _modelBadgeText = string.Empty;

    /// <summary>用户可选的模型（带消耗标注）。</summary>
    public ObservableCollection<AiModelOption> Models { get; } = new();

    /// <summary>
    /// 用户当前选中的模型。选中后 <see cref="AiChatService.PreferredModel"/> 会被设上，
    /// 后端就只走这一个、不再自动 fallback。
    /// </summary>
    [ObservableProperty]
    private AiModelOption? _selectedModel;

    partial void OnSelectedModelChanged(AiModelOption? value)
    {
        try
        {
            _chat.PreferredModel = value?.Id ?? string.Empty;
        }
        catch
        {
            // 忽略
        }

        RefreshModelBadge();
    }

    /// <summary>提示词优化进行中。</summary>
    [ObservableProperty]
    private bool _isOptimizing;

    /// <summary>能不能点「优化提示词」：有内容、没在发送、没在优化。</summary>
    public bool CanOptimize => !IsBusy && !IsAddingAttachments && !IsOptimizing && InputText.Trim().Length > 0;

    /// <summary>
    /// 是否允许切换会话。
    /// 流式回复期间必须锁住：回复是往「当前会话」的消息集合里追加的，
    /// 中途切走会把内容写进别的会话（用户反馈的「对话串了」）。
    /// </summary>
    public bool CanSwitchConversation => !IsBusy && !IsAddingAttachments && !IsOptimizing;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanSwitchConversation));
        OnPropertyChanged(nameof(CanRegenerate));
        OnPropertyChanged(nameof(CanOptimize));
    }

    partial void OnIsOptimizingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimize));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanSwitchConversation));
    }

    partial void OnInputTextChanged(string value)
    {
        if (!_restoringDraft && SelectedConversation is not null)
        {
            SelectedConversation.DraftText = value;
            _draftDirty = true;
            ScheduleDraftSave();
        }
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanOptimize));
    }

    partial void OnSelectedConversationChanged(AiConversation? value)
    {
        RestoreDraft(value);
        // 记住这次停留的会话，下次进页面直接恢复到它
        if (value is not null && _settings.LastConversationId != value.Id)
        {
            _settings.LastConversationId = value.Id;
            _store.SaveSettings(_settings);
        }

        // 工作区是按会话隔离的，切换会话后工具目录也得跟着换
        _tools = CreateTools();

        Messages.Clear();
        _history = new List<AiMessage>();
        _artifacts.Clear();
        ResetPlan();
        RefreshStatusBar();

        if (value is null)
        {
            return;
        }

        foreach (var message in value.Messages)
        {
            // 产物卡：只还原卡片，不进 _history（模型不认识这个角色）。
            // 文件被删也照常还原——卡片自己会显示「文件已不存在」，消息不能丢。
            if (message.Role == "artifact")
            {
                _artifacts.Add(message);
                Messages.Add(ChatItem.FromArtifactMessage(message, WorkspacePath));
                continue;
            }

            // 系统内部纠错提示不是用户说的话，恢复时丢掉（否则模型会一直以为用户说过）
            if (message.Role == "user" && AiInternalMarkup.IsSystemCorrection(message.Content))
            {
                continue;
            }

            // 过滤流式中断留下的空占位（空 assistant 消息会让下一轮请求被服务端拒绝）
            var isEmptyAssistant = message.Role == "assistant"
                                   && string.IsNullOrWhiteSpace(message.Content)
                                   && !message.IsError
                                   && message.ToolCalls is not { Count: > 0 };

            if (isEmptyAssistant)
            {
                continue;
            }

            // 清洗历史：旧会话里可能存着网关泄漏的 <result> 内部推理标记
            // （有一次存了 28213 字、3098 个空标记）。这些垃圾如果原样回传给模型，
            // 会持续污染上下文、把模型带进同样的循环。恢复时就地清掉。
            if (message.Role == "assistant" && !string.IsNullOrEmpty(message.Content))
            {
                // 先清 DSML 泄漏（工具调用标记），再清内部推理标记
                var dsml = AiDsmlParser.Parse(message.Content);

                if (dsml.HasDsml)
                {
                    message.Content = dsml.CleanedText;
                }

                var markup = AiInternalMarkup.Strip(message.Content);

                if (markup.HasInternal)
                {
                    message.Content = markup.CleanedText;
                    message.Reasoning = string.IsNullOrWhiteSpace(message.Reasoning)
                        ? markup.InternalText
                        : message.Reasoning + "\n\n" + markup.InternalText;

                    // 洗完正文空了（整条都是内部推理）→ 这条消息没有价值，
                    // 更不能留一条空 assistant 消息在历史里（下一轮请求可能被服务端拒）
                    if (message.Content.Length == 0 && message.ToolCalls is not { Count: > 0 })
                    {
                        continue;
                    }
                }
            }

            _history.Add(message);

            // 工具结果属于「过程」：归并到最近一条 AI 消息里（默认折叠），
            // 不再单独占一行——之前从磁盘恢复旧会话时会把它们整条摊开显示。
            if (message.Role == "tool")
            {
                var owner = Messages.LastOrDefault(m => m.Role == "assistant");
                owner?.Steps.Add($"{message.ToolName ?? "工具"} → {Shorten(message.Content, 160)}");
                continue;
            }

            Messages.Add(ToBubble(message));
        }
    }

    partial void OnIsFullDiskChanged(bool value)
    {
        _settings.PermissionMode = value ? AiPermissionMode.FullDisk : AiPermissionMode.WorkspaceOnly;

        // 权限变了就把「本次会话都允许」作废，重新按新权限确认
        _writesApprovedForSession = false;
        _tools = CreateTools();
        _store.SaveSettings(_settings);
        UpdateStatusTexts();

        if (value)
        {
            _shell.ShowToast("权限已放开", "AI 将可在任意路径读写文件，且不再逐次确认。", ControlAppearance.Caution);
        }
        else
        {
            _shell.ShowToast("权限已收紧", "AI 只能在指定工作区内操作，写文件前会向你确认。", ControlAppearance.Success);
        }
    }

    [RelayCommand]
    private void NewConversation()
    {
        if (!CanSwitchConversation) return;
        ConversationSearch = string.Empty;
        if (SelectedConversation is not null && Messages.Count == 0 && string.IsNullOrWhiteSpace(InputText) && Attachments.Count == 0) return;

        var now = DateTime.Now;
        var conversation = new AiConversation { Title = "新对话", UpdatedAt = now };

        // 每个会话一个独立目录（时间命名），附件与产出都放这里，删除会话记录时保留文件
        conversation.StorageKey = $"{now:yyyyMMdd-HHmmss}_{conversation.Id[..4]}";
        Conversations.Insert(0, conversation);
        SelectedConversation = conversation;
        InputText = string.Empty;
        Persist();
    }

    [RelayCommand]
    private void DeleteConversation(AiConversation? conversation)
    {
        if (!CanSwitchConversation || conversation is null)
        {
            return;
        }

        var wasSelected = ReferenceEquals(SelectedConversation, conversation);
        Conversations.Remove(conversation);
        // 仅删除会话记录，老师生成的文件保留在工作区，避免误删成果。

        if (wasSelected || SelectedConversation is null)
        {
            SelectedConversation = Conversations.FirstOrDefault();
            if (SelectedConversation is null)
            {
                NewConversation();
            }
        }

        Persist();
    }

    /// <summary>进入重命名状态（就地编辑标题）。</summary>
    [RelayCommand]
    private void RenameConversation(AiConversation? conversation)
    {
        if (conversation is null)
        {
            return;
        }

        conversation.RenameDraft = conversation.Title;
        conversation.IsEditing = true;
    }

    /// <summary>提交重命名。</summary>
    [RelayCommand]
    private void CommitRename(AiConversation? conversation)
    {
        if (conversation is null)
        {
            return;
        }

        var title = (conversation.RenameDraft ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(title))
        {
            conversation.Title = title;
        }

        conversation.IsEditing = false;
        Persist();
    }

    /// <summary>放弃重命名。</summary>
    [RelayCommand]
    private void CancelRename(AiConversation? conversation)
    {
        if (conversation is not null)
        {
            conversation.IsEditing = false;
        }
    }

    [RelayCommand]
    private void ChooseWorkspace()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 AI 工作区（AI 只能在此目录内读写）",
        };

        if (Directory.Exists(WorkspacePath))
        {
            dialog.InitialDirectory = WorkspacePath;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        WorkspacePath = dialog.FolderName;
        _settings.WorkspaceDirectory = dialog.FolderName;
        _tools = CreateTools();
        _store.SaveSettings(_settings);
        UpdateStatusTexts();
        _shell.ShowToast("工作区已设置", dialog.FolderName, ControlAppearance.Success);
    }

    [RelayCommand]
    private void OpenWorkspace()
    {
        try
        {
            if (!Directory.Exists(WorkspacePath))
            {
                Directory.CreateDirectory(WorkspacePath);
            }

            Process.Start(new ProcessStartInfo(WorkspacePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.ShowToast("提示", ex.Message, ControlAppearance.Caution);
        }
    }

    /// <summary>产物卡上的「打开」：用系统默认程序打开生成的文件。</summary>
    [RelayCommand]
    private void OpenArtifact(ChatItem? item)
    {
        if (item?.ArtifactPath is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            if (!File.Exists(path))
            {
                item.RefreshArtifactState();
                _shell.ShowToast("文件已不存在", "可能被移动或删除了，看看它原来的位置？", ControlAppearance.Caution);
                return;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.ShowToast("打不开这个文件", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Danger);
        }
    }

    /// <summary>产物卡上的「打开所在文件夹」：资源管理器里选中该文件。</summary>
    [RelayCommand]
    private void OpenArtifactFolder(ChatItem? item)
    {
        if (item?.ArtifactPath is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                // explorer.exe /select,"路径" —— 打开父目录并直接选中文件
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            item.RefreshArtifactState();

            var folder = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                return;
            }

            _shell.ShowToast("文件已不存在", "连它所在的文件夹也被移动或删除了。", ControlAppearance.Caution);
        }
        catch (Exception ex)
        {
            _shell.ShowToast("打不开文件夹", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Danger);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
        StatusText = "正在取消…";
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsAddingAttachments) return;
        var text = InputText.Trim();
        if (text.Length == 0 && Attachments.Count == 0)
        {
            return;
        }

        if (SelectedConversation is null)
        {
            NewConversation();
        }

        var pending = Attachments.ToList();
        var attachmentBlock = BuildAttachmentBlock(pending, ConversationRelativePath());

        InputText = string.Empty;
        Attachments.Clear();
        OnPropertyChanged(nameof(CanSend));

        IsBusy = true;
        StatusText = "正在请求模型…";

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        // 界面只显示用户输入 + 附件名；回传给模型的内容里才带附件正文
        var displayText = text;
        if (pending.Count > 0)
        {
            var names = "📎 " + string.Join("、", pending.Select(a => a.Name));
            displayText = displayText.Length > 0 ? displayText + "\n\n" + names : names;
        }

        var modelContent = string.IsNullOrWhiteSpace(attachmentBlock)
            ? text
            : (text.Length > 0 ? text + "\n\n" : string.Empty) + attachmentBlock;

        var imagePaths = pending
            .SelectMany(a => a.IsImage
                ? new[] { a.WorkspaceFullPath }
                : a.ExtractedImages ?? (IReadOnlyList<string>)Array.Empty<string>())
            .Where(File.Exists)
            .ToList();

        var userMessage = new AiMessage
        {
            Role = "user",
            Content = modelContent,
            DisplayContent = displayText,
            Images = imagePaths.Count > 0 ? imagePaths : null,
        };
        _history.Add(userMessage);
        Messages.Add(new ChatItem { Role = "user", Content = displayText });

        // 长对话会把 _history 撑爆模型窗口，发请求前先压一遍
        CompactHistoryIfNeeded();

        if (SelectedConversation is not null && SelectedConversation.Title == "新对话")
        {
            var seed = text.Length > 0 ? text : (pending.FirstOrDefault()?.Name ?? "新对话");
            SelectedConversation.Title = seed.Length > 24 ? seed[..24] + "…" : seed;
        }

        Persist();

        try
        {
            var anomalyRetries = 0;

            // 请求次数只用于状态条显示，不设上限：任务该跑几轮就跑几轮，
            // 不再按次数/轮次掐断（长任务被截断是用户投诉最多的问题）。
            _taskApiCalls = 0;
            _taskNetworked = false;
            ResetPlan();
            RefreshStatusBar();

            while (true)
            {
                _taskApiCalls++;
                RefreshStatusBar();
                token.ThrowIfCancellationRequested();

                var bubble = new ChatItem { Role = "assistant", IsStreaming = true };
                Messages.Add(bubble);

                // 助手消息在「收到第一个流式增量」时才放进历史：
                // ① 这样请求体里不会带一条「尚未生成」的空 assistant 消息；
                // ② 一旦开始输出就立刻入历史，之后边流边写，进程被关/断流也不会丢。
                var assistantMessage = new AiMessage { Role = "assistant" };
                var assistantAdded = false;

                void EnsureAssistantInHistory()
                {
                    if (assistantAdded)
                    {
                        return;
                    }

                    assistantAdded = true;
                    _history.Add(assistantMessage);
                }

                var lastSave = DateTime.UtcNow;

                var progress = new Progress<AiStreamUpdate>(update =>
                {
                    if (!string.IsNullOrEmpty(update.Status))
                    {
                        StatusText = update.Status;
                    }

                    if (!string.IsNullOrEmpty(update.ContentDelta))
                    {
                        EnsureAssistantInHistory();
                        bubble.Content += update.ContentDelta;
                        assistantMessage.Content = bubble.Content;
                    }

                    if (!string.IsNullOrEmpty(update.ReasoningDelta))
                    {
                        EnsureAssistantInHistory();
                        bubble.Reasoning += update.ReasoningDelta;
                        assistantMessage.Reasoning = bubble.Reasoning;
                    }

                    // 流式期间每 1.5 秒落盘一次（不逐字写盘）
                    if ((DateTime.UtcNow - lastSave).TotalMilliseconds >= 1500)
                    {
                        lastSave = DateTime.UtcNow;
                        Persist();
                    }
                });

                var result = await _chat
                    .CompleteAsync(_history, AiFileTools.Specs, progress, token)
                    .ConfigureAwait(true);

                bubble.IsStreaming = false;

                if (!result.Ok)
                {
                    // 配额用尽：这是「用户需要做决定」的情况，必须打断他 ——
                    // 提示换模型，然后停止任务，别让他对着转圈干等。
                    if (result.QuotaExhausted)
                    {
                        var advice = "当前模型的配额已经用尽。\n\n"
                                     + "请点上方的模型下拉框，换一个模型再试。";

                        bubble.Role = "error";
                        bubble.Content = "【配额已用尽，任务已停止】\n\n" + advice;
                        assistantMessage.IsError = true;
                        assistantMessage.Content = bubble.Content;
                        StatusText = "模型配额已用尽，请更换模型";
                        Persist();

                        try
                        {
                            System.Windows.MessageBox.Show(
                                advice,
                                "配额已用尽",
                                System.Windows.MessageBoxButton.OK,
                                System.Windows.MessageBoxImage.Warning);
                        }
                        catch
                        {
                            // 弹窗失败也不能让任务卡住
                        }

                        break;
                    }

                    bubble.Role = "error";
                    bubble.Content = AiTextSanitizer.Redact(
                        AiErrorPhrases.Humanize(result.Error ?? "请求失败。"));
                    assistantMessage.IsError = true;

                    // 模型那份留原文（下一轮它可能自己纠错），界面与落盘用人话
                    assistantMessage.Content = result.Error ?? "请求失败。";
                    assistantMessage.DisplayContent = bubble.Content;
                    StatusText = "请求失败";
                    Persist();
                    _shell.ShowToast(
                        "AI 请求失败",
                        AiErrorPhrases.Humanize(result.Error ?? "未知错误", brief: true),
                        ControlAppearance.Danger);
                    break;
                }

                // 用消毒后的完整文本覆盖（流式拼接可能残留孤立代理项）。
                // 注意两份分开：回传给模型的保持原文（它要看到真实错误/数据才能自己纠错），
                // 界面与落盘的那份做脱敏（traceback、base64、整屏文件内容不进对话框）。
                assistantMessage.Content = AiTextSanitizer.Clean(result.Content);
                assistantMessage.Reasoning = AiTextSanitizer.Clean(result.Reasoning);
                assistantMessage.DisplayContent = AiTextSanitizer.Redact(result.Content);

                bubble.Content = assistantMessage.DisplayContent;
                bubble.Reasoning = assistantMessage.Reasoning;

                // 计划条：从这轮回复里解析「我打算这么做」那段，并推进「第 N 步完成」
                UpdatePlanFromText(result.Content);
                assistantMessage.ToolCalls = result.ToolCalls.Count > 0 ? result.ToolCalls.ToList() : null;

                // 有工具调用、或有正文/思考 → 入历史；什么都没有 → 不入（避免空消息）
                if (!assistantAdded
                    && (assistantMessage.Content.Length > 0
                        || assistantMessage.Reasoning.Length > 0
                        || assistantMessage.ToolCalls is { Count: > 0 }))
                {
                    EnsureAssistantInHistory();
                }

                Persist();

                UpdateStatusTexts();

                if (result.ToolCalls.Count == 0)
                {
                    // 异常轮：输出被 max_tokens 截断，或网关把 DSML 工具调用标记漏进了正文
                    // （模型本该调工具，却没拿到结构化 tool_calls）。
                    // 这两种都不是「模型说完了」——以前在这里直接 break，
                    // 于是用户看到的就是「活没干完，任务却报完成」。
                    var truncated = result.FinishReason == "length";

                    // 异常轮：截断 / DSML 泄漏 / 只有内部推理没有正文 / 空转循环吐标记
                    var abnormal = truncated
                                   || result.DsmlLeak
                                   || result.ReasoningOnly
                                   || result.MarkerLoop;

                    if (!abnormal)
                    {
                        StatusText = "完成";
                        break;
                    }

                    if (anomalyRetries >= MaxAnomalyRetries)
                    {
                        StatusText = "输出异常，已停止";
                        Messages.Add(new ChatItem
                        {
                            Role = "error",
                            Content = result.MarkerLoop
                                ? "模型连续多次陷入重复输出内部标记的循环，已停止。请重试，或把任务拆小一点。"
                                : result.ReasoningOnly
                                    ? "模型连续多次只输出了内部思考、没有给出可读回答，已停止。请重试或换个说法。"
                                    : result.DsmlLeak
                                        ? "模型连续多次输出了无法解析的工具调用标记，已停止。请重试，或换个说法让它用现有工具完成。"
                                        : "模型输出连续多次被长度限制截断，已停止。可以把任务拆小一点再试。",
                        });
                        Persist();
                        break;
                    }

                    anomalyRetries++;

                    // 这一轮正文是空的（只有内部推理）→ 把这条空 assistant 消息从历史里摘掉，
                    // 否则下一轮请求会带着一条空消息出去
                    if (assistantMessage.Content.Length == 0)
                    {
                        _history.Remove(assistantMessage);
                    }

                    StatusText = result.MarkerLoop
                        ? "模型陷入重复输出，正在重试…"
                        : result.ReasoningOnly
                            ? "只输出了思考内容，正在重试…"
                            : result.DsmlLeak
                                ? "工具调用格式异常，正在重试…"
                                : "输出被截断，正在续写…";

                    // 追加一条纠正提示，让模型换种方式再来一轮
                    _history.Add(new AiMessage
                    {
                        Role = "user",
                        Content = AiInternalMarkup.SystemCorrectionMarker + BuildCorrectionPrompt(result),
                    });

                    Messages.Add(new ChatItem { Role = "tool", Content = $"（{StatusText}）" });
                    Persist();

                    await Task.Delay(600, token).ConfigureAwait(true);
                    continue;
                }

                // 正常拿到工具调用，说明这一轮是健康的，重置异常计数
                anomalyRetries = 0;

                foreach (var call in result.ToolCalls)
                {
                    token.ThrowIfCancellationRequested();

                    // 工具活动条：这一轮里连续的工具调用收进同一个分组，默认折叠成
                    // 「✓ 已完成 3 步」，展开才看每一行（工具名中英并列，便于对照日志）。
                    bubble.ToolCalls ??= new ObservableCollection<ToolCallEntry>();

                    var entry = new ToolCallEntry
                    {
                        Tool = call.Name,
                        ToolLabel = AiErrorPhrases.Label(call.Name),
                        Target = DescribeToolTarget(call.Name, call.Arguments),
                        Status = ToolCallEntry.StatusRunning,
                    };

                    bubble.ToolCalls.Add(entry);
                    bubble.RefreshToolGroup();

                    if (call.Name is "web_search" or "web_fetch")
                    {
                        _taskNetworked = true;
                        RefreshStatusBar();
                    }

                    StatusText = $"正在{AiErrorPhrases.Label(call.Name).Split('（')[0]}…";

                    var clock = Stopwatch.StartNew();
                    var output = await Task.Run(() => _tools.ExecuteAsync(call.Name, call.Arguments, token), token).ConfigureAwait(true);
                    clock.Stop();

                    var (status, digest) = ClassifyToolOutput(output);
                    entry.DurationMs = clock.ElapsedMilliseconds;
                    entry.ErrorOrDigest = digest;
                    entry.Status = status;
                    bubble.RefreshToolGroup();

                    var toolMessage = new AiMessage
                    {
                        Role = "tool",
                        ToolCallId = call.Id,
                        ToolName = call.Name,
                        Content = output,
                    };
                    _history.Add(toolMessage);

                    // 工具调用不再往「过程」里塞一行文字：现在有专门的活动条（带状态和耗时），
                    // 两处都写会重复。

                    // 写入类工具成功 → 往对话里插一张产物卡（点一下就能打开文件，
                    // 不用再去目录里翻）。同一轮的多个产物各占一张，不合并。
                    foreach (var artifact in ChatItem.CreateArtifactsFromToolResult(call.Name, output, WorkspacePath))
                    {
                        foreach (var previous in Messages.Where(m => m.IsArtifact && string.Equals(m.ArtifactPath, artifact.ArtifactPath, StringComparison.OrdinalIgnoreCase)).ToList()) Messages.Remove(previous);
                        _artifacts.RemoveAll(m => string.Equals(m.ArtifactPath, artifact.ArtifactPath, StringComparison.OrdinalIgnoreCase));
                        Messages.Add(artifact);

                        // 卡片同时记一条 artifact 消息：它只进会话文件、不进 _history，
                        // 模型上下文里不会多出一条不认识的角色。
                        _artifacts.Add(artifact.ToArtifactMessage());

                        StatusText = $"已生成 {artifact.ArtifactName}（{artifact.ArtifactSizeText}）";
                    }

                    Persist();
                }

                CompactHistoryIfNeeded();
                StatusText = "模型正在继续…";

                // 轮次之间稍作停顿，避免连续请求把通道打到限流
                await Task.Delay(1200, token).ConfigureAwait(true);
            }

            FinishPlan();
            Persist();
            UpdateStatusTexts();
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消";
            Messages.Add(new ChatItem { Role = "tool", Content = "已取消本次请求。" });
            Persist();
        }
        catch (Exception ex)
        {
            StatusText = AiErrorPhrases.Humanize(ex.Message, brief: true);
            Messages.Add(new ChatItem
            {
                Role = "error",
                Content = AiTextSanitizer.Redact(AiErrorPhrases.Humanize(ex.Message)),
            });
            Persist();
            _shell.ShowToast("AI 办公出错", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Danger);
        }
        finally
        {
            foreach (var item in Messages)
            {
                item.IsStreaming = false;
                foreach (var entry in item.ToolCalls ?? new ObservableCollection<ToolCallEntry>())
                {
                    if (entry.Status != ToolCallEntry.StatusRunning) continue;
                    entry.Status = ToolCallEntry.StatusSkipped;
                    entry.ErrorOrDigest = "任务已停止";
                }
                item.RefreshToolGroup();
            }
            CompleteInterruptedToolCalls(_history);
            Persist();
            // 取消/异常也要收尾：不留一个假装还在跑的计划步骤
            FinishPlan();
            RefreshStatusBar();
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;

            if (_store.LastSaveError is { Length: > 0 } saveError)
            {
                _shell.ShowToast("会话保存失败", saveError, ControlAppearance.Caution);
            }
        }
    }

    /// <summary>同步导入入口供既有调用方兼容；页面使用 AddAttachmentsAsync 避免阻塞 UI。</summary>
    public void AddAttachments(IReadOnlyList<string> paths)
    {
        if (!CanSwitchConversation || paths.Count == 0) return;
        try
        {
            var root = EnsureWorkspace();
            var folder = ConversationFolder();
            foreach (var path in paths)
            {
                if (Attachments.Any(a => string.Equals(a.SourcePath, path, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    var item = string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase)
                        ? ImportAttachmentAsync(path, root, folder, null, CancellationToken.None).GetAwaiter().GetResult()
                        : ImportAttachment(path, root, folder);
                    if (item is not null) Attachments.Add(item);
                }
                catch (Exception ex) { _shell.ShowToast("材料读取失败", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Caution); }
            }
            StatusText = $"已添加 {Attachments.Count} 份材料";
            SaveDraft();
        }
        catch (Exception ex) { _shell.ShowToast("无法添加材料", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Caution); }
    }

    [RelayCommand]
    private void RemoveAttachment(AiAttachment? attachment)
    {
        if (attachment is null)
        {
            return;
        }

        Attachments.Remove(attachment);
        OnPropertyChanged(nameof(CanSend));
    }

    private string EnsureWorkspace()
    {
        var root = string.IsNullOrWhiteSpace(_settings.WorkspaceDirectory)
            ? AiSettings.DefaultWorkspace
            : _settings.WorkspaceDirectory;

        Directory.CreateDirectory(root);
        return Path.GetFullPath(root);
    }

    /// <summary>某个会话的专属目录（工作区下 _conversations/&lt;时间名&gt;）。</summary>
    private string ConversationFolder(AiConversation? conversation = null)
    {
        var root = EnsureWorkspace();
        var target = conversation ?? SelectedConversation;
        var key = string.IsNullOrWhiteSpace(target?.StorageKey) ? "default" : target!.StorageKey;
        return Path.Combine(root, "_conversations", key);
    }

    /// <summary>会话目录相对工作区的路径（给模型看的）。</summary>
    private string ConversationRelativePath()
    {
        try
        {
            var root = EnsureWorkspace();
            return Path.GetRelativePath(root, ConversationFolder()).Replace('\\', '/');
        }
        catch
        {
            return "_conversations";
        }
    }

    /// <summary>把附件拼进回传给模型的内容（含工作区相对路径，便于模型用 read_file 深读）。</summary>
    private static string BuildAttachmentBlock(IReadOnlyList<AiAttachment> items, string conversationRelative)
    {
        if (items.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine($"本会话目录：{conversationRelative}（产出文件建议放这里）");
        builder.AppendLine("【附件】材料已复制到当前会话目录，可用 read_file 读取（下方为文件绝对路径，请直接使用）：");

        foreach (var item in items)
        {
            builder.AppendLine($"- {item.Name}（{item.SizeText}）：{item.WorkspaceFullPath}");

            if (item.IsImage)
            {
                builder.AppendLine("  （图片：已作为图像随本条消息一起发送，可直接查看并依据图像内容回答）");
            }
            else
            {
                if (item.TextPreview is not null)
                {
                    builder.AppendLine("  内容：");
                    builder.AppendLine("  ```");
                    builder.AppendLine(item.TextPreview);
                    builder.AppendLine("  ```");
                }

                if (item.ExtractedImages is { Count: > 0 } pdfPages)
                {
                    builder.AppendLine($"  （PDF 扫描页已转为 {pdfPages.Count} 张图片，随本条消息一起发送，可直接查看图像内容）");
                }
                else if (item.TextPreview is null)
                {
                    builder.AppendLine("  （二进制或非文本文件，只能看到文件名与大小；如需内容请提供文本版本）");
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>写文件前的确认（仅工作区模式触发）。</summary>
    /// <summary>根据异常类型生成纠错提示，让模型换种方式再来一轮。</summary>
    private static string BuildCorrectionPrompt(AiTurnResult result)
    {
        if (result.MarkerLoop)
        {
            return "上一轮你陷入了重复输出内部标记的循环。请停止重复，直接给出面向用户的回答或调用工具，"
                   + "不要输出任何形如 <result> 的内部标记。";
        }

        if (result.ReasoningOnly)
        {
            return "上一轮你只输出了内部思考内容，没有给用户可读的回答。"
                   + "请直接给出面向用户的回答（思考过程不需要写出来），不要输出任何形如 <result> 的内部标记。";
        }

        if (result.DsmlLeak)
        {
            return "上一轮你输出的工具调用标记无法被解析。请只通过平台提供的结构化工具调用接口发起调用，"
                   + "不要在正文里输出任何形如 ｜DSML｜ 的标记。";
        }

        return "上一轮你的输出被长度限制截断了。请接着上一轮继续，把没做完的部分做完。";
    }

    /// <summary>
    /// 写文件前的确认。
    /// <para>
    /// 以前用 <c>System.Windows.MessageBox.Show</c>：WPF 的 MessageBox 无法指定 owner，
    /// 在 Windows 11 + Mica 窗口下经常弹到主窗口<b>后面</b>——用户看不见它，但它在等点击，
    /// 界面就像卡死；等点到了若选了「否」，模型又会停下，看起来像「任务断了」。
    /// </para>
    /// 现在用带 owner 且 Topmost 的自定义窗口，一定能被看到；并提供「本次会话都允许」
    /// 避免连续写多个文件时反复打断。
    /// </summary>
    private Task<bool> ConfirmWriteAsync(AiWriteRequest request)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(() => ConfirmWriteAsync(request)).Task.Unwrap();
        if (_writesApprovedForSession)
        {
            return Task.FromResult(true);
        }

        var action = request.IsNewFile
            ? $"新建文件（{request.Content.Length:N0} 字符）"
            : $"覆盖已有文件（原 {request.ExistingLength:N0} 字节 → 新 {request.Content.Length:N0} 字符）";

        var preview = Shorten(request.Content, 1200);

        // 先告诉用户程序在等他，别让人以为卡死
        StatusText = $"等待你确认写入：{Path.GetFileName(request.FullPath)}";

        try
        {
            var window = new AiWriteConfirmWindow(request.FullPath, action, preview)
            {
                Owner = System.Windows.Application.Current?.MainWindow,
            };

            window.ShowDialog();

            if (window.Allowed && window.AllowForRestOfSession)
            {
                _writesApprovedForSession = true;
            }

            return Task.FromResult(window.Allowed);
        }
        catch
        {
            // 没有主窗口（例如自动化场景）时退回到 MessageBox
            var message =
                $"AI 请求写入本地文件：\n\n{request.FullPath}\n\n操作：{action}\n\n" +
                $"内容预览：\n{preview}\n\n是否允许？";

            var answer = System.Windows.MessageBox.Show(
                message,
                "AI 写入确认",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No);

            return Task.FromResult(answer == System.Windows.MessageBoxResult.Yes);
        }
    }

    private void UpdateStatusTexts()
    {
        // 顶部只留一行用量（网关没有余额接口，所有 billing 路径都是 404）
        UsageText = "用量：" + _chat.SessionUsage.Format();
        PermissionText = IsFullDisk
            ? "权限：全盘（写文件不确认）"
            : "权限：仅工作区（写前确认）";
    }

    /// <summary>把当前会话状态落盘（每步都存，保证重启/切页不丢）。</summary>
    // ================= 工具活动条 / 计划条 / 状态条 =================

    /// <summary>计划行：`> 1. 提取试卷结构`。</summary>
    private static readonly Regex PlanLinePattern = new(
        @"^>\s*(\d{1,2})\s*[.、．]\s*(.+)$",
        RegexOptions.Compiled);

    /// <summary>进度句：「第 2 步完成」「第 3 步失败」。</summary>
    private static readonly Regex PlanProgressPattern = new(
        @"第\s*(\d{1,2})\s*步\s*(完成|做完|搞定|失败|没成功|出错)",
        RegexOptions.Compiled);

    /// <summary>
    /// 从 AI 的回复里解析计划（不让模型额外输出结构化数据，就用它自己写的
    /// 「我打算这么做：」+「> 1. …」那段）。
    /// </summary>
    public static List<PlanStep> ParsePlanSteps(string? text)
    {
        var steps = new List<PlanStep>();

        if (string.IsNullOrWhiteSpace(text))
        {
            return steps;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var header = Array.FindIndex(lines, line => line.Contains("我打算这么做", StringComparison.Ordinal));
        var start = header >= 0 ? header + 1 : 0;

        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i].Trim();

            var match = PlanLinePattern.Match(line);

            if (match.Success)
            {
                steps.Add(new PlanStep
                {
                    Index = int.Parse(match.Groups[1].Value),
                    Title = match.Groups[2].Value.Trim(),
                    State = PlanStep.StatePending,
                });
                continue;
            }

            if (line.Length == 0)
            {
                continue;
            }

            // 计划块到第一条普通正文为止（有标题时严格些；没标题时靠下面的「至少两行」兜底）
            if (header >= 0)
            {
                break;
            }
        }

        // 没有标题行时，孤零零一行不算计划（避免把正文里的引用当成计划）
        if (header < 0 && steps.Count < 2)
        {
            steps.Clear();
        }

        return steps;
    }

    /// <summary>把「第 N 步完成 / 失败」落到对应步骤上（序号匹配不到就不动）。</summary>
    public static void ApplyPlanProgress(IList<PlanStep> steps, string? text)
    {
        if (steps.Count == 0)
        {
            return;
        }

        if (!string.IsNullOrEmpty(text))
        {
            foreach (Match match in PlanProgressPattern.Matches(text))
            {
                var index = int.Parse(match.Groups[1].Value);
                var step = steps.FirstOrDefault(s => s.Index == index);

                if (step is null)
                {
                    continue;
                }

                var word = match.Groups[2].Value;
                step.State = word is "失败" or "没成功" or "出错"
                    ? PlanStep.StateFailed
                    : PlanStep.StateDone;

                // 「第 N 步完成」意味着前面的步骤也做完了：把还挂着「进行中」的更早步骤一并收掉，
                // 免得进度条上永远停着一个装作在跑的圈。
                if (step.State == PlanStep.StateDone)
                {
                    foreach (var earlier in steps.Where(s => s.Index < index && s.State == PlanStep.StateRunning))
                    {
                        earlier.State = PlanStep.StateDone;
                    }
                }
            }
        }

        // 没有「进行中」的步骤时，把第一个还没做的标成进行中
        if (steps.All(s => s.State != PlanStep.StateRunning))
        {
            var next = steps.FirstOrDefault(s => s.State == PlanStep.StatePending);

            if (next is not null)
            {
                next.State = PlanStep.StateRunning;
            }
        }
    }

    /// <summary>用一段 AI 回复刷新计划条：解析出新计划就换掉旧的，否则只推进进度。</summary>
    private void UpdatePlanFromText(string? text)
    {
        var parsed = ParsePlanSteps(text);

        if (parsed.Count > 0)
        {
            PlanSteps.Clear();

            foreach (var step in parsed)
            {
                PlanSteps.Add(step);
            }
        }

        ApplyPlanProgress(PlanSteps, text);
        RefreshPlan();
    }

    /// <summary>任务结束时把「⋯ 进行中」收回成「○ 未开始」，不留一个假装还在跑的圈。</summary>
    private void FinishPlan()
    {
        foreach (var step in PlanSteps.Where(s => s.State == PlanStep.StateRunning))
        {
            step.State = PlanStep.StatePending;
        }

        RefreshPlan();
    }

    /// <summary>开新任务时清空计划条。</summary>
    private void ResetPlan()
    {
        PlanSteps.Clear();
        RefreshPlan();
    }

    private void RefreshPlan()
    {
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(PlanProgressText));
    }

    private void RefreshStatusBar()
    {
        OnPropertyChanged(nameof(StatusBarText));
        OnPropertyChanged(nameof(StatusBarGlyph));
    }

    /// <summary>工具活动条上的「对象」：文件名 / 查询词 / 包名 / 网址。</summary>
    public static string DescribeToolTarget(string toolName, string? argumentsJson)
    {
        string path = string.Empty;
        string query = string.Empty;

        try
        {
            var args = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);

            path = args?["path"]?.GetValue<string>() ?? string.Empty;
            query = args?["query"]?.GetValue<string>()
                    ?? args?["package"]?.GetValue<string>()
                    ?? args?["url"]?.GetValue<string>()
                    ?? string.Empty;
        }
        catch
        {
            // 参数不是合法 JSON：下面退回截断原文
        }

        switch (toolName)
        {
            case "write_file":
            case "write_docx":
            case "write_xlsx":
            case "write_pptx":
            case "read_file":
            case "pdf_to_word":
                return path.Length == 0
                    ? Shorten(argumentsJson ?? string.Empty, 40)
                    : Shorten(Path.GetFileName(path), 40);

            case "list_files":
            case "create_directory":
                return Shorten(string.IsNullOrEmpty(path) ? "工作区" : Path.GetFileName(path.TrimEnd('\\', '/')), 40);

            case "web_search":
            case "search_tool":
            case "web_fetch":
                return Shorten(query, 40);

            case "install_tool":
                return Shorten(query, 40);

            case "run_python":
            case "run_node":
                return "脚本";

            default:
                return Shorten(argumentsJson ?? string.Empty, 40);
        }
    }

    /// <summary>工具结果 → 活动条状态 + 一句话说明。</summary>
    public static (string Status, string? Digest) ClassifyToolOutput(string? output)
    {
        var text = (output ?? string.Empty).Trim();

        if (text.Length == 0)
        {
            return (ToolCallEntry.StatusFailed, "没有任何返回");
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject result && result["ok"] is JsonValue flag && flag.TryGetValue<bool>(out var ok))
                return ok ? (ToolCallEntry.StatusSuccess, null) : (ToolCallEntry.StatusFailed, Shorten(result["error"]?.ToString() ?? "执行未完成，请查看工具返回值", 100));
        }
        catch (System.Text.Json.JsonException) { }
        if (Regex.IsMatch(text, @"^退出码\s+(?!0(?:\s|$))-?\d+")) return (ToolCallEntry.StatusFailed, Shorten(text, 100));

        if (text.Contains("用户拒绝", StringComparison.Ordinal))
        {
            return (ToolCallEntry.StatusSkipped, "你拒绝了这一步");
        }

        var failed = AiErrorPhrases.LooksLikeError(text)
                     || text.Contains("失败", StringComparison.Ordinal)
                     || text.Contains("不可用", StringComparison.Ordinal)
                     || text.Contains("不能为空", StringComparison.Ordinal);

        if (failed)
        {
            return (ToolCallEntry.StatusFailed, Shorten(AiErrorPhrases.Humanize(text, brief: true), 60));
        }

        return (ToolCallEntry.StatusSuccess, null);
    }

    private void Persist()
    {
        List<AiConversation> snapshot;

        lock (_persistLock)
        {
            if (SelectedConversation is not null)
            {
                // 产物卡按时间嵌回消息列表（它不在 _history 里，不能直接混进回传上下文）
                SelectedConversation.Messages = _history
                    .Concat(_artifacts)
                    .OrderBy(m => m.Time)
                    .ToList();
                SelectedConversation.UpdatedAt = DateTime.Now;
            }

            // 深拷贝一份：接下来要在后台线程序列化，而 UI 线程可能在同时改这些对象，
            // 直接传引用会有竞态（之前同步写盘也会让每次输出都卡顿一下）
            snapshot = Conversations.Select(CloneForSave).ToList();
        }

        // 合并等待中的快照并串行写盘，旧快照不会在新快照之后覆盖文件。
        _store.QueueConversationsSave(snapshot);
    }

    private static AiConversation CloneForSave(AiConversation source) => new()
    {
        Id = source.Id,
        Title = source.Title,
        UpdatedAt = source.UpdatedAt,
        StorageKey = source.StorageKey,
        DraftText = source.DraftText,
        DraftAttachments = source.DraftAttachments.ToList(),
        Messages = source.Messages.Select(m => new AiMessage
        {
            Role = m.Role,
            Content = m.Content,
            DisplayContent = m.DisplayContent,
            Images = m.Images?.ToList(),
            Reasoning = m.Reasoning,
            ToolCallId = m.ToolCallId,
            ToolName = m.ToolName,
            ToolCalls = m.ToolCalls?.Select(c => new AiToolCall
            {
                Id = c.Id,
                Name = c.Name,
                Arguments = c.Arguments,
            }).ToList(),
            IsError = m.IsError,
            // 产物卡字段：老会话里没有这两个字段，反序列化出来就是 null
            ArtifactPath = m.ArtifactPath,
            ArtifactName = m.ArtifactName,
            ArtifactSize = m.ArtifactSize,
            ArtifactVerified = m.ArtifactVerified,
            Time = m.Time,
        }).ToList(),
    };

    private static ChatItem ToBubble(AiMessage message) => new()
    {
        Role = message.IsError ? "error" : message.Role,
        Content = string.IsNullOrEmpty(message.DisplayContent) ? message.Content : message.DisplayContent!,
        Reasoning = message.Reasoning ?? string.Empty,
        TimeText = message.Time.ToString("HH:mm"),
    };

    private static string Shorten(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty
            : value.Length <= max ? value : value[..max] + "…";
}
