namespace ClassManager.App.Services;

/// <summary>
/// 把「工具/请求」返回的原始错误翻成老师看得懂的话。
/// <para>
/// 为什么要翻译：以前出错时对话框里直接甩 <c>ModuleNotFoundError: No module named 'docx'</c>
/// 或一整段 Python traceback——用户是老师，不是程序员，看到这些只会以为程序坏了，
/// 而这类页面又经常被截图发群、投屏到教室。
/// </para>
/// <para>
/// 原则：<b>保留原文的关键信息</b>（哪一步失败了、可不可补救），不整段吞掉、也不整段照搬。
/// 命中了已知模式给一句能行动的话；没命中就截前 200 字原文（不丢信息，也别刷屏）。
/// </para>
/// <para>
/// 注意：<b>只用于显示给用户的文本</b>。回传给模型的那份工具结果必须保持原文，
/// 模型要靠原始错误才能自己纠错（改参数、换工具、重试）。
/// </para>
/// </summary>
public static class AiErrorPhrases
{
    /// <summary>没命中规则时保留的原文长度上限。</summary>
    private const int FallbackMaxChars = 200;

    /// <summary>
    /// 原文特征 → 人话。按顺序匹配，靠前的优先（ModuleNotFound 这类最具体）。
    /// </summary>
    private static readonly (string[] Patterns, string Phrase)[] Rules =
    {
        (new[] { "ModuleNotFoundError", "No module named", "ImportError" },
            "转换组件没装好，原文件已保留。要不要换一种格式，或让我再试一次装组件？"),

        (new[] { "PermissionError", "Permission denied", "Access is denied", "拒绝访问", "无权限" },
            "没有权限写入这个位置。换个目录（比如桌面或文档）试试？"),

        (new[] { "FileNotFoundError", "No such file", "cannot find the file", "找不到文件", "系统找不到指定的" },
            "找不到这个文件，可能被移动或删除了。"),

        (new[] { "TimeoutError", "timeout", "timed out", "超时" },
            "操作超时了。文件可能较大，要不要重试？"),

        (new[] { "MemoryError", "out of memory", "内存不足" },
            "文件太大，内存不够。可以试试拆分后再处理。"),

        (new[] { "ConnectionError", "Max retries exceeded", "Connection refused", "Name or service not known",
                 "SSLError", "网络连接" },
            "网络连不上。检查下网络，或让我改用本地方式。"),

        (new[] { "UnicodeDecodeError", "codec can't decode", "编码不正确" },
            "文件编码不是 UTF-8，读不出内容。可能是旧版 Office 存的，另存为 .docx 再试？"),
    };

    /// <summary>
    /// 把原始错误翻成人话。
    /// </summary>
    /// <param name="raw">原始错误文本（工具返回、异常 Message 等）。</param>
    /// <param name="toolName">触发错误的工具名，用来补「是哪一步没成」。</param>
    /// <param name="brief">只取第一句（给状态栏这种一行位置用）。</param>
    public static string Humanize(string? raw, string? toolName = null, bool brief = false)
    {
        var text = (raw ?? string.Empty).Trim();
        var prefix = ToolPrefix(toolName);

        if (text.Length == 0)
        {
            return prefix.Length == 0
                ? "这一步没成功，也没拿到具体原因。要不要再试一次？"
                : prefix + "没拿到具体原因。要不要再试一次？";
        }

        var phrase = Match(text);

        if (phrase is null)
        {
            phrase = Shorten(text, FallbackMaxChars);
        }

        var message = prefix.Length == 0 ? phrase : prefix + phrase;

        return brief ? FirstSentence(message) : message;
    }

    /// <summary>判断一段文本是否「像错误」（用于决定要不要走翻译）。</summary>
    public static bool LooksLikeError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return Match(raw) is not null;
    }

    private static string? Match(string text)
    {
        foreach (var (patterns, phrase) in Rules)
        {
            foreach (var pattern in patterns)
            {
                if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return phrase;
                }
            }
        }

        return null;
    }

    /// <summary>工具名 → 中文口语名（工具活动条里中英并列用：`生成 Word（write_docx）`）。</summary>
    public static string Label(string? toolName) => toolName switch
    {
        "inspect_environment" => "检查环境",
        "prepare_python" => "准备 Python",
        "search_files" => "查找文件",
        "inspect_file" => "核实文件",
        "read_text" => "分段读文本",
        "edit_text" => "精确修改",
        "write_file" => "写文件",
        "write_docx" => "生成 Word",
        "write_xlsx" => "生成 Excel",
        "write_pptx" => "生成 PPT",
        "read_file" => "读文件",
        "list_files" => "列目录",
        "create_directory" => "建目录",
        "pdf_to_word" => "PDF 转 Word",
        "run_python" => "执行 Python",
        "run_node" => "执行 Node",
        "install_tool" => "安装组件",
        "search_tool" => "检索组件",
        "web_search" => "联网搜索",
        "web_fetch" => "抓取网页",
        _ => toolName ?? string.Empty,
    };

    /// <summary>工具名 → 「哪一步」的口语说法。</summary>
    private static string ToolPrefix(string? toolName)
    {
        var label = Label(toolName);

        if (label.Length == 0)
        {
            return string.Empty;
        }

        // 中文后面不加空格（「读文件没成功」），以英文/数字结尾的加一个（「生成 Word 没成功」）
        return char.IsAsciiLetterOrDigit(label[^1]) ? label + " 没成功：" : label + "没成功：";
    }

    private static string Shorten(string text, int max)
    {
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();

        while (flat.Contains("  "))
        {
            flat = flat.Replace("  ", " ");
        }

        return flat.Length <= max ? flat : flat[..max] + "…（后面省略）";
    }

    private static string FirstSentence(string text)
    {
        var cut = text.IndexOfAny(new[] { '。', '？', '！' });

        if (cut < 0 || cut >= text.Length - 1)
        {
            return text.Length <= 40 ? text : text[..40] + "…";
        }

        return text[..(cut + 1)];
    }
}
