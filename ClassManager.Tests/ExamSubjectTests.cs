using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using ClassManager.App.Models;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ExamSubjectTests
{
    [Fact]
    public void Specifications_select_only_the_requested_subject_and_document_kind()
    {
        Assert.Equal("通用", ExamSubjectCatalog.Names[0]);
        foreach (string subject in ExamSubjectCatalog.Names)
        {
            string paper = ExamSubjectCatalog.ReadSpec(subject, false);
            string answer = ExamSubjectCatalog.ReadSpec(subject, true);
            Assert.Contains("## 原卷 · " + subject, paper);
            Assert.DoesNotContain("## 答案", paper);
            Assert.Contains("## 答案 · " + subject, answer);
            Assert.DoesNotContain("## 原卷", answer);
            Assert.DoesNotContain("passage", answer);
            Assert.True(paper.Length < 1000 && answer.Length < 1000);
        }

        Assert.Contains("Passage A", ExamSubjectCatalog.ReadSpec("英语", false));
        Assert.DoesNotContain("Passage A", ExamSubjectCatalog.ReadSpec("物理", false));
        Assert.Equal(ExamSubjectCatalog.ReadSpec("通用", false), ExamSubjectCatalog.ReadSpec("其他", false));
    }

    [Fact]
    public async Task Only_recognized_labels_from_the_current_batch_are_used_in_original_order()
    {
        var chat = new FakeChat("""
            ```json
            [[93,"option","c"],[8,"section","一"],[99,"answer","2"],[19,"passage",""],[20,"question",1],
             [21,"option","A"],[21,"option","B"],[22,"question","8"],[55,"unknown","1"],[73,"question","9"],
             [56,"option","A. 捏造的正文"],[1000,"question",3]]
            ```
            """);
        ExamSubjectParagraph[] rows =
        [
            new(8, "第一部分 阅读理解", false), new(19, "Passage A", false), new(20, "第1题：看图", true),
            new(21, "A. 重复标记", false), new(22, "2. 明确的题号", false), new(55, "正文", false),
            new(56, "填空", false), new(73, "", true), new(93, "（C）第三个", false), new(99, "分析", false),
        ];
        var tags = await new ExamSubjectOrganizer(chat).OrganizeAsync(rows, "英语", false, null, default);
        Assert.Equal(rows.Select(r => r.Id), tags.Select(t => t.Id));
        Assert.Equal(["section", "passage", "question", "keep", "keep", "keep", "keep", "keep", "option", "keep"],
            tags.Select(t => t.Role).ToArray());
        Assert.Equal("1", tags[0].Marker);
        Assert.Equal("C", tags[8].Marker);
        var request = Assert.Single(chat.Requests);
        Assert.Contains("## 原卷 · 英语", request);
        Assert.Contains("[20,\"第1题：看图\",true]", request);
        Assert.DoesNotContain("[73,", request);
    }

    [Fact]
    public async Task Very_long_papers_keep_the_last_question_and_never_send_whole_long_passages()
    {
        var chat = new FakeChat("""[[241,"question","42"],[1,"passage",""]]""");
        var rows = Enumerable.Range(1, 240).Select(i => new ExamSubjectParagraph(i, new string('文', 350), false))
            .Append(new(241, "42、末尾试题", false)).ToArray();
        var tags = await new ExamSubjectOrganizer(chat).OrganizeAsync(rows, "语文", false, null, default);
        Assert.True(chat.Requests.Count >= 3);
        Assert.Contains("末尾试题", chat.Requests.Last());
        Assert.All(chat.Requests, request => Assert.DoesNotContain(new string('文', 350), request));
        Assert.Equal("passage", tags[0].Role);
        Assert.Equal("question", tags[^1].Role);
        Assert.Equal(new string('文', 350), ExamSubjectOrganizer.FormatParagraph(rows[0], tags[0]));
    }

    [Fact]
    public async Task Images_only_or_pre_cancelled_documents_make_no_requests()
    {
        var chat = new FakeChat("[]");
        var organizer = new ExamSubjectOrganizer(chat);
        var tags = await organizer.OrganizeAsync([new(1, "", true)], "物理", false, null, default);
        Assert.Equal("keep", Assert.Single(tags).Role);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            organizer.OrganizeAsync([new(2, "题目", false)], "物理", false, null, new CancellationToken(true)));
        Assert.Empty(chat.Requests);
    }

    [Theory]
    [InlineData("第一部分 现代文阅读", "section", "1", "一、现代文阅读")]
    [InlineData("Ⅲ. 完形填空", "section", "3", "三、完形填空")]
    [InlineData("第四题：看图回答", "question", "4", "4. 看图回答")]
    [InlineData("选择题", "section", "十一", "十一、选择题")]
    [InlineData("１２．看图回答  ", "question", "12", "12. 看图回答  ")]
    [InlineData("１２  看图回答", "question", "12", "12. 看图回答")]
    [InlineData("1:2 与 3:6", "question", "1", "1:2 与 3:6")]
    [InlineData("2 + 3 是几", "question", "2", "2 + 3 是几")]
    [InlineData("１、【答案】B   2. C", "answer", "1", "【答案】1. B   2. C")]
    [InlineData("【答案】３．B", "answer", "3", "【答案】3. B")]
    [InlineData("3. 解析：原文中", "explanation", "3", "【3题详解】原文中")]
    [InlineData("【4题详解】原文中", "explanation", "3", "【4题详解】原文中")]
    [InlineData("（Ａ）蓝色", "option", "A", "A. 蓝色")]
    [InlineData("b。绿色", "option", "B", "B. 绿色")]
    [InlineData("Ｂ 绿色", "option", "B", "B. 绿色")]
    [InlineData("B", "option", "B", "B")]
    [InlineData("B. 蓝色", "option", "A", "B. 蓝色")]
    [InlineData("3.14 是近似值", "question", "3", "3.14 是近似值")]
    [InlineData("（1）推导", "question", "2", "（1）推导")]
    [InlineData("题目原文", "question", "999", "题目原文")]
    [InlineData("2026 年", "question", "1", "2026 年")]
    [InlineData("保留原文", "passage", "", "保留原文")]
    public void Formatter_changes_only_safe_prefixes(string source, string role, string marker, string expected)
    {
        Assert.Equal(expected, ExamSubjectOrganizer.FormatParagraph(new(1, source, false), new(1, role, marker)));
        Assert.Equal(source, ExamSubjectOrganizer.FormatParagraph(new(1, source, false), new(2, role, marker)));
        Assert.Equal(source, ExamSubjectOrganizer.FormatParagraph(new(1, source, true), new(1, "body", "")));
    }

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private static XElement Run(string text) => new(W + "r", new XElement(W + "t", text));
    private static XElement Paragraph(string text) => new(W + "p", Run(text));
    private static string TextOf(XElement p) => string.Concat(p.Descendants(W + "t").Select(t => t.Value));

    [Fact]
    public async Task Word_copy_keeps_images_equations_tables_and_runs_and_numbers_each_group_once()
    {
        var table = new XElement(W + "tbl", new XElement(W + "tr", new XElement(W + "tc", Paragraph("表格原文"))));
        var drawing = new XElement(W + "drawing", new XElement("image", new XAttribute("id", "rId1")));
        var formula = new XElement(M + "oMath", new XElement(M + "r", new XElement(M + "t", "x+y")));
        var styled = Run("下列说法正确的是");
        styled.AddFirst(new XElement(W + "rPr", new XElement(W + "b")));
        using var sample = new DocumentSample(
            Paragraph("一、现代文阅读"), Paragraph("（一）第一篇"), Paragraph("正文"),
            new XElement(W + "p", Run("第"), Run("1题："), styled, formula, new XElement(W + "r", drawing)),
            Paragraph("Passage B"), Paragraph("2. 另一题"), table,
            Paragraph("二、文言文"), Paragraph("第三篇正文"), new XElement(W + "p", new XElement(W + "r", drawing)));
        var original = File.ReadAllBytes(sample.Source);
        var chat = new FakeChat("""
            [[3,"passage",""],[4,"question","1"],[5,"passage",""],[8,"passage",""],[9,"question","3"]]
            """);

        await new ExamWordNormalizer(chat).NormalizeAsync(sample.Source, sample.Target, "语文", false, null, default);

        Assert.Equal(original, File.ReadAllBytes(sample.Source));
        Assert.DoesNotContain("表格原文", Assert.Single(chat.Requests));
        using var zip = ZipFile.OpenRead(sample.Target);
        using var xml = zip.GetEntry("word/document.xml")!.Open();
        var body = XDocument.Load(xml).Root!.Element(W + "body")!;
        Assert.Equal(["一、现代文阅读", "（一）第一篇", "正文", "1. 下列说法正确的是", "（二）阅读材料",
            "Passage B", "2. 另一题", "二、文言文", "（一）阅读材料", "第三篇正文", ""],
            body.Elements(W + "p").Select(TextOf).ToArray());
        Assert.Equal(2, body.Descendants(W + "drawing").Count());
        Assert.Equal("x+y", body.Descendants(M + "t").Single().Value);
        Assert.Equal("表格原文", TextOf(body.Element(W + "tbl")!));
        Assert.Contains(body.Descendants(W + "r"), r => r.Element(W + "rPr")?.Element(W + "b") != null
            && TextOf(r) == "下列说法正确的是");
        using var image = zip.GetEntry("word/media/image1.png")!.Open();
        Assert.Equal(137, image.ReadByte());
        using var rels = new StreamReader(zip.GetEntry("word/_rels/document.xml.rels")!.Open());
        Assert.Contains("rId1", rels.ReadToEnd());
    }

    [Fact]
    public async Task Only_simple_paragraphs_split_consecutive_options_and_explicit_line_breaks()
    {
        var p = Paragraph("1. 请选择 A. 红   B. 蓝");
        p.Element(W + "r")!.Add(new XElement(W + "br"), new XElement(W + "t", "2. 判断"));
        using var sample = new DocumentSample(p, Paragraph("A. 开头 C. 非连续"), Paragraph("Mr. A. B. Brown"));
        var chat = new FakeChat("[]");
        await new ExamWordNormalizer(chat).NormalizeAsync(sample.Source, sample.Target, "通用", false, null, default);
        using var zip = ZipFile.OpenRead(sample.Target);
        using var xml = zip.GetEntry("word/document.xml")!.Open();
        var doc = XDocument.Load(xml);
        Assert.Equal(["1. 请选择", "A. 红", "B. 蓝", "2. 判断", "A. 开头 C. 非连续", "Mr. A. B. Brown"],
            doc.Descendants(W + "p").Select(p => TextOf(p).Trim()).ToArray());
    }

    [Fact]
    public async Task Answer_layout_accepts_only_answer_labels_and_keeps_the_original_explanation()
    {
        using var sample = new DocumentSample(Paragraph("参考答案"), Paragraph("1、答案：C"), Paragraph("1．解析：见原文。"),
            Paragraph("另一段原文"));
        using var heldOpen = new FileStream(sample.Source, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var chat = new FakeChat("""
            [[1,"passage",""],[2,"answer","1"],[3,"explanation","1"],[4,"question","2"]]
            """);
        await new ExamWordNormalizer(chat).NormalizeAsync(sample.Source, sample.Target, "英语", true, null, default);
        using var zip = ZipFile.OpenRead(sample.Target);
        using var xml = zip.GetEntry("word/document.xml")!.Open();
        var doc = XDocument.Load(xml);
        Assert.Equal(["参考答案", "【答案】1. C", "【1题详解】见原文。", "另一段原文"],
            doc.Descendants(W + "p").Select(TextOf).ToArray());
    }

    [Fact]
    public async Task Truncated_structural_output_cannot_publish_a_partial_document()
    {
        using var sample = new DocumentSample(Paragraph("1. A"));
        var chat = new FakeChat("""[[1,"answer","1"]]""", "length");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ExamWordNormalizer(chat)
            .NormalizeAsync(sample.Source, sample.Target, "英语", true, null, default));
        Assert.False(File.Exists(sample.Target));
        Assert.Single(Directory.EnumerateFiles(sample.Folder));
    }

    [Fact]
    public async Task Failed_responses_are_atomic_and_existing_outputs_are_never_replaced()
    {
        using var sample = new DocumentSample(Paragraph("1. A"));
        var chat = new FakeChat("无效响应");
        var service = new ExamWordNormalizer(chat);
        Task Run() => service.NormalizeAsync(sample.Source, sample.Target, "语文", true, null, default);
        await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.False(File.Exists(sample.Target));
        Assert.Single(Directory.EnumerateFiles(sample.Folder));
        Assert.Contains("## 答案 · 语文", Assert.Single(chat.Requests));
        File.WriteAllText(sample.Target, "保留");
        await Assert.ThrowsAsync<IOException>(Run);
        Assert.Equal("保留", File.ReadAllText(sample.Target));
        Assert.Single(chat.Requests);
    }

    [Fact]
    public async Task Review_reuses_saved_teacher_changes_and_only_sends_a_new_subject_once()
    {
        using var paper = new DocumentSample(Paragraph("第1题：请选择"));
        using var answer = new DocumentSample(Paragraph("1. A"));
        var chat = new FakeChat("[]");
        var preparation = new ExamPreparation(() => chat);
        Task<(string Exam, string Answer)> Prepare(string subject, bool ai = true) => preparation.PrepareAsync(
            paper.Source, answer.Source, Path.Combine(paper.Folder, "课件.pptx"), subject, ai, null, default);
        var local = await Prepare("语文", false);
        Assert.Empty(chat.Requests);
        var first = await Prepare("语文");
        Assert.Equal(2, chat.Requests.Count);
        using (var zip = ZipFile.Open(first.Exam, ZipArchiveMode.Update))
            zip.CreateEntry("teacher-correction");
        Assert.Equal(first, await Prepare("语文"));
        Assert.Equal(2, chat.Requests.Count);
        using (var zip = ZipFile.OpenRead(first.Exam))
            Assert.NotNull(zip.GetEntry("teacher-correction"));
        var other = await Prepare("英语");
        Assert.NotEqual(first, other);
        Assert.Equal(4, chat.Requests.Count);
        Assert.Equal(local, await Prepare("通用", false));
        Assert.Equal(4, chat.Requests.Count);
        Assert.Equal(File.ReadAllBytes(paper.Source), File.ReadAllBytes(local.Exam));
        Assert.Equal(File.ReadAllBytes(answer.Source), File.ReadAllBytes(local.Answer));
    }

    private sealed class DocumentSample : IDisposable
    {
        public string Folder { get; } = Directory.CreateTempSubdirectory("cm-subject-").FullName;
        public string Source => Path.Combine(Folder, "source.docx");
        public string Target => Path.Combine(Folder, "copy.docx");

        public DocumentSample(params XElement[] paragraphs)
        {
            using var zip = ZipFile.Open(Source, ZipArchiveMode.Create);
            using (var xml = zip.CreateEntry("word/document.xml").Open())
                new XDocument(new XElement(W + "document", new XElement(W + "body", paragraphs))).Save(xml);
            using (var image = zip.CreateEntry("word/media/image1.png").Open())
                image.Write([137, 80, 78, 71]);
            using var rels = new StreamWriter(zip.CreateEntry("word/_rels/document.xml.rels").Open());
            rels.Write("<Relationships><Relationship Id=\"rId1\" Target=\"media/image1.png\"/></Relationships>");
        }

        public void Dispose() => Directory.Delete(Folder, true);
    }

    private sealed class FakeChat(string response, string finishReason = "stop") : IAiChatService
    {
        public List<string> Requests { get; } = [];
        public string ModelName => "offline";
        public string ActiveKeyLabel => "offline";
        public string LastUsedModel => "offline";
        public string PrimaryModel => "offline";
        public IReadOnlyList<AiModelOption> AvailableModels => [];
        public string PreferredModel { get; set; } = "";
        public AiUsageTotals SessionUsage { get; } = new();

        public Task<AiTurnResult> CompleteAsync(IReadOnlyList<AiMessage> history, IReadOnlyList<AiToolSpec> tools,
            IProgress<AiStreamUpdate>? stream, CancellationToken ct)
        {
            Assert.Empty(tools);
            Assert.Equal(["system", "user"], history.Select(m => m.Role).ToArray());
            Requests.Add(history[1].Content);
            return Task.FromResult(new AiTurnResult { Ok = true, Content = response, FinishReason = finishReason });
        }
    }
}
