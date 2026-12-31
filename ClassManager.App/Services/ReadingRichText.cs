using System.Text;

namespace ClassManager.App.Services;

public enum MathScript
{
    Normal,
    Super,
    Sub
}

/// <summary>一段文字及其公式上下标类型。</summary>
public readonly record struct RichRun(string Text, MathScript Kind);

/// <summary>
/// 阅读分栏的公式来自 Word 原生公式（OMML）。解析脚本用四个私用区字符把上下标包起来，
/// 让题号、选项、答案等文本规则照常工作；本类负责在排版、网页和 AI 请求边界还原或清除它们。
/// 上下标之外的原字符保留为普通 ASCII，避免 Unicode 上下标字符在缺少字体的电脑上变成方框。
/// </summary>
public static class ReadingRichText
{
    public const char SuperOpen = '\uE000';
    public const char SuperClose = '\uE001';
    public const char SubOpen = '\uE002';
    public const char SubClose = '\uE003';

    private static readonly char[] Marks = [SuperOpen, SuperClose, SubOpen, SubClose];

    public static bool HasMarkup(string? value) =>
        !string.IsNullOrEmpty(value) && value.IndexOfAny(Marks) >= 0;

    public static string Strip(string? value)
    {
        if (!HasMarkup(value)) return value ?? "";
        var text = new StringBuilder(value!.Length);
        foreach (char c in value)
            if (c is not (SuperOpen or SuperClose or SubOpen or SubClose)) text.Append(c);
        return text.ToString();
    }

    /// <summary>按出现顺序拆成普通、上标、下标三段。孤立的标记字符忽略；未闭合的按普通文字输出。</summary>
    public static IReadOnlyList<RichRun> Parse(string? value)
    {
        var runs = new List<RichRun>();
        if (string.IsNullOrEmpty(value)) return runs;
        var buffer = new StringBuilder();
        MathScript kind = MathScript.Normal;
        void Flush()
        {
            if (buffer.Length == 0) return;
            string text = buffer.ToString();
            buffer.Clear();
            if (runs.Count > 0 && runs[^1].Kind == kind)
                runs[^1] = runs[^1] with { Text = runs[^1].Text + text };
            else
                runs.Add(new(text, kind));
        }
        foreach (char c in value)
        {
            if (c is SuperOpen or SubOpen)
            {
                Flush();
                kind = c == SuperOpen ? MathScript.Super : MathScript.Sub;
                continue;
            }
            if (c is SuperClose or SubClose)
            {
                bool matches = (c == SuperClose && kind == MathScript.Super) ||
                               (c == SubClose && kind == MathScript.Sub);
                if (!matches) continue;
                Flush();
                kind = MathScript.Normal;
                continue;
            }
            buffer.Append(c);
        }
        // 扫描截断等异常造成的未闭合标记：剩余文字按普通文字显示。
        if (kind != MathScript.Normal)
        {
            kind = MathScript.Normal;
        }
        Flush();
        return runs;
    }

    /// <summary>
    /// 纯文本展示：能整体换成 Unicode 上下标就换（x²、aₙ），否则保留 ^(…) / _(…) 的写法，
    /// 不把指数悄悄丢掉（旧写法会把 x^(1.5) 变成 x1.5）。
    /// </summary>
    public static string ToDisplay(string? value)
    {
        if (!HasMarkup(value)) return value ?? "";
        var text = new StringBuilder(value!.Length);
        foreach (var run in Parse(value))
        {
            if (run.Kind == MathScript.Normal)
            {
                text.Append(run.Text);
                continue;
            }
            string? mapped = MapAll(run.Text, run.Kind == MathScript.Super);
            if (mapped is not null) text.Append(mapped);
            else text.Append(run.Kind == MathScript.Super ? "^(" : "_(").Append(run.Text).Append(')');
        }
        return text.ToString();
    }

    private static string? MapAll(string text, bool sup)
    {
        var mapped = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == ' ')
            {
                mapped.Append(c);
                continue;
            }
            char? value = Map(c, sup);
            if (value is null) return null;
            mapped.Append(value.Value);
        }
        return mapped.ToString();
    }

    private static char? Map(char c, bool sup) =>
        (sup ? SuperMap : SubMap).TryGetValue(c, out char value) ? value : null;

    private static readonly Dictionary<char, char> SuperMap = new()
    {
        ['0'] = '\u2070', ['1'] = '\u00b9', ['2'] = '\u00b2', ['3'] = '\u00b3', ['4'] = '\u2074',
        ['5'] = '\u2075', ['6'] = '\u2076', ['7'] = '\u2077', ['8'] = '\u2078', ['9'] = '\u2079',
        ['+'] = '\u207a', ['-'] = '\u207b', ['\u2212'] = '\u207b', ['='] = '\u207c',
        ['('] = '\u207d', [')'] = '\u207e', ['n'] = '\u207f', ['i'] = '\u2071',
        ['a'] = '\u1d43', ['b'] = '\u1d47', ['c'] = '\u1d9c', ['d'] = '\u1d48', ['e'] = '\u1d49',
        ['f'] = '\u1da0', ['g'] = '\u1d4d', ['h'] = '\u02b0', ['j'] = '\u02b2', ['k'] = '\u1d4f',
        ['l'] = '\u02e1', ['m'] = '\u1d50', ['o'] = '\u1d52', ['p'] = '\u1d56', ['r'] = '\u02b3',
        ['s'] = '\u02e2', ['t'] = '\u1d57', ['u'] = '\u1d58', ['v'] = '\u1d5b', ['w'] = '\u02b7',
        ['x'] = '\u02e3', ['y'] = '\u02b8', ['z'] = '\u1dbb'
    };

    private static readonly Dictionary<char, char> SubMap = new()
    {
        ['0'] = '\u2080', ['1'] = '\u2081', ['2'] = '\u2082', ['3'] = '\u2083', ['4'] = '\u2084',
        ['5'] = '\u2085', ['6'] = '\u2086', ['7'] = '\u2087', ['8'] = '\u2088', ['9'] = '\u2089',
        ['+'] = '\u208a', ['-'] = '\u208b', ['\u2212'] = '\u208b', ['='] = '\u208c',
        ['('] = '\u208d', [')'] = '\u208e', ['a'] = '\u2090', ['e'] = '\u2091', ['o'] = '\u2092',
        ['x'] = '\u2093', ['h'] = '\u2095', ['k'] = '\u2096', ['l'] = '\u2097', ['m'] = '\u2098',
        ['n'] = '\u2099', ['p'] = '\u209a', ['s'] = '\u209b', ['t'] = '\u209c'
    };
}
