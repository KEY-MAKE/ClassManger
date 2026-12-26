using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ClassManager.App.Services;

public sealed record ExamContentIssue(string Code, string Message, bool IsError = false);

/// <summary>独立于 AI 开关的内容守恒检查。只按原稿证据检查，不假设高考试卷固定题数。</summary>
public static class ExamContentAudit
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly Regex Number = new(@"^\s*(?:第\s*(\d{1,3})\s*题\s*[:：.．、]?|(\d{1,3})\s*[.．、)）]\s*)(.*)$");
    private static readonly Regex Option = new(@"(?<![A-Za-z])([A-HＡ-Ｈ])[.．、)）]\s*");

    public static IReadOnlyList<ExamContentIssue> Inspect(string exam, ReadingPaper paper)
    {
        using var zip = ZipFile.OpenRead(exam);
        using var input = zip.GetEntry("word/document.xml")?.Open() ?? throw new InvalidDataException("原卷缺少正文。");
        var xml = XDocument.Load(input);
        var rows = xml.Descendants(W + "p").Select(p => new
        {
            Text = string.Concat(p.Descendants().Where(e => e.Name.LocalName is "t" or "br" or "cr" or "tab")
                .Where(e => e.Ancestors(W + "p").FirstOrDefault() == p)
                .Select(e => e.Name.LocalName == "t" ? e.Value : "\n")).Trim(),
            InTable = p.Ancestors(W + "tbl").Any()
        }).Where(r => r.Text.Length > 0).ToArray();
        var questions = paper.Groups.SelectMany(g => g.Questions).ToArray();
        var numbers = questions.Select(q => q.Number).ToHashSet(StringComparer.Ordinal);
        var issues = new List<ExamContentIssue>();
        var missing = new HashSet<string>();
        var text = string.Join("\n", rows.Select(r => r.Text));
        // 只有明确的作答范围和带下划线的空号可以直接确认漏题。
        foreach (Match m in Regex.Matches(text, @"(?:完成|回答)\s*(\d{1,3})\s*[～~—–\-至]\s*(\d{1,3})\s*(?:小?题)"))
            if (int.TryParse(m.Groups[1].Value, out int first) && int.TryParse(m.Groups[2].Value, out int last)
                && first > 0 && last >= first && last - first <= 100)
                for (int n = first; n <= last; n++)
                    if (!numbers.Contains(n.ToString())) missing.Add(n.ToString());
        foreach (Match m in Regex.Matches(text, @"[_＿]{2,}\s*[(（]?\s*(\d{1,3})\s*[)）]?\s*[_＿]*"))
            if (!numbers.Contains(m.Groups[1].Value)) missing.Add(m.Groups[1].Value);

        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.InTable) continue; // 材料内表格自带的编号不是正卷题号。
            var match = Number.Match(row.Text);
            if (!match.Success || Administrative(row.Text)) continue;
            string number = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;

            // 「0.00」「0.32」这类浓度/数值数据行会撞上题号正则，但它们不是题号（题号从 1 起）；
            // 若不跳过，后面恰好跟着 A/B/C/D 选项行时会被误报成「漏了第 0 题」。
            if (!int.TryParse(number, out int numberValue) || numberValue < 1)
            {
                continue;
            }

            number = numberValue.ToString();
            string stem = match.Groups[3].Value;
            var optionRows = new List<string>();
            if (Option.IsMatch(stem)) optionRows.Add(stem);
            for (int j = i + 1; j < rows.Length && j <= i + 24; j++)
            {
                if (!rows[j].InTable && Number.IsMatch(rows[j].Text)) break;
                if (Option.IsMatch(rows[j].Text)) optionRows.Add(rows[j].Text);
                if (optionRows.Count == 0 && j >= i + 3) break;
            }
            bool certain = row.Text.TrimStart().StartsWith("第", StringComparison.Ordinal) ||
                stem.IndexOfAny(['?', '？']) >= 0 || optionRows.Count > 0;
            if (!certain) continue;
            if (!numbers.Contains(number)) { missing.Add(number); continue; }
            var matching = questions.Where(q => q.Number == number).ToArray();
            if (matching.Length != 1) continue;
            var expected = optionRows.SelectMany(t => Option.Matches(t).Select(m => Label(m.Groups[1].Value)))
                .ToHashSet(StringComparer.Ordinal);
            var actual = matching[0].Options.SelectMany(t => Option.Matches(t).Select(m => Label(m.Groups[1].Value)))
                .ToHashSet(StringComparer.Ordinal);
            if (expected.Count >= 2 && !expected.IsSubsetOf(actual))
                issues.Add(new("missing_option", $"第 {number} 题漏掉原稿选项标记：{string.Join("、", expected.Except(actual))}", true));
        }
        if (missing.Count > 0)
            issues.Add(new("missing_question", "原稿明确要求的题号或空号未进入课件：" + string.Join("、", missing.OrderBy(n => int.Parse(n))), true));
        foreach (var duplicate in questions.GroupBy(q => q.Number).Where(g => g.Count() > 1))
            issues.Add(new("duplicate_number", $"题号 {duplicate.Key} 重复，需核对分节编号和答案归属。"));

        string rendered = Key(string.Join("\n", paper.Groups.SelectMany(g => g.Material.Concat(
            g.Questions.SelectMany(q => new[] { q.Stem }.Concat(q.Options))))));
        foreach (var row in rows.Where(r => !Administrative(r.Text)))
        {
            string value = Key(row.Text);
            if (value.Length >= 35 && !rendered.Contains(value, StringComparison.Ordinal))
                issues.Add(new("text_difference", "正文与课件存在差异，需核对：" + Short(row.Text)));
        }
        foreach (string kind in new[] { "七选五", "语法填空", "完形填空" })
            if (rows.Any(r => Regex.IsMatch(r.Text, @"^(?:第[一二三四]节\s*)?" + kind)) &&
                !paper.Groups.Any(g => g.Kind == kind || g.Title.Contains(kind, StringComparison.Ordinal)))
                issues.Add(new("missing_section", $"原稿包含“{kind}”标题，但课件未识别到该题型。"));
        return issues.Distinct().ToArray();
    }

    public static async Task<int> VerifyAsync(string exam, ReadingPaper paper, string folder,
        IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var issues = await Task.Run(() => Inspect(exam, paper), ct).ConfigureAwait(false);
        Directory.CreateDirectory(folder);
        string report = Path.Combine(folder, $"本地内容检查-{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(report, new[]
        {
            "本地内容检查（不调用 AI）：题号、空号、原稿选项、长正文和题型。",
            $"材料组 {paper.Groups.Count}，题目 {paper.Groups.Sum(g => g.Questions.Count)}。"
        }.Concat(issues.Count == 0 ? ["未发现本地能够确认的内容差异。"] :
            issues.Select(i => $"[{(i.IsError ? "错误" : "待复核")}] {i.Code}：{i.Message}")), Encoding.UTF8, ct).ConfigureAwait(false);
        foreach (var issue in issues) progress?.Report(issue.Message);
        if (issues.Any(i => i.IsError))
            throw new InvalidDataException("本地检查发现明确漏题或漏选项，已停止生成。请查看备课资料中的本地内容检查记录。");
        progress?.Report($"本地内容检查完成，{issues.Count} 处待复核，未调用 AI。");
        return issues.Count;
    }

    private static string Label(string value) => ((char)(value[0] >= 'Ａ' ? value[0] - 'Ａ' + 'A' : value[0])).ToString();
    private static string Key(string text) => new(text.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
    private static string Short(string text) => text.Length > 120 ? text[..120] + "…" : text;
    private static bool Administrative(string text) => Regex.IsMatch(text,
        @"答题卡|注意事项|答卷前|试题满分|密封线|装订线|条形码|学校.*姓名|第\s*\d+\s*页|共\s*\d+\s*(?:小?题|分|页)");
}
