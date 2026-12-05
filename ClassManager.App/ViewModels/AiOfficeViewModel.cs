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

/// <summary>聊天气泡（UI 专用，支持流式增量刷新）。</summary>
public sealed partial class ChatItem : ObservableObject
{
    [ObservableProperty]
    private string _role = "assistant";

    [ObservableProperty]
    private string _content = string.Empty;

    [ObservableProperty]
    private string _reasoning = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    // ===== 产物卡（AI 用 write_docx / write_xlsx / write_pptx / write_file 生成的文件）=====
    // 以前 AI 只回一句「已生成 第三单元.docx」，用户得自己去翻目录，找不到就以为没生成。

    [ObservableProperty]
    private string? _artifactPath;

    [ObservableProperty]
    private string? _artifactName;

    [ObservableProperty]
    private long _artifactSize;

    [ObservableProperty]
    private bool _artifactVerified;

    /// <summary>产物所属的工作区根（只用于把路径说成「工作区 / xxx」这种相对说法）。</summary>
    private string _artifactBasePath = string.Empty;

    public bool IsUser => Role == "user";

    public bool IsAssistant => Role == "assistant";

    public bool IsTool => Role == "tool";

    public bool IsError => Role == "error";

    /// <summary>这条消息是不是「产物卡」（点开就能打开生成的文件）。</summary>
    public bool IsArtifact => !string.IsNullOrEmpty(ArtifactPath);

    /// <summary>文件还在不在（被用户移动/删除后按钮要置灰）。</summary>
    public bool ArtifactExists
    {
        get
        {
            try
            {
                return !string.IsNullOrEmpty(ArtifactPath) && File.Exists(ArtifactPath);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>文件大小：1.2 MB / 28 KB / 512 B。</summary>
    public string ArtifactSizeText
    {
        get
        {
            var size = ArtifactSize;

            if (size >= 1024L * 1024)
            {
                return $"{size / 1024d / 1024d:0.#} MB";
            }

            if (size >= 1024)
            {
                return $"{Math.Round(size / 1024d):N0} KB";
            }

            return $"{size:N0} B";
        }
    }

    /// <summary>文件名下面的位置说明：工作区 / _conversations / xxx 这种相对说法。</summary>
    public string ArtifactLocationText
    {
        get
        {
            if (string.IsNullOrEmpty(ArtifactPath))
            {
                return string.Empty;
            }

            try
            {
                var folder = Path.GetDirectoryName(ArtifactPath) ?? string.Empty;

                if (string.IsNullOrEmpty(_artifactBasePath) || string.IsNullOrEmpty(folder))
                {
                    return folder;
                }

                var relative = Path.GetRelativePath(_artifactBasePath, folder);

                return relative is "." or ""
                    ? "工作区根目录"
                    : "工作区 / " + relative.Replace('\\', '/');
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>卡片底部那一行：校验通过 / 未通过。</summary>
    public string ArtifactVerifyText => ArtifactVerified ? "✓ 已校验（能读到内容）" : "⚠ 未校验（文件为空或读不出来）";

    /// <summary>文件已被移动/删除时顶掉按钮的提示。</summary>
    public string ArtifactMissingText => ArtifactExists ? string.Empty : "文件已不存在";

    /// <summary>文件被外部动过之后刷新可用状态（重新落盘/切换会话时调用）。</summary>
    public void RefreshArtifactState()
    {
        OnPropertyChanged(nameof(ArtifactExists));
        OnPropertyChanged(nameof(ArtifactMissingText));
    }

    /// <summary>
    /// 从写入类工具的返回值里解析出产物卡。
    /// <para>
    /// 只认 <c>write_file / write_docx / write_xlsx / write_pptx</c> 的成功文案（都以「已」开头、
    /// 后面跟着绝对路径），失败文案（「生成 docx 失败：…」「用户拒绝了这次写入」）一律返回 null，
    /// 免得把失败当成产物。
    /// </para>
    /// <para>
    /// 大小以磁盘上的真实文件为准；文件已不在（用户中途删了）就退回工具报的大小。
    /// 「已校验」= 文件存在 + 大小 &gt; 0 + 文本类文件能读出非空内容。
    /// </para>
    /// </summary>
    /// <param name="toolName">工具名。</param>
    /// <param name="output">工具返回给模型的文本。</param>
    /// <param name="workspaceRoot">工作区根目录（用于把路径说成相对位置，可空）。</param>
    public static ChatItem? CreateArtifactFromToolResult(string toolName, string? output, string? workspaceRoot)
    {
        if (toolName is not ("write_file" or "write_docx" or "write_xlsx" or "write_pptx"))
        {
            return null;
        }

        var text = (output ?? string.Empty).Trim();

        // 成功文案：已创建文件：/ 已覆盖文件：/ 已生成 Excel：/ 已生成Word 文档：/ 已生成PPT：
        if (!text.StartsWith("已", StringComparison.Ordinal) || text.Contains("失败", StringComparison.Ordinal))
        {
            return null;
        }

        var colon = text.IndexOf('：');

        if (colon < 0)
        {
            return null;
        }

        var tail = text[(colon + 1)..];
        var open = tail.IndexOf('（');

        if (open <= 0)
        {
            return null;
        }

        var path = tail[..open].Trim();

        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        long size = 0;
        var verified = false;

        try
        {
            var info = new FileInfo(path);

            if (info.Exists)
            {
                size = info.Length;
                verified = VerifyArtifact(path, size);
            }
        }
        catch
        {
            // 读不到就当未校验
        }

        if (size == 0)
        {
            size = ParseSizeFromText(tail);
        }

        return new ChatItem
        {
            Role = "artifact",
            ArtifactPath = path,
            ArtifactName = Path.GetFileName(path),
            ArtifactSize = size,
            ArtifactVerified = verified,
            _artifactBasePath = workspaceRoot ?? string.Empty,
        };
    }

    /// <summary>把产物卡写成一条可落盘的 artifact 消息（只进会话文件，不进模型上下文）。</summary>
    public AiMessage ToArtifactMessage() => new()
    {
        Role = "artifact",
        Content = ArtifactName ?? string.Empty,
        ArtifactPath = ArtifactPath,
        ArtifactName = ArtifactName,
        ArtifactSize = ArtifactSize,
        ArtifactVerified = ArtifactVerified,
        Time = DateTime.Now,
    };

    /// <summary>从会话文件里的 artifact 消息还原出产物卡。文件被删也照常还原，卡片自己显示「文件已不存在」。</summary>
    public static ChatItem FromArtifactMessage(AiMessage message, string? workspaceRoot) => new()
    {
        Role = "artifact",
        ArtifactPath = message.ArtifactPath,
        ArtifactName = string.IsNullOrEmpty(message.ArtifactName)
            ? Path.GetFileName(message.ArtifactPath ?? string.Empty)
            : message.ArtifactName,
        ArtifactSize = message.ArtifactSize ?? 0,
        ArtifactVerified = message.ArtifactVerified ?? false,
        TimeText = message.Time.ToString("HH:mm"),
        _artifactBasePath = workspaceRoot ?? string.Empty,
    };

    /// <summary>回读校验：存在 + 非空 +（文本类）能读到非空白内容。</summary>
    private static bool VerifyArtifact(string path, long size)
    {
        if (size <= 0)
        {
            return false;
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();

        var textLike = extension is ".txt" or ".md" or ".markdown" or ".csv" or ".json" or ".xml"
            or ".yaml" or ".yml" or ".log" or ".ini";

        if (!textLike)
        {
            return true;
        }

        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[2048];
            var read = reader.Read(buffer, 0, buffer.Length);

            return read > 0 && new string(buffer, 0, read).Trim().Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从「（12 个工作表，248,832 字节）」里抠出字节数（文件已被删时的兜底）。</summary>
    private static long ParseSizeFromText(string tail)
    {
        var match = Regex.Match(tail, @"([\d,]+)\s*字节");

        if (!match.Success)
        {
            return 0;
        }

        return long.TryParse(match.Groups[1].Value.Replace(",", string.Empty), out var value) ? value : 0;
    }

    /// <summary>消息前方的角色标签（取代气泡）。</summary>
    public string RoleLabel => Role switch
    {
        "user" => "你",
        "tool" => "工具",
        "error" => "错误",
        "artifact" => "产物",
        _ => "AI",
    };

    public bool HasReasoning => !string.IsNullOrWhiteSpace(Reasoning);

    /// <summary>思考过程、工具调用等"过程"步骤（默认折叠，只留一个三角标）。</summary>
    public ObservableCollection<string> Steps { get; } = new();

    /// <summary>是否有可展开的过程内容。</summary>
    public bool HasProcess => HasReasoning || Steps.Count > 0;

    /// <summary>
    /// 「过程」是否展开。放在数据里而不是只写在 XAML 模板上：
    /// 容器复用会把上一次的展开状态带回来，导致重新进入页面时过程被摊开。
    /// </summary>
    [ObservableProperty]
    private bool _isProcessExpanded;

    /// <summary>折叠时的摘要文字。</summary>
    public string ProcessSummary
    {
        get
        {
            var parts = new List<string>();
            if (HasReasoning)
            {
                parts.Add($"思考 {Reasoning.Length} 字");
            }

            if (Steps.Count > 0)
            {
                parts.Add($"过程 {Steps.Count} 步");
            }

            return parts.Count == 0 ? "过程" : string.Join(" · ", parts);
        }
    }

    public string TimeText { get; init; } = DateTime.Now.ToString("HH:mm");

    public ChatItem()
    {
        Steps.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasProcess));
            OnPropertyChanged(nameof(ProcessSummary));
        };
    }

    partial void OnRoleChanged(string value)
    {
        OnPropertyChanged(nameof(IsUser));
        OnPropertyChanged(nameof(IsAssistant));
        OnPropertyChanged(nameof(IsTool));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(RoleLabel));
    }

    partial void OnReasoningChanged(string value)
    {
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(HasProcess));
        OnPropertyChanged(nameof(ProcessSummary));
    }

    partial void OnArtifactPathChanged(string? value)
    {
        OnPropertyChanged(nameof(IsArtifact));
        OnPropertyChanged(nameof(ArtifactLocationText));
        OnPropertyChanged(nameof(ArtifactExists));
        OnPropertyChanged(nameof(ArtifactMissingText));
    }

    partial void OnArtifactSizeChanged(long value) => OnPropertyChanged(nameof(ArtifactSizeText));

    partial void OnArtifactVerifiedChanged(bool value) => OnPropertyChanged(nameof(ArtifactVerifyText));

    // ===== 工具活动条（一次任务里的连续工具调用收成一个分组）=====

    private ObservableCollection<ToolCallEntry>? _toolCalls;

    /// <summary>这一组里记的工具调用。为空表示这条消息不是工具活动组。</summary>
    public ObservableCollection<ToolCallEntry>? ToolCalls
    {
        get => _toolCalls;
        set
        {
            _toolCalls = value;
            OnPropertyChanged(nameof(ToolCalls));
            RefreshToolGroup();
        }
    }

    public bool IsToolGroup => ToolCalls is { Count: > 0 };

    /// <summary>折叠状态下那一行：✓ 已完成 3 步 / ⋯ 正在执行 2/3 步 / ⚠ 已完成 2 步，1 步失败。</summary>
    public string ToolGroupSummary
    {
        get
        {
            if (ToolCalls is not { Count: > 0 } calls)
            {
                return string.Empty;
            }

            var total = calls.Count;
            var running = calls.Count(c => c.Status == ToolCallEntry.StatusRunning);
            var failed = calls.Count(c => c.Status == ToolCallEntry.StatusFailed);
            var skipped = calls.Count(c => c.Status == ToolCallEntry.StatusSkipped);
            var finished = total - running;

            if (running > 0)
            {
                return $"⋯ 正在执行 {finished}/{total} 步";
            }

            if (failed > 0)
            {
                return $"⚠ 已完成 {total - failed - skipped} 步，{failed} 步失败";
            }

            return skipped > 0
                ? $"✓ 已完成 {total - skipped} 步（{skipped} 步已跳过）"
                : $"✓ 已完成 {total} 步";
        }
    }

    /// <summary>状态变化后刷新摘要（集合内部增删不会自动通知）。</summary>
    public void RefreshToolGroup()
    {
        OnPropertyChanged(nameof(IsToolGroup));
        OnPropertyChanged(nameof(ToolGroupSummary));
    }
}

/// <summary>
/// 工具活动条里的一行：哪个工具、对谁、成没成、花了多久。
/// <para>
/// 工具名中英并列（<c>生成 Word（write_docx）</c>）：老师截图反馈时，
/// 客服/开发一眼就能对上日志里的原名。
/// </para>
/// </summary>
public sealed partial class ToolCallEntry : ObservableObject
{
    public const string StatusRunning = "running";
    public const string StatusSuccess = "success";
    public const string StatusFailed = "failed";
    public const string StatusSkipped = "skipped";

    /// <summary>工具原名，如 write_docx。</summary>
    [ObservableProperty]
    private string _tool = string.Empty;

    /// <summary>工具中文名，如 生成 Word。</summary>
    [ObservableProperty]
    private string _toolLabel = string.Empty;

    /// <summary>操作对象：文件名 / 查询词 / 包名 / 网址。</summary>
    [ObservableProperty]
    private string _target = string.Empty;

    /// <summary>running / success / failed / skipped。</summary>
    [ObservableProperty]
    private string _status = StatusRunning;

    /// <summary>耗时（毫秒）。</summary>
    [ObservableProperty]
    private long _durationMs;

    /// <summary>失败/跳过的一句话原因。</summary>
    [ObservableProperty]
    private string? _errorOrDigest;

    /// <summary>状态符号（不用动画，WPF-UI 里做转圈容易卡）。</summary>
    public string Glyph => Status switch
    {
        StatusSuccess => "✓",
        StatusFailed => "✗",
        StatusSkipped => "–",
        _ => "⋯",
    };

    public bool IsFailed => Status == StatusFailed;

    public string DurationText => DurationMs <= 0
        ? string.Empty
        : DurationMs < 1000
            ? $"{DurationMs}ms"
            : $"{DurationMs / 1000d:0.0}s";

    /// <summary>整行文字：`✓ 生成 Word（write_docx）  第三单元_整理版.docx  1.1s`。</summary>
    public string DisplayText
    {
        get
        {
            var name = string.IsNullOrEmpty(ToolLabel) ? Tool : $"{ToolLabel}（{Tool}）";

            var detail = Status is StatusFailed or StatusSkipped
                ? ErrorOrDigest ?? (Status == StatusFailed ? "失败" : "已跳过")
                : Target;

            var line = $"{Glyph} {name}";

            if (!string.IsNullOrEmpty(detail))
            {
                line += "  " + detail;
            }

            if (DurationText.Length > 0)
            {
                line += "  " + DurationText;
            }

            return line;
        }
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(DisplayText));
    }

    partial void OnDurationMsChanged(long value) => OnPropertyChanged(nameof(DurationText));

    partial void OnErrorOrDigestChanged(string? value) => OnPropertyChanged(nameof(DisplayText));

    partial void OnTargetChanged(string value) => OnPropertyChanged(nameof(DisplayText));

    partial void OnToolChanged(string value) => OnPropertyChanged(nameof(DisplayText));

    partial void OnToolLabelChanged(string value) => OnPropertyChanged(nameof(DisplayText));
}

/// <summary>计划里的一步（状态：pending / running / done / failed）。</summary>
public sealed partial class PlanStep : ObservableObject
{
    public const string StatePending = "pending";
    public const string StateRunning = "running";
    public const string StateDone = "done";
    public const string StateFailed = "failed";

    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _state = StatePending;

    /// <summary>状态图标：○ ⋯ ✓ ✗（静态字符，不用动画）。</summary>
    public string Glyph => State switch
    {
        StateDone => "✓",
        StateRunning => "⋯",
        StateFailed => "✗",
        _ => "○",
    };

    public bool IsDone => State == StateDone;

    public bool IsRunning => State == StateRunning;

    public bool IsFailed => State == StateFailed;

    /// <summary>一行文字：`✓ 2. 提取试卷结构`。</summary>
    public string DisplayText => $"{Glyph} {Index}. {Title}";

    partial void OnStateChanged(string value)
    {
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsFailed));
    }

    partial void OnIndexChanged(int value) => OnPropertyChanged(nameof(DisplayText));

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(DisplayText));
}

/// <summary>AI 办公页 ViewModel：多会话、流式对话、本地文件工具（工作区沙箱 + 写前确认）。</summary>
public sealed partial class AiOfficeViewModel : ObservableObject
{
    /// <summary>
    /// 单次任务最多几轮工具调用。
    /// <para>
    /// 原来是 12，配上 2 次自动续跑 = 一次任务最多 36 轮模型调用；
    /// 每轮还带完整历史，token 消耗非常可观（用户反馈「不用的时候 key 也在掉」）。
    /// 收到 6 轮已经够绝大多数任务用，超了就提示用户说「继续」。
    /// </para>
    /// </summary>
    private const int MaxToolRounds = 6;

    /// <summary>
    /// 轮次用尽时允许自动续跑的次数。上一轮还在调工具说明任务没干完，
    /// 不该在这里硬生生截断——这正是「莫名其妙报任务完成」的另一个来源。
    /// </summary>
    /// <summary>自动续跑次数（原来 2，太容易把 token 烧掉，收成 1）。</summary>
    private const int MaxAutoContinuations = 1;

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

    /// <summary>
    /// 一次任务的硬预算：不管模型怎么绕，最多调这么多次。
    /// 没有这层兜底时，工具反复失败会一直续跑，用户以为"没在用"其实在后台烧 token。
    /// 只按**次数**兜底，不按时长 —— 长任务（大表格、逐页 OCR、批量转换）本来就慢，
    /// 不该被时间掐断；用户随时可以自己点「停止」。
    /// </summary>
    private const int MaxApiCallsPerTask = 20;

    /// <summary>本次任务已经发了几次模型请求（状态条上的 3/20）。</summary>
    private int _taskApiCalls;

    /// <summary>本次任务是否调用过联网工具（状态条上的「本地 / 联网」）。</summary>
    private bool _taskNetworked;

    /// <summary>计划进度（吸顶常驻，不随消息滚动）。</summary>
    public ObservableCollection<PlanStep> PlanSteps { get; } = new();

    public bool HasPlan => PlanSteps.Count > 0;

    /// <summary>计划完成度：2/4。</summary>
    public string PlanProgressText =>
        $"{PlanSteps.Count(s => s.State == PlanStep.StateDone)}/{PlanSteps.Count}";

    /// <summary>状态条文字：本地 · 高三(2)班 · 本轮 3/20 次调用 · 未联网。</summary>
    public string StatusBarText =>
        ComposeStatusBarText(_taskNetworked, WorkspaceName, _taskApiCalls, MaxApiCallsPerTask);

    /// <summary>状态条文案（纯函数，便于单测）。</summary>
    public static string ComposeStatusBarText(bool networked, string workspaceName, int calls, int maxCalls) =>
        $"{LocalOrNetworked(networked)} · {workspaceName} · 本轮 {calls}/{maxCalls} 次调用 · {(networked ? "已联网" : "未联网")}";

    private static string LocalOrNetworked(bool networked) => networked ? "联网" : "本地";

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
    public string StatusBarGlyph => _taskNetworked ? "🔵" : "🟢";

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

    public AiOfficeViewModel(IShell shell)
    {
        _shell = shell;
        _chat = AppServices.Ai;
        _store = AppServices.AiStore;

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
    /// 这样在 A 对话里生成的文件不会出现在 B 对话里，删会话时整个目录一起删。
    /// </para>
    /// <para>「完全访问」模式是用户明确授权的，不隔离 —— 沿用他选的那个根目录。</para>
    /// </summary>
    private AiFileTools CreateTools()
    {
        if (_settings.PermissionMode == AiPermissionMode.FullDisk)
        {
            return new AiFileTools(_settings, ConfirmWriteAsync);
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
            return new AiFileTools(_settings, ConfirmWriteAsync);
        }

        var scoped = new AiSettings
        {
            WorkspaceDirectory = folder,
            PermissionMode = _settings.PermissionMode,
            LastConversationId = _settings.LastConversationId,
        };

        return new AiFileTools(scoped, ConfirmWriteAsync);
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

    /// <summary>刷新右下角的模型徽标。</summary>
    private void RefreshModelBadge()
    {
        try
        {
            var chat = AppServices.Ai;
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

            InputText = cleaned;
            StatusText = "提示词已优化";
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
    public bool CanSend => !IsBusy && (!string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0);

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
    public bool CanOptimize => !IsBusy && !IsOptimizing && InputText.Trim().Length > 0;

    /// <summary>
    /// 是否允许切换会话。
    /// 流式回复期间必须锁住：回复是往「当前会话」的消息集合里追加的，
    /// 中途切走会把内容写进别的会话（用户反馈的「对话串了」）。
    /// </summary>
    public bool CanSwitchConversation => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanSwitchConversation));
        OnPropertyChanged(nameof(CanOptimize));
    }

    partial void OnIsOptimizingChanged(bool value) => OnPropertyChanged(nameof(CanOptimize));

    partial void OnInputTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanOptimize));
    }

    partial void OnSelectedConversationChanged(AiConversation? value)
    {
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
        if (IsBusy)
        {
            return;
        }

        var now = DateTime.Now;
        var conversation = new AiConversation { Title = "新对话", UpdatedAt = now };

        // 每个会话一个独立目录（时间命名），附件与产出都放这里，删除会话时整目录删除
        conversation.StorageKey = $"{now:yyyyMMdd-HHmmss}_{conversation.Id[..4]}";
        Conversations.Insert(0, conversation);
        SelectedConversation = conversation;
        InputText = string.Empty;
        Persist();
    }

    [RelayCommand]
    private void DeleteConversation(AiConversation? conversation)
    {
        if (IsBusy || conversation is null)
        {
            return;
        }

        var folder = ConversationFolder(conversation);
        Conversations.Remove(conversation);
        TryDeleteDirectory(folder);

        if (ReferenceEquals(SelectedConversation, conversation))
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

        var userMessage = new AiMessage
        {
            Role = "user",
            Content = modelContent,
            DisplayContent = displayText,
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
            var finishedNormally = false;
            var continuations = 0;
            var round = 0;

            // 一次任务的硬预算：不管模型怎么绕，最多调这么多次。
            // 没有这层兜底时，工具反复失败会一直续跑，用户以为"没在用"其实在后台烧 token。
            // 只按**次数**兜底，不按时长 —— 长任务（大表格、逐页 OCR、批量转换）本来就慢，
            // 不该被时间掐断；用户随时可以自己点「停止」。
            _taskApiCalls = 0;
            _taskNetworked = false;
            ResetPlan();
            RefreshStatusBar();

            while (round < MaxToolRounds)
            {
                // 请求次数上限
                if (_taskApiCalls >= MaxApiCallsPerTask)
                {
                    StatusText = "本次任务请求次数已达上限";
                    Messages.Add(new ChatItem
                    {
                        Role = "tool",
                        Content = "（本次任务已发满 20 次模型请求，自动停止。需要的话说「继续」。）",
                    });

                    finishedNormally = true;
                    break;
                }

                _taskApiCalls++;
                round++;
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

                        finishedNormally = true;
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
                    finishedNormally = true;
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
                        finishedNormally = true;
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
                        finishedNormally = true;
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

                    StatusText = $"正在执行 {call.Name}…";

                    var clock = Stopwatch.StartNew();
                    var output = await _tools.ExecuteAsync(call.Name, call.Arguments, token).ConfigureAwait(true);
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
                    var artifact = ChatItem.CreateArtifactFromToolResult(call.Name, output, WorkspacePath);

                    if (artifact is not null)
                    {
                        Messages.Add(artifact);

                        // 卡片同时记一条 artifact 消息：它只进会话文件、不进 _history，
                        // 模型上下文里不会多出一条不认识的角色。
                        _artifacts.Add(artifact.ToArtifactMessage());

                        StatusText = $"已生成 {artifact.ArtifactName}（{artifact.ArtifactSizeText}）";
                    }

                    Persist();
                }

                // 轮次用尽，但上一轮还在调工具 → 说明任务没干完，自动续跑，
                // 而不是硬生生结束让用户以为「任务完成」。
                if (round >= MaxToolRounds && continuations < MaxAutoContinuations)
                {
                    continuations++;
                    round = 0;

                    _history.Add(new AiMessage
                    {
                        Role = "user",
                        Content = "请继续完成剩下的工作，直到全部做完再汇报。",
                    });

                    Messages.Add(new ChatItem { Role = "tool", Content = "（工具轮次用尽，正在自动续跑…）" });
                    StatusText = "正在自动续跑…";
                    Persist();

                    await Task.Delay(600, token).ConfigureAwait(true);
                    continue;
                }

                StatusText = "模型正在继续…";

                // 轮次之间稍作停顿，避免连续请求把通道打到限流
                await Task.Delay(1200, token).ConfigureAwait(true);
            }

            if (!finishedNormally)
            {
                StatusText = "达到工具轮次上限";
                Messages.Add(new ChatItem
                {
                    Role = "tool",
                    Content = "（已达到本轮工具调用次数上限，任务可能还没做完。你可以说「继续」让我接着做。）",
                });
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

    /// <summary>接收拖入的文件：复制进工作区 <c>_attachments/</c>，文本类顺带内联内容。</summary>
    public void AddAttachments(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        string root;
        try
        {
            root = EnsureWorkspace();
        }
        catch (Exception ex)
        {
            _shell.ShowToast("附件添加失败", $"无法创建工作区：{ex.Message}", ControlAppearance.Danger);
            return;
        }

        // 附件放进「当前会话」自己的目录，删会话时一并清掉
        var attachDir = ConversationFolder();
        var added = 0;

        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    continue;
                }

                var info = new FileInfo(path);
                if (!info.Exists
                    || Attachments.Any(a => string.Equals(a.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                Directory.CreateDirectory(attachDir);

                var target = Path.Combine(attachDir, info.Name);
                var index = 1;
                while (File.Exists(target)
                       && !string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    target = Path.Combine(
                        attachDir,
                        $"{Path.GetFileNameWithoutExtension(info.Name)} ({index++}){info.Extension}");
                }

                if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(path, target, overwrite: true);
                }

                // 统一走 AiDocumentReader：文本/表格/文档都能取到干净文本，
                // 图片与二进制明确告知，绝不把字节流塞给模型
                var outcome = AiDocumentReader.Read(target);
                var isText = outcome.Ok;
                var preview = outcome.Ok ? outcome.Text : null;

                var kindText = outcome.Kind switch
                {
                    AiDocumentReader.Kind.Spreadsheet => "表格",
                    AiDocumentReader.Kind.Document => "文档",
                    AiDocumentReader.Kind.Text => "文本",
                    AiDocumentReader.Kind.Image => "图片（不可读）",
                    AiDocumentReader.Kind.Missing => "丢失",
                    _ => "二进制（不可读）",
                };

                Attachments.Add(new AiAttachment
                {
                    SourcePath = path,
                    WorkspaceFullPath = target,
                    WorkspaceRelativePath = Path.GetRelativePath(root, target).Replace('\\', '/'),
                    Name = info.Name,
                    Size = new FileInfo(target).Length,
                    TextPreview = preview,
                    IsText = isText,
                    KindText = kindText,
                });

                added++;
            }
            catch (Exception ex)
            {
                _shell.ShowToast("附件添加失败", $"{Path.GetFileName(path)}：{ex.Message}", ControlAppearance.Caution);
            }
        }

        if (added > 0)
        {
            OnPropertyChanged(nameof(CanSend));
            StatusText = $"已附加 {Attachments.Count} 个文件（已复制到工作区 _attachments/）";
        }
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

    /// <summary>删除目录（尽力而为）。</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // 目录被占用时忽略，不影响会话删除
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
        builder.AppendLine("【附件】用户拖入的文件已复制到工作区，可用 read_file 读取（下面是工作区相对路径）：");

        foreach (var item in items)
        {
            builder.AppendLine($"- {item.Name}（{item.SizeText}）：{item.WorkspaceRelativePath}");

            if (item.TextPreview is not null)
            {
                builder.AppendLine("  内容：");
                builder.AppendLine("  ```");
                builder.AppendLine(item.TextPreview);
                builder.AppendLine("  ```");
            }
            else
            {
                builder.AppendLine("  （二进制或非文本文件，只能看到文件名与大小；如需内容请提供文本版本）");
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

        // 文件 IO 放到后台，别拖慢流式输出
        _ = Task.Run(() =>
        {
            try
            {
                _store.SaveConversations(snapshot);
            }
            catch
            {
                // 保存失败不打断对话
            }
        });
    }

    private static AiConversation CloneForSave(AiConversation source) => new()
    {
        Id = source.Id,
        Title = source.Title,
        UpdatedAt = source.UpdatedAt,
        StorageKey = source.StorageKey,
        Messages = source.Messages.Select(m => new AiMessage
        {
            Role = m.Role,
            Content = m.Content,
            DisplayContent = m.DisplayContent,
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
