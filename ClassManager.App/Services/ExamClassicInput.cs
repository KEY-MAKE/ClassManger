using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ClassManager.App.Services;

/// <summary>仅调整经典引擎的临时输入。原卷、整理后的 Word 和内置引擎均保持原样。</summary>
public static class ExamClassicInput
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly Regex Number = new(@"^(\d{1,2})\s*(?:[.．](?!\d)|[、)）])\s*");
    private static readonly Regex PassageStart = new(
        @"^(?:请?阅读(?:下面|以下|下列|下文|材料|短文|选文|文本)|(?:请结合|根据)下列材料|(?:Passage|Text)\s+[A-H]\b|Read the following (?:passage|text))",
        RegexOptions.IgnoreCase);
    private static readonly Regex NamedNumber = new(
        @"^\s*第\s*([一二三四五六七八九十]{1,3}|[0-9０-９]{1,2})\s*题(?=[\s.．、:：]|$)\s*[.．、:：]?\s*");
    private static readonly Regex Instructions = new(
        @"^(?:答卷前|答题前|考试结束后|回答选择题时|本试卷|注意事项|请将答案|将答案|考生务必|作图可先)");
    private static readonly Regex Subject = new(
        @"^(?:小学|初中|高中|[初高][一二三])?(?:语文|英语|数学|地理|历史|政治|思想政治|道德与法治|物理|化学|生物学?|科学|信息技术|English)(?:试题|试卷)?$");

    public static (string Exam, string Answer) Prepare(string examPath, string answerPath,
        string workDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(examPath))
            throw new FileNotFoundException("找不到试题原卷。", examPath);
        if (!File.Exists(answerPath))
            throw new FileNotFoundException("经典版需要答案文件，请选择配套答案。", answerPath);

        var directory = Directory.CreateDirectory(Path.Combine(workDirectory, $"classic-{Guid.NewGuid():N}")).FullName;
        var gaps = new SortedSet<int>();
        string exam = PrepareCopy(examPath, Path.Combine(directory, "exam.docx"), body =>
        {
            bool section = false, found = false, changed = false;
            int previous = 0, group = 0;
            bool insideQuestion = false;
            XElement? passage = null;
            foreach (var p in body.Elements(W + "p").ToList())
            {
                ct.ThrowIfCancellationRequested();
                changed |= NormalizeNumber(p);
                var text = Text(p);
                if (!found && IsFirstSection(text))
                    section = true;
                if (Regex.IsMatch(text, @"^[一二三四五六七八九十]+、"))
                {
                    insideQuestion = false;
                    group = 0;
                    passage = null;
                }
                else if (Regex.Match(text, @"^[(（]([一二三四五六七八九十]+)[）)]") is { Success: true } heading)
                {
                    insideQuestion = false;
                    group = ExamSubjectOrganizer.Number(heading.Groups[1].Value) ?? group;
                    passage = null;
                }
                else if (insideQuestion && PassageStart.IsMatch(text))
                    passage ??= p;
                var match = Number.Match(text);
                if (!match.Success || Instructions.IsMatch(text[match.Length..])
                    || ExamSubjectOrganizer.Number(match.Groups[1].Value) is not int number || number <= previous)
                    continue;

                if (!found && !section)
                {
                    InsertSection(body);
                    changed = true;
                }
                // 仅在确实遇到下一题后才另起材料组。避免把上一道题的结尾当成新篇。
                if (passage != null && group < 99)
                {
                    group = Math.Max(1, group) + 1;
                    passage.AddBeforeSelf(Paragraph($"（{ExamSubjectOrganizer.ChineseNumber(group)}）阅读材料"));
                    changed = true;
                }
                insideQuestion = true;
                passage = null;
                found = true;
                if (number > previous + 1)
                    gaps.Add(number);
                previous = number;
            }
            return changed;
        }, ct);

        string answer = PrepareCopy(answerPath, Path.Combine(directory, "answer.docx"), body =>
        {
            // 经典版不展示答案插图，却会在读原卷前用同名 rId 写入图片缓存。
            // 仅从解析用副本移除纯图片，避免同名答案图代替题图。
            var pictures = body.Descendants(W + "drawing").Where(d =>
                d.Descendants(A + "blip").Any() && !d.Descendants(W + "t").Any()).ToList();
            pictures.Remove();
            bool changed = pictures.Count > 0;
            foreach (var p in body.Elements(W + "p"))
                changed |= NormalizeNumber(p);
            changed |= NormalizeChoiceGrid(body);

            var lines = body.Elements(W + "p").Select(p => (Node: p, Text: Text(p))).ToList();
            bool marked = lines.Any(l => Regex.IsMatch(l.Text, @"[【\[](?:答案|解析|\d{1,2}题详解)[】\]]"));
            // 增加空编号会令旧引擎退出纯答案模式。先标注已有的纯答案正文，保住原有答案。
            if (!marked)
            {
                int header = lines.FindIndex(l => Regex.IsMatch(l.Text, @"^(?:参考)?答案(?:[与及]解析)?\s*[:：]?$"));
                var start = lines.Skip(header + 1).FirstOrDefault(l => Number.IsMatch(l.Text));
                bool alreadyLoose = header >= 0 && lines.Skip(header + 1)
                    .Count(l => Regex.IsMatch(l.Text, @"^\d{1,2}\s*[.．、]\s*[A-H]{1,4}\s*$")) >= 2;
                if (start.Node != null && (!alreadyLoose || gaps.Count > 0)
                    && (header >= 0 || Regex.IsMatch(start.Text, @"^\d{1,2}\s*[.．、]\s*[A-H]{1,6}\s*$")))
                {
                    start.Node.AddBeforeSelf(Paragraph("【答案】"));
                    marked = changed = true;
                }
            }
            if (marked)
            {
                foreach (var (_, text) in lines)
                    foreach (Match match in Regex.Matches(text, @"(?:^|\s|[】\]])(\d{1,2})\s*[.．、]|[【\[](\d{1,2})题详解"))
                        if (ExamSubjectOrganizer.Number(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) is int n)
                            gaps.Remove(n);
            }

            // 旧引擎只接受连续编号或答案索引中出现过的编号。只登记断点题号，
            // 不填写任何答案文字，缺答仍由引擎报告。每题独立成段，置于 sectPr 之前。
            foreach (int number in gaps)
            {
                ct.ThrowIfCancellationRequested();
                var marker = Paragraph($"【答案】{number}.");
                if (body.Element(W + "sectPr") is { } end) end.AddBeforeSelf(marker);
                else body.Add(marker);
                changed = true;
            }
            return changed;
        }, ct);
        return (exam, answer);
    }

    private static bool NormalizeNumber(XElement paragraph)
    {
        // PDF 识别出的“第一题：”需变为引擎可读的“1. ”，只改首个文本节点。
        if (paragraph.Descendants(W + "t").FirstOrDefault() is not { } first) return false;
        if (Regex.Match(first.Value, @"^(\d{1,2})[.．](?=\d{4}年)") is { Success: true } year)
        {
            first.Value = year.Groups[1].Value + ". " + first.Value[year.Length..];
            return true;
        }
        var match = NamedNumber.Match(first.Value);
        if (!match.Success || ExamSubjectOrganizer.Number(match.Groups[1].Value) is not int number) return false;
        first.Value = $"{number}. " + first.Value[match.Length..];
        return true;
    }

    private static bool NormalizeChoiceGrid(XElement body)
    {
        // OCR 会将横排的题号和答案逐格拆成段落。仅处理行数相符且每格明确的选择题表。
        var rows = body.Elements(W + "p").Select(p => (Node: p, Text: Text(p))).Where(l => l.Text != "").ToList();
        bool changed = false;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Text.TrimEnd(':', '：') != "题号") continue;
            int j = i + 1;
            while (j < rows.Count && Regex.IsMatch(rows[j].Text, @"^[1-9][0-9]?$")) j++;
            int count = j - i - 1;
            if (count == 0 || j + count >= rows.Count || rows[j].Text.TrimEnd(':', '：') is not ("答案" or "参考答案"))
                continue;
            var numbers = rows.GetRange(i + 1, count).Select(row => row.Text).ToList();
            var choices = rows.GetRange(j + 1, count).Select(row => row.Text).ToList();
            if (numbers.Distinct().Count() != count || choices.Any(x => !Regex.IsMatch(x, "^[A-H]{1,6}$"))
                || rows.GetRange(i, 2 * count + 2).Any(row => row.Node.Descendants(W + "drawing").Any()))
                continue;
            rows[i].Node.ReplaceWith(Paragraph("【答案】" + string.Join(" ", numbers.Zip(choices, (n, c) => $"{n}. {c}"))));
            rows.GetRange(i + 1, 2 * count + 1).Select(row => row.Node).Remove();
            i = j + count;
            changed = true;
        }
        return changed;
    }

    // 与内置引擎的首节规则对应。题号前已有可识别的小节时，不额外套一层大题。
    private static bool IsFirstSection(string text)
    {
        if (text.Length == 0 || "？！?!".Contains(text[^1])) return false;
        int colon = text.IndexOfAny(['：', ':']);
        string core = colon >= 0 ? text[..colon].Trim() : Regex.Replace(text, @"。\s*[（(]?\s*\d+\s*分\s*[）)]?\s*$", "");
        return core.Length <= (colon >= 0 ? 24 : 50) && !core.Contains('。')
            && !(colon >= 0 && core.Contains('，')) && !Regex.IsMatch(core, @"[；;，,、]$")
            && Regex.IsMatch(core, @"^(?:[一二三]\s*、|[（(][一二三][)）])\s*\S");
    }

    private static void InsertSection(XElement body)
    {
        var first = body.Elements(W + "p").Where(p => Text(p) != "" || p.Descendants(W + "drawing").Any())
            .Take(2).ToList();
        var section = Paragraph("一、试题");
        if (first.Count == 2 && Subject.IsMatch(Text(first[1]).Replace(" ", ""))
            && !Number.IsMatch(Text(first[0])) && !first[0].Descendants(W + "drawing").Any())
            first[1].AddAfterSelf(section);
        else if (first.Count > 0 && !Number.IsMatch(Text(first[0])) && (Subject.IsMatch(Text(first[0]).Replace(" ", ""))
            || Regex.IsMatch(Text(first[0]), @"^[^。？?!]{1,65}(?:试卷|试题|考试|练习卷|测试)$")))
            first[0].AddAfterSelf(section);
        else
            body.AddFirst(section);
    }

    private static string Text(XElement p) => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Trim();
    private static XElement Paragraph(string text) => new(W + "p", new XElement(W + "r", new XElement(W + "t", text)));

    private static string PrepareCopy(string source, string target, Func<XElement, bool> adjust, CancellationToken ct)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        XDocument document;
        using (var original = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        using (var xml = original.GetEntry("word/document.xml")?.Open()
                         ?? throw new InvalidDataException("未找到 Word 正文，请先将试卷转为 DOCX。"))
            document = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
        var body = document.Root?.Element(W + "body") ?? throw new InvalidDataException("Word 正文格式无法识别。");
        bool changed = adjust(body);
        ct.ThrowIfCancellationRequested();
        input.Position = 0;
        using var copy = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        input.CopyTo(copy);
        if (changed)
        {
            copy.Position = 0;
            using var archive = new ZipArchive(copy, ZipArchiveMode.Update);
            using var xml = archive.GetEntry("word/document.xml")!.Open();
            xml.SetLength(0);
            document.Save(xml, SaveOptions.DisableFormatting);
        }
        return target;
    }
}
