using System.Globalization;
using System.IO;

namespace ClassManager.App.Services;

/// <summary>按可投影字号分页。每道题的第一页参与顺序放映，其余页面通过内部链接访问。</summary>
internal static class ExamReadingLayout
{
    internal sealed record Panel(string[] Lines, string? Image = null);
    internal sealed record Question(string Title, int Group, string Number, Panel[] Left, Panel[] Right, Panel[] Answers)
    {
        // 回填题从含当前空号的材料页开始，上下段仍能按原顺序翻阅。
        public int FirstPart { get; } = Math.Max(0,
            Array.FindIndex(Left, panel => panel.Lines.Any(line => line.Contains($"___{Number}___"))));
    }
    internal readonly record struct Page(int Question, int Part = 0, bool Reveal = false, int Detail = 0);

    public static IEnumerable<(int After, string File)> Figures(ReadingGroup group) =>
        group.Images.Select((file, i) => (Math.Clamp(i < group.ImageAfter.Count ? group.ImageAfter[i] :
            group.Material.Count, 0, group.Material.Count), file));

    public static List<Question> Paginate(ReadingPaper paper, CancellationToken ct)
    {
        var result = new List<Question>();
        var groupNumber = 0;
        foreach (var group in paper.Groups)
        {
            ct.ThrowIfCancellationRequested();
            groupNumber++;
            var left = new List<Panel>();
            var title = (string.IsNullOrWhiteSpace(group.Section) ? group.Title : group.Section + " · " + group.Title).Trim();
            var shortTitle = Wrap(title, 15).FirstOrDefault() ?? "";
            // 超长标题本身可能包含作答要求，全文移入正文，不能只保留省略号。
            bool longTitle = shortTitle != title;
            var text = longTitle ? new List<string> { title } : new List<string>();
            var previous = 0;
            foreach (var (after, file) in Figures(group).OrderBy(x => x.After))
            {
                text.AddRange(group.Material.GetRange(previous, after - previous));
                left.AddRange(Blocks(text, true));
                text.Clear();
                left.Add(new([], file));
                previous = after;
            }
            left.AddRange(Blocks(text.Concat(group.Material.Skip(previous)), true));
            var material = PlacePictures(left, true);

            foreach (var q in group.Questions)
            {
                ct.ThrowIfCancellationRequested();
                // 没有共用材料的题目把题干放在左侧，避免浪费投影面积。
                var standalone = material.Length == 0;
                var body = standalone ? Blocks([q.Stem], true, q.Images) : material;
                var right = Blocks(standalone ? q.Options : [q.Stem, ..q.Options], false, standalone ? [] : q.Images);
                var answers = Blocks([q.Answer, q.Analysis, q.Guide], false, q.AnswerImages);
                result.Add(new(longTitle ? shortTitle.TrimEnd() + "…" : title, groupNumber, q.Number,
                    body.Length == 0 ? [new(["见右侧题目"])] : body,
                    right.Length == 0 ? [new(["请结合题干作答。"])] : right, answers));
            }
        }
        if (result.Count == 0)
            throw new InvalidDataException("未找到可排版的题目。请检查备课资料中的 Word 是否有独立的题号和题干。");
        return result;
    }

    public static List<Page> Plan(List<Question> questions)
    {
        var pages = new List<Page>();
        for (int i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            foreach (int part in Enumerable.Range(0, q.Left.Length).OrderByDescending(p => p == q.FirstPart))
            {
                for (int d = 0; d < q.Right.Length; d++)
                    pages.Add(new(i, part, false, d));
                for (int d = 0; d < q.Answers.Length; d++)
                    pages.Add(new(i, part, true, d));
            }
        }
        return pages;
    }

    private static Panel[] Blocks(IEnumerable<string> paragraphs, bool left, IEnumerable<string>? images = null)
    {
        var panels = new List<Panel>();
        var lines = new List<string>();
        // 772 px / 28 px 字号与 386 px / 24 px 字号。给替换字体留出边距。
        int limit = left ? 11 : 13;
        void Flush()
        {
            if (lines.Count == 0) return;
            panels.Add(new(lines.ToArray()));
            lines.Clear();
        }
        foreach (var raw in paragraphs)
        {
            foreach (var row in raw.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var indent = left && row.Any(c => c >= '\u4e00' && c <= '\u9fff') ? "　　" : "";
                var wrapped = Wrap(indent + row.Replace("\t", "  "), left ? 26 : 15).ToList();
                if (lines.Count + wrapped.Count > limit && (lines.Count >= limit - 2 || wrapped.Count <= 3))
                    Flush();
                foreach (var line in wrapped)
                {
                    if (lines.Count == limit) Flush();
                    lines.Add(line);
                }
            }
        }
        Flush();
        if (images is not null)
            panels.AddRange(images.Select(file => new Panel([], file)));
        return PlacePictures(panels, left);
    }

    // 短材料或选项下方仍有投影空间时，把紧邻的图放在同一页。
    // 题干较长时保留整幅图的独立翻阅页，避免把图缩成缩略图。
    private static Panel[] PlacePictures(List<Panel> panels, bool left)
    {
        var result = new List<Panel>();
        foreach (var block in panels)
        {
            if (block is { Image: not null, Lines.Length: 0 } && result.Count > 0 &&
                result[^1] is { Image: null } previous && previous.Lines.Length <= (left ? 5 : 6))
                result[^1] = previous with { Image = block.Image };
            else
                result.Add(block);
        }
        return result.ToArray();
    }

    private static bool IsFormulaMark(char c) => c is ReadingRichText.SuperOpen or ReadingRichText.SuperClose
        or ReadingRichText.SubOpen or ReadingRichText.SubClose;

    // 以字素为单位切行，保留英文词边界，避免把句末标点放在行首。
    // 公式上下标标记不占宽度，但一行之内必须成对，不能把标记和它包住的文字拆到两行。
    internal static IEnumerable<string> Wrap(string text, int capacity)
    {
        const string closing = "，。、！？：；）”’》〉】…,.!?;:)]";
        var starts = StringInfo.ParseCombiningCharacters(text);
        for (int start = 0; start < starts.Length;)
        {
            int end = start, word = start;
            double width = 0;
            while (end < starts.Length)
            {
                char c = text[starts[end]];
                if (IsFormulaMark(c))
                {
                    end++;
                    continue;
                }
                double size = c switch
                {
                    ' ' or 'i' or 'l' or '.' or ',' or '!' or '\'' => 0.35,
                    'm' or 'w' or 'M' or 'W' or '@' or '%' => 1.05,
                    >= 'A' and <= 'Z' => 0.80,
                    < '\u007f' => 0.63,
                    _ => 1
                };
                if (width + size > capacity) break;
                width += size;
                end++;
                if (char.IsWhiteSpace(c) || c >= '\u3000' || c == '-') word = end;
            }
            if (end < starts.Length)
            {
                // 编号空格连同两侧下划线作为一个整体换行。
                if (word > start && text.AsSpan(starts[word]).StartsWith("___", StringComparison.Ordinal)
                    && end - word < 9) end = word;
                else if (word > start && char.IsAsciiLetterOrDigit(text[starts[end]]) &&
                    char.IsAsciiLetterOrDigit(text[starts[end - 1]])) end = word;
                // 标点挤到行首时要带上整个英文单词，避免把最后一个字母孤立到下一行。
                if (word > start && word < end && closing.Contains(text[starts[end]]) &&
                    char.IsAsciiLetterOrDigit(text[starts[end - 1]]))
                    end = word;
                while (end > start + 1 && (closing.Contains(text[starts[end]]) ||
                    "（“‘《〈【([".Contains(text[starts[end - 1]]))) end--;
                // 断行落在英文单词开头时，不能把标记留到上一行。
                while (end > start + 1 && text[starts[end - 1]] is ReadingRichText.SuperOpen or ReadingRichText.SubOpen)
                    end--;
            }
            int startChar = starts[start];
            int cut = end < starts.Length ? starts[end] : text.Length;
            cut = AlignFormulaMarkup(text, startChar, cut);
            yield return text[startChar..cut];
            while (start < starts.Length && starts[start] < cut) start++;
            if (cut <= startChar) break;
        }
    }

    /// <summary>把断点挪到公式标记之外：标记和它包住的文字始终留在同一行。</summary>
    private static int AlignFormulaMarkup(string text, int start, int cut)
    {
        if (cut <= start) return start;
        int open = -1;
        int mode = 0; // 1 上标，2 下标
        for (int i = start; i < cut; i++)
        {
            char c = text[i];
            if (c is ReadingRichText.SuperOpen or ReadingRichText.SubOpen)
            {
                open = i;
                mode = c == ReadingRichText.SuperOpen ? 1 : 2;
            }
            else if ((c == ReadingRichText.SuperClose && mode == 1) || (c == ReadingRichText.SubClose && mode == 2))
            {
                mode = 0;
                open = -1;
            }
        }
        if (mode == 0) return cut;
        // 断点恰好落在闭合标记前：把闭合标记一起带上。
        char at = cut < text.Length ? text[cut] : '\0';
        if ((at == ReadingRichText.SuperClose && mode == 1) || (at == ReadingRichText.SubClose && mode == 2))
            return cut + 1;
        // 断点落在上下标内容中间：把整段上下标移到下一行。
        if (open > start) return open;
        // 单个上下标比一整行还长：不拆标记，允许这一行略超宽。
        int close = cut;
        while (close < text.Length)
        {
            char c = text[close++];
            if ((c == ReadingRichText.SuperClose && mode == 1) || (c == ReadingRichText.SubClose && mode == 2))
                return close;
        }
        return text.Length;
    }
}

