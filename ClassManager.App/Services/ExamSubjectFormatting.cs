using System.Globalization;
using System.Text.RegularExpressions;

namespace ClassManager.App.Services;

public sealed partial class ExamSubjectOrganizer
{
    private const string Arabic = @"(?<n>[0-9０-９]{1,2})";
    private const string SectionNumber = @"(?<n>[一二三四五六七八九十]{1,3}|[0-9０-９]{1,2}|[Ⅰ-Ⅻ])";
    private const string Separator = @"(?:[.．。:：](?![0-9０-９])|[、)）])";
    // OCR 偶尔漏掉编号后的点。仅在编号和正文间存在空白，且正文以文字开头时接受。
    private const string NumberEnd = @"(?:\s*" + Separator + @"|\s+(?=[\p{L}“‘《]))";
    private const string Question = @"(?:第\s*" + SectionNumber + @"\s*题\s*" + Separator + "?|" + Arabic + NumberEnd + ")";
    private const string Answer = @"(?:【(?:参考)?答案】\s*[:：]?|(?:参考)?答案\s*[:：])";
    private const string Explanation = @"(?:【(?:解析|详解)】\s*[:：]?|(?:解析|详解)\s*[:：])";
    private static readonly Regex SectionPrefix = new(
        @"^(?:第\s*" + SectionNumber + @"\s*(?:部分|大题|节)\s*" + Separator + "?|" + SectionNumber + NumberEnd + @")\s*");
    private static readonly Regex OptionPrefix = new(
        @"^(?:[(（]\s*(?<letter>[A-HＡ-Ｈa-hａ-ｈ])\s*[)）]|(?<letter>[A-HＡ-Ｈa-hａ-ｈ])(?:\s*" + Separator + @"|\s+(?=[\u3400-\u9fff])))\s*");
    private static readonly Regex QuestionPrefix = new("^" + Question + @"\s*");
    private static readonly Regex AnswerPrefix = new(
        "^(?:" + Answer + @"\s*(?:" + Question + ")?|" + Question + @"\s*(?:" + Answer + @")?|" + Arabic + Answer + @")\s*");
    private static readonly Regex ExplanationPrefix = new(
        @"^(?:【第?" + Arabic + @"题(?:解析|详解)】|" + Question + @"\s*(?:" + Explanation + @")?|" + Explanation + @")\s*");
    private static readonly Regex ProtectedPrefix = new(
        @"^(?:[0-9０-９]|第\s*[一二三四五六七八九十0-9０-９]|[(（]\s*[一二三四五六七八九十0-9０-９]|[①-⑳]|【|[A-HＡ-Ｈ]\s*$)");

    private static readonly string[] ChineseNumbers = Enumerable.Range(0, 100).Select(n =>
    {
        const string digits = "零一二三四五六七八九";
        if (n < 10) return digits[n].ToString();
        return (n >= 20 ? digits[n / 10].ToString() : "") + "十" + (n % 10 > 0 ? digits[n % 10].ToString() : "");
    }).ToArray();

    internal static string ChineseNumber(int n) => ChineseNumbers[n];

    internal static int? Number(string value)
    {
        if (value.Length is 0 or > 3) return null;
        if (value is [>= 'Ⅰ' and <= 'Ⅻ']) return value[0] - 'Ⅰ' + 1;
        if (!int.TryParse(value.Normalize(System.Text.NormalizationForm.FormKC), NumberStyles.None,
                CultureInfo.InvariantCulture, out var n))
        {
            n = Array.IndexOf(ChineseNumbers, value);
        }

        return n is >= 1 and <= 99 ? n : null;
    }

    /// <summary>只更新段首结构符号。遇到模型改号、跨段引用或疑似小数、小问时保留原文。</summary>
    public static string FormatParagraph(ExamSubjectParagraph paragraph, ExamSubjectTag tag)
        => TryFormat(paragraph, tag) ?? paragraph.Text;

    private static string? TryFormat(ExamSubjectParagraph paragraph, ExamSubjectTag tag)
    {
        if (paragraph.Id != tag.Id || string.IsNullOrWhiteSpace(paragraph.Text)) return null;

        string text = paragraph.Text.TrimStart();
        string prefix;
        Match match;
        if (tag.Role == "option")
        {
            if (tag.Marker is not [>= 'A' and <= 'H']) return null;
            match = OptionPrefix.Match(text);
            if (match.Success && match.Groups["letter"].Value.Normalize(System.Text.NormalizationForm.FormKC)
                .ToUpperInvariant() != tag.Marker)
                return null;
            prefix = tag.Marker + ". ";
        }
        else
        {
            if (Number(tag.Marker) is not int n) return null;
            (prefix, match) = tag.Role switch
            {
                "section" => (ChineseNumbers[n] + "、", SectionPrefix.Match(text)),
                "question" => ($"{n}. ", QuestionPrefix.Match(text)),
                "answer" => ($"【答案】{n}. ", AnswerPrefix.Match(text)),
                "explanation" => ($"【{n}题详解】", ExplanationPrefix.Match(text)),
                _ => ("", Match.Empty),
            };
            if (prefix.Length == 0) return null;
            var existing = match.Groups["n"];
            if (existing.Success && Number(existing.Value) != n) return null;
            if (paragraph.HasMedia && !existing.Success) return null;
        }

        if (!match.Success && (paragraph.HasMedia || ProtectedPrefix.IsMatch(text)
            || SectionPrefix.IsMatch(text) || OptionPrefix.IsMatch(text)))
        {
            return null;
        }

        // 独立标记可能是答案区总标题或仅有篇号的英文阅读标题。
        if (match.Length == text.Length && !paragraph.HasMedia) return null;
        return prefix + text[match.Length..];
    }
}
