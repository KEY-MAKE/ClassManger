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

    [ObservableProperty]
    private bool _isLatestReply;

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

    public bool HasContent => !IsArtifact && !string.IsNullOrWhiteSpace(Content);
    public bool ShowAssistantLabel => IsAssistant && (HasContent || IsStreaming);
    public bool ShowThinkingIndicator => IsStreaming && !HasContent;
    public bool CanCopy => (IsAssistant || IsError) && HasContent && !IsStreaming;
    public string ArtifactTypeText => Path.GetExtension(ArtifactPath ?? string.Empty).ToLowerInvariant() switch
    {
        ".docx" => "Word 文档", ".xlsx" or ".xlsm" => "Excel 表格", ".pptx" => "PowerPoint 课件",
        ".pdf" => "PDF 文档", _ => "生成文件",
    };

    partial void OnContentChanged(string value) => RefreshPresentation();
    partial void OnIsStreamingChanged(bool value) => RefreshPresentation();
    private void RefreshPresentation()
    {
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(ShowAssistantLabel));
        OnPropertyChanged(nameof(ShowThinkingIndicator));
        OnPropertyChanged(nameof(CanCopy));
    }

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
    public static IReadOnlyList<ChatItem> CreateArtifactsFromToolResult(string toolName, string? output, string? workspaceRoot)
    {
        var items = new List<ChatItem>();
        if (toolName is "run_python" or "pdf_to_word" or "edit_text")
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(output ?? "{}");
                if (!json.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) return items;
                if (!json.RootElement.TryGetProperty("artifacts", out var files)) return items;
                foreach (var file in files.EnumerateArray().Take(30))
                {
                    var path = file.GetString();
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) continue;
                    var info = new FileInfo(path);
                    items.Add(new ChatItem { Role = "artifact", ArtifactPath = path, ArtifactName = info.Name,
                        ArtifactSize = info.Length, ArtifactVerified = VerifyArtifact(path, info.Length), _artifactBasePath = workspaceRoot ?? "" });
                }
            }
            catch (System.Text.Json.JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return items;
        }
        var legacy = CreateArtifactFromToolResult(toolName, output, workspaceRoot);
        if (legacy is not null) items.Add(legacy);
        return items;
    }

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
        RefreshPresentation();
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
        RefreshPresentation();
        OnPropertyChanged(nameof(ArtifactTypeText));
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

