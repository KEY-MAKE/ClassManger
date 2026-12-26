using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ClassManager.App.Services;

/// <summary>仅在 Word 副本的正文层调整结构，图片、关系、公式等其他部件不经模型重建。</summary>
public sealed class ExamWordNormalizer(IAiChatService chat)
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly Regex Section = new(@"^\s*[一二三四五六七八九十]{1,3}、");
    private static readonly Regex Group = new(@"^\s*[(（](?<n>[一二三四五六七八九十]{1,3})[)）]");
    private static readonly Regex Question = new(@"^\s*(?:第\s*\d{1,2}\s*题|\d{1,2}\s*[.．、)）](?!\d))");
    private static readonly Regex Option = new(@"(?<!\S)(?:[(（](?<letter>[A-H])[)）]|(?<letter>[A-H])[.．、)）])");

    public async Task NormalizeAsync(string sourcePath, string targetPath, string subject, bool isAnswer,
        IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(targetPath);
        if (File.Exists(target)) throw new IOException("整理后的 Word 已存在，请另选文件名。");
        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".cm-exam-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                // 允许老师保留已在 Word/WPS 中打开的原卷，整理以磁盘上已保存的版本为准。
                await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    await source.CopyToAsync(copy, ct).ConfigureAwait(false);
                }

                copy.Position = 0;
                using var zip = new ZipArchive(copy, ZipArchiveMode.Update);
                var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("未找到 Word 正文。");
                XDocument doc;
                await using (var input = entry.Open())
                {
                    doc = await XDocument.LoadAsync(input, LoadOptions.PreserveWhitespace, ct).ConfigureAwait(false);
                }

                var body = doc.Root?.Element(W + "body") ?? throw new InvalidDataException("Word 正文格式无法识别。");
                ExpandSimpleParagraphs(body, isAnswer);
                var elements = body.Elements(W + "p").ToArray();
                var rows = elements.Select((p, index) => ReadParagraph(p, index + 1)).ToArray();
                var tags = await new ExamSubjectOrganizer(chat).OrganizeAsync(rows, subject, isAnswer, progress, ct)
                    .ConfigureAwait(false);
                ApplyTags(elements, rows, tags, isAnswer, ct);

                await using var output = entry.Open();
                output.SetLength(0);
                await doc.SaveAsync(output, SaveOptions.DisableFormatting, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temp, target);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // 只读直属文本。遇到公式、图、域或修订等不可跨越的内容时，放入占位符阻止前缀识别越界。
    private static ExamSubjectParagraph ReadParagraph(XElement p, int id)
    {
        var text = new StringBuilder();
        bool complex = false;
        bool hasText = false;
        foreach (var child in p.Elements().Where(e => e.Name != W + "pPr"))
        {
            if (child.Name == W + "bookmarkStart" || child.Name == W + "bookmarkEnd" || child.Name == W + "proofErr")
                continue;
            if (child.Name != W + "r")
            {
                complex = true;
                text.Append('\uFFFC');
                continue;
            }

            foreach (var part in child.Elements().Where(e => e.Name != W + "rPr"))
            {
                if (part.Name == W + "t")
                {
                    text.Append(part.Value);
                    hasText |= !string.IsNullOrWhiteSpace(part.Value);
                }
                else
                {
                    complex = true;
                    text.Append('\uFFFC');
                }
            }
        }

        return new(id, hasText ? text.ToString() : "", complex);
    }

    private static void ApplyTags(XElement[] elements, ExamSubjectParagraph[] rows,
        IReadOnlyList<ExamSubjectTag> tags, bool isAnswer, CancellationToken ct)
    {
        int group = 0;
        bool awaitingQuestion = false;
        for (int i = 0; i < elements.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var p = elements[i];
            var tag = tags[i];
            string text = ExamSubjectOrganizer.FormatParagraph(rows[i], tag);
            if (text != rows[i].Text)
            {
                ReplacePrefix(p, rows[i].Text, text);
                // 已换成显式题号，去掉该段原有的 Word 自动编号，避免显示双号。
                p.Element(W + "pPr")?.Element(W + "numPr")?.Remove();
            }

            if (isAnswer) continue;
            if (tag.Role == "section" || Section.IsMatch(text))
            {
                group = 0;
                awaitingQuestion = false;
            }
            else if (Group.Match(text) is { Success: true } heading)
            {
                group = ExamSubjectOrganizer.Number(heading.Groups["n"].Value) ?? group;
                awaitingQuestion = true;
            }
            else if (tag.Role == "question" || Question.IsMatch(text))
            {
                awaitingQuestion = false;
            }
            else if (tag.Role == "passage" && !awaitingQuestion && group < 99)
            {
                string title = $"（{ExamSubjectOrganizer.ChineseNumber(++group)}）阅读材料";
                p.AddBeforeSelf(new XElement(W + "p", new XElement(W + "r",
                    new XElement(W + "rPr", new XElement(W + "b")), new XElement(W + "t", title))));
                awaitingQuestion = true;
            }
        }
    }

    // 找出不变的正文后缀。只替换前面的 w:t 字符，保留题干各 run 的样式及所有非文本节点。
    private static void ReplacePrefix(XElement p, string original, string formatted)
    {
        int oldLength = original.Length, newLength = formatted.Length;
        while (oldLength > 0 && newLength > 0 && original[oldLength - 1] == formatted[newLength - 1])
        {
            oldLength--;
            newLength--;
        }

        var replacement = formatted[..newLength];
        foreach (var part in p.Elements(W + "r").Elements(W + "t"))
        {
            int remove = Math.Min(oldLength, part.Value.Length);
            part.Value = replacement + part.Value[remove..];
            part.SetAttributeValue(XNamespace.Xml + "space", "preserve");
            replacement = "";
            oldLength -= remove;
            if (oldLength == 0) break;
        }
    }

    // 仅拆分单个普通文本 run。复杂排版整段保留，不克隆图、域、分节符或书签。
    private static void ExpandSimpleParagraphs(XElement body, bool isAnswer)
    {
        foreach (var p in body.Elements(W + "p").ToList())
        {
            var props = p.Element(W + "pPr");
            if (p.Elements().Where(e => e.Name != W + "pPr").ToArray() is not [var run]
                || run.Name != W + "r" || props?.Element(W + "sectPr") != null
                || props?.Element(W + "numPr") != null || props?.Element(W + "pageBreakBefore") != null)
                continue;

            var parts = run.Elements().Where(e => e.Name != W + "rPr").ToArray();
            if (parts.Any(e => e.Name != W + "t" && e.Name != W + "tab" && e.Name != W + "cr"
                && (e.Name != W + "br" || e.Attribute(W + "type") != null || e.Attribute(W + "clear") != null)))
                continue;

            var text = string.Concat(parts.Select(e => e.Name == W + "t" ? e.Value : e.Name == W + "tab" ? "\t" : "\n"));
            var lines = text.Split('\n').SelectMany(line => isAnswer ? [line] : SplitOptions(line)).ToArray();
            if (lines.Length <= 1) continue;
            var current = p;
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    var next = new XElement(W + "p", props, new XElement(W + "r", run.Element(W + "rPr")));
                    current.AddAfterSelf(next);
                    current = next;
                }
                var r = current.Element(W + "r")!;
                r.Elements().Where(e => e.Name != W + "rPr").Remove();
                foreach (string segment in lines[i].Split('\t'))
                {
                    if (r.Element(W + "t") != null) r.Add(new XElement(W + "tab"));
                    r.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), segment));
                }
            }
        }
    }

    private static IEnumerable<string> SplitOptions(string line)
    {
        var marks = Option.Matches(line);
        if (marks.Count is < 2 or > 8) return [line];
        string stem = line[..marks[0].Index];
        if (!string.IsNullOrWhiteSpace(stem) && !Question.IsMatch(stem)) return [line];
        var result = new List<string>();
        if (!string.IsNullOrWhiteSpace(stem)) result.Add(stem);
        for (int i = 0; i < marks.Count; i++)
        {
            int end = i + 1 == marks.Count ? line.Length : marks[i + 1].Index;
            var mark = marks[i];
            if (mark.Groups["letter"].Value[0] != 'A' + i || string.IsNullOrWhiteSpace(line[(mark.Index + mark.Length)..end]))
                return [line];
            result.Add(line[(result.Count == 0 ? 0 : mark.Index)..end]);
        }

        return result;
    }
}
