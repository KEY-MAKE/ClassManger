using System.Text;
using System.Text.RegularExpressions;

namespace ClassManager.App.Services;

/// <summary>
/// 文本消毒：清理流式响应里可能出现的孤立代理项（半个 surrogate pair）、
/// U+FFFD 替换符与除 \n\r\t 之外的控制字符。
/// <para>
/// 为什么需要：流式分片有可能把 4 字节字符（emoji / 扩展区汉字）拆成两个 delta，
/// 拼接后留下孤立代理项——界面显示为乱码，而且 <c>System.Text.Json</c> 序列化时会直接抛异常，
/// 导致整次会话保存失败（表现为「用户消息还在、AI 回复丢了」）。
/// </para>
/// <para>
/// 注意：**只能对最终完整文本调用**，不要对每个 delta 单独调用，否则会把正常的代理对拆断。
/// </para>
/// </summary>
public static class AiTextSanitizer
{
    /// <summary>清理文本。</summary>
    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var changed = false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder.Append(c).Append(value[++i]);
                }
                else
                {
                    changed = true; // 孤立的高代理项：丢弃
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                changed = true; // 孤立的低代理项：丢弃
                continue;
            }

            if (c == '\uFFFD')
            {
                changed = true;
                continue;
            }

            if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
            {
                changed = true;
                continue;
            }

            builder.Append(c);
        }

        return changed ? builder.ToString() : value;
    }

    /// <summary>traceback 被替换后的占位文案。</summary>
    public const string TracebackPlaceholder = "（内部错误详情已省略）";

    /// <summary>单行超过这么多字符就要截断（除非是代码块/表格）。</summary>
    private const int MaxLineChars = 500;

    /// <summary>连续这么长的 base64 字符就判定为「数据块」。</summary>
    private const int MinBase64Run = 200;

    private static readonly Regex Base64Run = new($"[A-Za-z0-9+/=]{{{MinBase64Run},}}", RegexOptions.Compiled);

    private static readonly Regex TracebackHeader = new(
        @"^Traceback \(most recent call last\):\s*$",
        RegexOptions.Compiled);

    private static readonly Regex ExceptionLine = new(
        @"^[A-Za-z_][A-Za-z0-9_.]*(Error|Exception|Warning)\b",
        RegexOptions.Compiled);

    /// <summary>
    /// 面向「显示/落盘给用户看」的消毒：先做 <see cref="Clean"/>，再脱敏三类长内容。
    /// <para>
    /// ① Python traceback → 「（内部错误详情已省略）」
    /// ② 连续 200 字符以上的疑似 base64 → 「[已省略 N 字符的数据]」
    /// ③ 单行超过 500 字符（非代码块、非表格）→ 截断并标注
    /// </para>
    /// <para>
    /// <b>对话框会被截图发群、投屏到教室</b>，所以这些内容不该原样出现。
    /// 但模型自己纠错需要原始错误，所以<b>只对显示文本调用</b>；
    /// 需要保留全文的地方（日志/排查）传 <paramref name="detailed"/> = true 跳过脱敏。
    /// </para>
    /// </summary>
    /// <param name="value">待处理文本。</param>
    /// <param name="detailed">true = 只做 <see cref="Clean"/>，不脱敏（日志文件用）。</param>
    public static string Redact(string? value, bool detailed = false)
    {
        var text = Clean(value);

        if (detailed || text.Length == 0)
        {
            return text;
        }

        text = RedactTracebacks(text);

        return RedactLines(text);
    }

    /// <summary>把每一段 Python traceback（到最后的异常行为止）替换成占位文案。</summary>
    private static string RedactTracebacks(string text)
    {
        if (text.IndexOf("Traceback (most recent call last)", StringComparison.Ordinal) < 0)
        {
            return text;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var builder = new StringBuilder(text.Length);
        var index = 0;
        var redacted = false;

        while (index < lines.Length)
        {
            var line = lines[index];

            if (!TracebackHeader.IsMatch(line.TrimEnd()))
            {
                builder.AppendLine(line);
                index++;
                continue;
            }

            redacted = true;

            // 跳过 traceback 头
            index++;

            // 帧体：缩进行（File "x" / 源码行 / ^^^ 指示）与空行
            while (index < lines.Length
                   && (lines[index].Length == 0 || char.IsWhiteSpace(lines[index][0])))
            {
                index++;
            }

            // 末行异常（形如 ModuleNotFoundError: No module named 'docx'）也属于这段
            if (index < lines.Length && ExceptionLine.IsMatch(lines[index]))
            {
                index++;
            }

            builder.AppendLine(TracebackPlaceholder);
        }

        if (!redacted)
        {
            return text;
        }

        // 统一用 \n 拼接后还原成当前平台换行
        return builder.ToString().Replace("\n", Environment.NewLine).TrimEnd();
    }

    /// <summary>
    /// 逐行脱敏：折叠疑似 base64 长串、截断超长行。
    /// <para>
    /// 代码块（三个反引号包裹）整段跳过 —— 里面的长行是用户要的代码，不该被截断；
    /// 代码块里也可能出现被当作 base64 的长变量名 / 哈希，同样保留。
    /// </para>
    /// </summary>
    private static string RedactLines(string text)
    {
        if (text.Length < MinBase64Run)
        {
            return text;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var builder = new StringBuilder(text.Length);
        var inFence = false;
        var changed = false;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }

            var current = line;

            if (!inFence)
            {
                if (Base64Run.IsMatch(current))
                {
                    current = Base64Run.Replace(current, m => $"[已省略 {m.Length:N0} 字符的数据]");
                    changed = true;
                }

                // 表格行的长是因为列多，截断反而看不全，跳过
                var isTable = current.Contains('|') || current.Contains('\t');

                if (current.Length > MaxLineChars && !isTable)
                {
                    current = current[..MaxLineChars] + "…（已截断）";
                    changed = true;
                }
            }

            builder.Append(current).Append('\n');
        }

        if (!changed)
        {
            return text;
        }

        var result = builder.ToString().TrimEnd('\n');

        return text.EndsWith('\n') ? result + Environment.NewLine : result;
    }

    /// <summary>该文本是否含孤立代理项或替换符（用于日志诊断）。</summary>
    public static bool IsSuspicious(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(c) || c == '\uFFFD')
            {
                return true;
            }
        }

        return false;
    }
}
