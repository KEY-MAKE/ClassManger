using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

/// <summary>全程使用合成的最小 DOCX 和随应用分发的解释器，不调用模型、Office 或系统 Python。</summary>
public sealed class ExamReadingParserTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cm 试卷 ").FullName;
    private readonly Exam2PptService _engine = new();
    private const string OriginalImage = "iVBORw0KGgoAAAANSUhEUgAAABQAAAAMCAIAAADtbgqsAAAAF0lEQVR4nGP8z0A+YKJA76jmUc001gwA/W8BF8qVJrkAAAAASUVORK5CYII=";
    private const string AnswerImage = "iVBORw0KGgoAAAANSUhEUgAAABQAAAAMCAIAAADtbgqsAAAAGUlEQVR4nGNsYGhgIBcwka1zVPOoZpprBgD/SgEY7c2G/wAAAABJRU5ErkJggg==";
    private const string Picture = "<w:r><w:drawing><wp:inline><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed=\"rId9\"/></pic:blipFill></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r>";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task SplitReading_PreservesGroupsImagesAndAnswers_AlsoWorksWithoutKey()
    {
        string exam = Word("老师 原卷", [
            "语文测试", "语 文", "一、现代文阅读", "（一）阅读材料", "第一自然段。", "<图>", "第二自然段。",
            "1. 下列正确的是？", "A. 甲 B. 乙<图>", "C. 丙 D. 丁", "2. 请概括。", "<表格图>",
            "（二）阅读材料", "材料一：甲。", "材料二：乙。", "3、哪一项？（A）春（B）夏",
            "Passage A", "3.14 is a number.\n21. Which one?\nA. White B. Red", "Passage B", "A story.",
            "22. What is it?", "阅读下面的文字，完成第23题。", "晴空。", "第23题：天气如何？"
        ], OriginalImage);
        string answers = Word("老师 答案", [
            "【答案】1. A 2. 描写景物", "【解析】", "【导语】文章导读", "【1题详解】选项符合原文。", "<图>",
            "【2题详解】", "1. 原因甲", "2. 原因乙", "3.【答案】B【解析】见原文。", "21—22 BA", "23. 晴"
        ], AnswerImage);
        var parser = new ExamReadingParser(_engine);
        var papers = await Task.WhenAll(parser.ParseAsync(exam, answers, _root, null, default),
            parser.ParseAsync(exam, "", _root, null, default));

        foreach (var paper in papers)
        {
            Assert.Equal("语文测试", paper.Title);
            Assert.Equal("语文", paper.Subject);
            Assert.Equal(5, paper.Groups.Count);
            var group = paper.Groups[0];
            Assert.Equal(new[] { "第一自然段。", "第二自然段。" }, group.Material);
            Assert.Equal(new[] { 1 }, group.ImageAfter);
            Assert.Equal(new[] { "A. 甲", "B. 乙", "C. 丙", "D. 丁" }, group.Questions[0].Options);
            Assert.Equal(new[] { "材料一：甲。", "材料二：乙。" }, paper.Groups[1].Material);
            Assert.Equal(new[] { "A. 春", "B. 夏" }, paper.Groups[1].Questions[0].Options);
            Assert.Equal("3.14 is a number.", Assert.Single(paper.Groups[2].Material));
            Assert.Equal("A story.", Assert.Single(paper.Groups[3].Material));
            Assert.Equal("晴空。", paper.Groups[4].Material.Last());
            Assert.Equal(new[] { "1", "2", "3", "21", "22", "23" },
                paper.Groups.SelectMany(g => g.Questions).Select(q => q.Number));
            foreach (var path in group.Questions.Select(q => Assert.Single(q.Images)).Append(Assert.Single(group.Images)))
            {
                Assert.True(Path.IsPathFullyQualified(path));
                Assert.Equal(Convert.FromBase64String(OriginalImage), File.ReadAllBytes(path));
            }
        }

        var questions = papers[0].Groups.SelectMany(g => g.Questions).ToList();
        Assert.Equal(new[] { "A", "描写景物", "B", "B", "A", "晴" }, questions.Select(q => q.Answer));
        Assert.Equal("文章导读", questions[1].Guide);
        Assert.Equal("1. 原因甲\n2. 原因乙", questions[1].Analysis);
        Assert.Equal("见原文。", questions[2].Analysis);
        Assert.Equal(Convert.FromBase64String(AnswerImage), File.ReadAllBytes(Assert.Single(questions[0].AnswerImages)));
        Assert.NotEqual(papers[0].Groups[0].Images[0], papers[1].Groups[0].Images[0]);
        Assert.All(papers[1].Groups.SelectMany(g => g.Questions), q =>
        {
            Assert.Empty(q.Answer);
            Assert.Empty(q.Analysis);
            Assert.Empty(q.AnswerImages);
        });
    }

    [Fact]
    public async Task InputValidation_MissingFilesAndCancellation()
    {
        var parser = new ExamReadingParser(_engine);
        string exam = Word("原卷", ["1. 题目"]);
        string missing = Path.Combine(_root, "不存在.docx");
        await Assert.ThrowsAsync<FileNotFoundException>(() => parser.ParseAsync(missing, "", _root, null, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => parser.ParseAsync(exam, missing, _root, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parser.ParseAsync(exam, "", _root, null, new(true)));
        Assert.Throws<FileNotFoundException>(() => ExamClassicInput.Prepare(exam, "", _root, default));
        Assert.Throws<OperationCanceledException>(() => ExamClassicInput.Prepare(exam, exam, _root, new(true)));
    }

    [Fact]
    public void Classic_KeepsSecondPassageOutOfThePreviousQuestion()
    {
        string exam = Word("原卷", ["Passage A", "A story.", "1. Who is it?", "A. Lily", "B. Fred",
            "阅读下面的材料，回答问题。", "另一段原文。", "2. 作答。"]);
        string answer = Word("答案", ["【答案】1. A 2. 丁"]);
        var input = ExamClassicInput.Prepare(exam, answer, _root, default);
        using var zip = ZipFile.OpenRead(input.Exam);
        using var xml = zip.GetEntry("word/document.xml")!.Open();
        var body = XDocument.Load(xml).Root!.Value;
        Assert.Contains("B. Fred（二）阅读材料阅读下面的材料", body);
    }

    [Fact]
    public async Task Classic_InputWithoutSectionsOrConsecutiveNumbers_RoundTripsThroughBundledParser()
    {
        string exam = Word("原卷", ["Passage A", "The sky is blue.", "21. What colour?", "<图>", "22. Why?", "25. When?"], OriginalImage);
        string answers = Word("答案", ["参考答案", "21. B", "22. A", "<图>"], AnswerImage);
        byte[] oldExam = File.ReadAllBytes(exam), oldAnswers = File.ReadAllBytes(answers);
        var prepared = ExamClassicInput.Prepare(exam, answers, _root, default);
        Assert.Equal(oldExam, File.ReadAllBytes(exam));
        Assert.Equal(oldAnswers, File.ReadAllBytes(answers));

        Assert.True(await _engine.EnsureEngineAsync(null, default), _engine.LastEngineError);
        const string script = """
            import sys
            from pathlib import Path
            sys.path.insert(0, str(Path(sys.executable).resolve().parents[1]))
            from exam2ppt.pipeline import parse_pair
            from PIL import Image
            paper, bank, error = parse_pair(*sys.argv[1:], trust_roles=True)
            assert not error, error
            qs = paper.all_questions()
            assert [q.number for q in qs] == [21, 22, 25], qs
            assert [q.answer for q in qs] == ['B', 'A', ''], bank
            assert 'The sky is blue.' in paper.sections[0].groups[0].material
            assert Image.open(qs[0].images[0]).getpixel((0,0)) == (255,0,0)
            """;
        var start = new ProcessStartInfo(Path.Combine(_engine.EngineRoot, "runtime", "python.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-B", "-X", "utf8", "-c", script, prepared.Exam, prepared.Answer }
        };
        start.Environment["TEMP"] = start.Environment["TMP"] = _root;
        using var child = Process.Start(start)!;
        string error = await child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.True(child.ExitCode == 0, error);
    }

    [Theory]
    [InlineData("一、现代文阅读")]
    [InlineData("（一）阅读材料")]
    public void Classic_LeavesStandardInputUnchanged(string heading)
    {
        string exam = Word("原卷", ["试卷", "语文", heading, "材料。", "21. 题目", "<图>"], OriginalImage);
        string answers = Word("答案", ["【答案】21. C", "【21题详解】原文证据。"]);
        var prepared = ExamClassicInput.Prepare(exam, answers, _root, default);
        Assert.Equal(File.ReadAllBytes(exam), File.ReadAllBytes(prepared.Exam));
        Assert.Equal(File.ReadAllBytes(answers), File.ReadAllBytes(prepared.Answer));
    }

    [Fact]
    public async Task PdfStyle_ChineseQuestionNumbersAndAnswerGrid_StayAligned()
    {
        string exam = Word("扫描原卷", ["第一题：如图。", "<图>", "2. 选择", "第三题：请作答。"], OriginalImage);
        string answers = Word("扫描答案", ["<图>", "题号", "1", "2", "3", "答案", "A", "D", "B"], AnswerImage);
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam, answers, _root, null, default);
        var questions = Assert.Single(paper.Groups).Questions;
        Assert.Equal(new[] { "1", "2", "3" }, questions.Select(q => q.Number));
        Assert.Equal(new[] { "A", "D", "B" }, questions.Select(q => q.Answer));
        Assert.Single(questions[0].Images);
        Assert.Empty(questions[1].Images);
        var classic = ExamClassicInput.Prepare(exam, answers, _root, default);
        Assert.Equal(new[] { "一、试题", "1. 如图。", "2. 选择", "3. 请作答。" }, Paragraphs(classic.Exam));
        Assert.Equal("【答案】1. A 2. D 3. B", Assert.Single(Paragraphs(classic.Answer)));
        Assert.Equal("第一题：如图。", Paragraphs(exam)[0]);

        static string[] Paragraphs(string path)
        {
            using var zip = ZipFile.OpenRead(path);
            using var xml = zip.GetEntry("word/document.xml")!.Open();
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            return XDocument.Load(xml).Descendants(w + "t").Select(t => t.Value).Where(t => t != "").ToArray();
        }
    }

    [Fact]
    public async Task SchoolPaper_LeadingYearAndFullAnnotatedCopy_OnlyUseTheAnswerSections()
    {
        string exam = Word("政治原卷", ["一、单选题", "1．请选择？", "A. 甲 B. 乙", "2．2022年发生了什么？", "A. 春 B. 夏"]);
        string key = Word("解析版", ["一、单选题", "1．请选择？", "A. 甲 B. 乙", "【答案】B", "【解析】乙符合。",
            "2．2022年发生了什么？", "A. 春 B. 夏", "【答案】A【解析】春符合。"]);
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam, key, _root, null, default);
        var qs = Assert.Single(paper.Groups).Questions;
        Assert.Equal(new[] { "1", "2" }, qs.Select(q => q.Number));
        Assert.StartsWith("2022年", qs[1].Stem);
        Assert.Equal(new[] { "B", "A" }, qs.Select(q => q.Answer));
        Assert.Equal(new[] { "乙符合。", "春符合。" }, qs.Select(q => q.Analysis));
    }

    [Fact]
    public async Task English_SharedOptionsNumberedBlanksAndEssays_AreIndependentOfFullExamNumbering()
    {
        string exam = Word("英语原卷", ["七选五", "First ___1___ then ___2___.", "A. One B. Two C. Three",
            "D. Four E. Five F. Six G. Seven", "完形填空", "We ___3___ home.",
            "3. A. go B. goes C. going D. gone", "语法填空", "He ___4___ (walk) home.", "读后续写", "Continue this story."]);
        string key = Word("英语参考答案", ["1—3 DCA", "4. walks（一般现在时）", "读后续写", "参考范文", "It was a sunny day."]);
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam, key, _root, null, default);
        Assert.Equal(new[] { "七选五", "完形填空", "语法填空", "读后续写" }, paper.Groups.Select(g => g.Kind));
        var qs = paper.Groups.SelectMany(g => g.Questions).ToList();
        Assert.Equal(new[] { 7, 7, 4, 0, 0 }, qs.Select(q => q.Options.Count));
        Assert.Equal(new[] { "D", "C", "A", "walks", "It was a sunny day." }, qs.Select(q => q.Answer));
        Assert.Contains("一般现在时", qs[3].Analysis);
        Assert.Contains(paper.Groups[2].Material, t => t.Contains("___4___"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task English_PartAndSectionHeadings_WorkWithMissingOrPartialAnswers(bool partialKey)
    {
        var exam = Word("英语分节", ["第二部分 阅读理解（共两节）", "第一节", "Passage A",
            "This is a short reading passage.", "21. What is this?", "A. A passage B. A song C. A film D. A map",
            "第二节（共5小题）", "根据短文内容，从短文后的选项中选出能填入空白处的最佳选项。",
            "We start ___36___ and continue ___37___.", "A. One B. Two C. Three D. Four E. Five F. Six G. Seven",
            "第三部分 语言运用（共两节）", "第一节（共15小题）", "Read this story ___41___ carefully.",
            "41. A. go B. goes C. going D. gone", "第二节（共10小题）",
            "阅读下面短文，在空白处填入1个适当的单词或括号内单词的正确形式。",
            "He ___56___ (walk) here. She ___57___ (sing)."]);
        var key = partialKey ? Word("部分答案", ["21. A"]) : "";
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam, key, _root, null, default);
        Assert.Equal(new[] { "", "七选五", "完形填空", "语法填空" }, paper.Groups.Select(g => g.Kind));
        Assert.Equal(new[] { "21", "36", "37", "41", "56", "57" }, paper.Groups.SelectMany(g => g.Questions).Select(q => q.Number));
        Assert.Equal("语言运用 · 第一节", paper.Groups[2].Section);
        Assert.Equal("语言运用 · 第二节", paper.Groups[3].Section);
        Assert.All(paper.Groups[1].Questions, q => Assert.Equal(7, q.Options.Count));
        Assert.Contains("___56___", string.Join(" ",paper.Groups[3].Material));
    }

    [Fact]
    public async Task English_GrammarParenthesizedBlanksAndVariablePartNumbers_AreNotLost()
    {
        var exam = Word("英语语篇", ["第二部分 语言知识运用（共两节）", "第一节 完形填空",
            "This is ___11___ a story.", "11. A. one B. two C. three D. four", "第二节",
            "阅读下面短文，在空白处填入1个适当的单词或括号内单词的正确形式。",
            "He 26. (walk) home. She （27） (sing). The year is 2026."]);
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam, "", _root, null, default);
        Assert.Equal(new[] { "完形填空", "语法填空" }, paper.Groups.Select(g=>g.Kind));
        Assert.Equal(new[] { "11", "26", "27" }, paper.Groups.SelectMany(g=>g.Questions).Select(q=>q.Number));
        Assert.Contains("2026", string.Join(" ",paper.Groups[1].Material));
    }

    [Fact]
    public async Task English_ScanLostUnderlinesAndGluedNumbers_AreRecoveredFromLocalSequence()
    {
        var exam = Word("扫描英语", ["第二部分 阅读理解", "第二节", "根据短文内容，从短文后的选项中选出正确句子。",
            "We start 36_ here and _37_ there. Then 38- we continue _39 and finish 40_ now.",
            "A. One B. Two C. Three D. Four E. Five F. Six G. Seven",
            "第三部分 语言运用", "第一节", "It was ___41___ then a42_ day.",
            "41. A. one B. two C. three D. four", "42. A. one B. two C. three D. four",
            "第二节", "The song _56 (show) the ___57___ (mirror). It ___58___ he___59___ and we 60 (sing)."]);
        var paper = await new ExamReadingParser(_engine).ParseAsync(exam,"",_root,null,default);
        Assert.Equal(new[] {"七选五","完形填空","语法填空"},paper.Groups.Select(g=>g.Kind));
        Assert.Equal(new[]{"36","37","38","39","40","41","42","56","57","58","59","60"},
            paper.Groups.SelectMany(g=>g.Questions).Select(q=>q.Number));
        Assert.Contains("___42___",string.Join(" ",paper.Groups[1].Material));
        Assert.Contains("___59___",string.Join(" ",paper.Groups[2].Material));
    }

    [Fact]
    public async Task ClassicReview_UsesTheSamePreparedInputAndParserAsClassicRendering()
    {
        string exam=Word("经典原卷",["一、现代文阅读","（一）阅读材料","A simple story.","21. Which?","A. One B. Two"]);
        string answer=Word("经典答案",["【答案】21. B"]);
        var paper=await new ExamReadingParser(_engine).ParseAsync(exam,answer,_root,null,default,classic:true);
        var q=Assert.Single(Assert.Single(paper.Groups).Questions);
        Assert.Equal("21",q.Number);
        Assert.Equal("B",q.Answer);
        Assert.Equal(2,q.Options.Count);
        Assert.Contains("A simple story.",Assert.Single(paper.Groups).Material);
    }

    [Fact]
    public async Task PublisherAnswer_SeparatesReferenceAndAnalysis_AndKeepsRubricWithEssay()
    {
        string exam=Word("原卷教辅",["注意事项：","请粘贴条形码。","一、阅读","阅读下面的文字，完成1～2题。",
            "材料一：","这是一段材料。","1. 选择正确选项。","A. 甲 B. 乙 C. 丙 D. 丁",
            "语文第2页(共8页)","2. 简答。","三、写作","23. 阅读材料并作文。"]);
        string key=Word("教辅答案",["1.答案D","命题透析本题考查理解。","思路点拨丁正确。",
            "2.命题透析本题考查概括。","答案两点原因。","23.写作提示注意结合材料。","评分细则",
            "高考作文等级评分标准","1.缺标题扣两分。","2.字数不足扣分。"]);
        var paper=await new ExamReadingParser(_engine).ParseAsync(exam,key,_root,null,default);
        var qs=paper.Groups.SelectMany(g=>g.Questions).ToArray();
        Assert.Equal("D",qs[0].Answer);
        Assert.Contains("思路点拨丁正确",qs[0].Analysis);
        Assert.DoesNotContain("缺标题",qs[0].Answer+qs[0].Analysis);
        Assert.Equal("两点原因。",qs[1].Answer);
        Assert.Contains("1.缺标题",qs[2].Analysis);
        Assert.DoesNotContain(paper.Groups.SelectMany(g=>g.Material),m=>m.Contains("条形码"));
        Assert.DoesNotContain("语文第2页",qs[0].Stem+string.Join("",qs[0].Options));
    }

    private string Word(string name, string[] lines, string? png = null)
    {
        string target = Path.Combine(_root, name + ".docx");
        using var zip = ZipFile.Open(target, ZipArchiveMode.Create);
        void Write(string path, string contents)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open());
            writer.Write(contents);
        }
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string rels = "http://schemas.openxmlformats.org/package/2006/relationships";
        Write("[Content_Types].xml", """
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="png" ContentType="image/png"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);
        Write("_rels/.rels", $"""<Relationships xmlns="{rels}"><Relationship Id="rId1" Type="{office}/officeDocument" Target="word/document.xml"/></Relationships>""");
        string body = string.Concat(lines.Select(t => t == "<表格图>" ?
            $"<w:tbl><w:tr><w:tc><w:p>{Picture}</w:p></w:tc></w:tr></w:tbl>" :
            "<w:p><w:r><w:t>" + new XText(t.Replace("<图>", "")).ToString().Replace("\n", "</w:t><w:br/><w:t>")
            + "</w:t></w:r>" + (t.Contains("<图>") ? Picture : "") + "</w:p>"));
        Write("word/document.xml", $"""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="{office}"
              xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
              xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"
              xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing">
              <w:body>{body}<w:sectPr/></w:body>
            </w:document>
            """);
        if (png != null)
        {
            Write("word/_rels/document.xml.rels", $"""<Relationships xmlns="{rels}"><Relationship Id="rId9" Type="{office}/image" Target="media/image1.png"/></Relationships>""");
            using var file = zip.CreateEntry("word/media/image1.png").Open();
            file.Write(Convert.FromBase64String(png));
        }
        return target;
    }
}
