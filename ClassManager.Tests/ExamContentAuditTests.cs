using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ExamContentAuditTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cm-content-audit-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void ExplicitQuestionRange_FindsLostShortAnswerWithoutQuestionMark()
    {
        var issues = Check(["阅读下面的文字，完成1～3题。", "1. 选择。", "2. 分析原因。", "3. 概括观点。"], Paper(Q("1"), Q("3")));
        Assert.Contains(issues, i => i.Code == "missing_question" && i.IsError && i.Message.EndsWith("2"));
    }

    [Fact]
    public void SourceBlanks_AreCheckedWithoutAssumingAnyFixedExamNumbers()
    {
        var issues = Check(["语法填空", "He ___126___ (walk), and she ___127___ (sing)."], Paper(Q("126")));
        Assert.Contains(issues, i => i.Code == "missing_question" && i.Message.EndsWith("127"));
    }

    [Fact]
    public void InlineSourceOptions_MissingLetterStopsExport()
    {
        var issues = Check(["1. 请选择正确选项。", "A. 甲 B. 乙 C. 丙 D. 丁"], Paper(Q("1", "A. 甲", "B. 乙", "D. 丁")));
        Assert.Contains(issues, i => i.Code == "missing_option" && i.IsError && i.Message.EndsWith("C"));
    }

    [Fact]
    public void TwoOrThreeOptionQuestions_AreNotForcedToHaveFourOptions()
    {
        Assert.DoesNotContain(Check(["8. 请选择？", "A. 甲 B. 乙"], Paper(Q("8", "A. 甲", "B. 乙"))), i => i.IsError);
    }

    [Fact]
    public void CompleteGrammarAndSharedChoiceGroups_DoNotRequireAnswers()
    {
        var paper = new ReadingPaper("英语", "英语", [
            new("七选五", ["We ___11___ start."], [], [Q("11", "A. First", "B. Then")]) { Kind = "七选五" },
            new("语法填空", ["He ___12___ (walk)."], [], [Q("12")]) { Kind = "语法填空" }
        ]);
        Assert.Empty(Check(["七选五", "We ___11___ start.", "A. First B. Then", "语法填空", "He ___12___ (walk)."], paper));
    }

    [Fact]
    public void NumberedPromptsInsideMaterialTables_AreNotExamQuestionNumbers()
    {
        string exam = Word(["21. 分析这份起诉状。"], ["1. 是否立案？", "2. 诉讼请求？"]);
        Assert.DoesNotContain(ExamContentAudit.Inspect(exam, Paper(Q("21"))), i => i.IsError);
    }

    [Fact]
    public void DuplicateNumbers_AreReportedWithoutGuessingAnswerBindings()
    {
        Assert.Contains(Check(["1. 分析原因。"], Paper(Q("1"), Q("1"))), i => i.Code == "duplicate_number" && !i.IsError);
    }

    [Fact]
    public async Task LocalAudit_AlwaysWritesEvidenceBeforeRejectingAnIncompletePaper()
    {
        string exam = Word(["阅读材料，完成1—2题。"]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ExamContentAudit.VerifyAsync(exam, Paper(Q("1")), _root, null, default));
        string report = Assert.Single(Directory.GetFiles(_root, "本地内容检查-*.txt"));
        Assert.Contains("missing_question", File.ReadAllText(report));
    }

    [Fact]
    public void MissingLongMaterial_ProducesAnExplicitWarning()
    {
        string material = "这是一段应当在输出课件中完整保留的较长阅读材料，用于验证任何意外丢失都能被本地算法记录和提示。";
        Assert.Contains(Check([material, "1. 概括。"], Paper(Q("1"))), i => i.Code == "text_difference" && !i.IsError);
    }

    [Fact]
    public void DecimalDataRows_AreNotTreatedAsQuestionZero()
    {
        // 化学平衡数据表：0.00 后面紧跟选项行 —— 不能把它当成「第 0 题」漏题
        var rows = new[] { "15. 恒容密闭容器中浓度变化如图。", "0.32", "0.00", "A. x点时A为1.21mol", "B. x点时速率相等", "16. 下一题。" };
        var issues = Check(rows, Paper(Q("15", "A. x点时A为1.21mol", "B. x点时速率相等"), Q("16")));
        Assert.DoesNotContain(issues, i => i.Code == "missing_question");
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    [Fact]
    public void AdministrativeInstructions_DoNotBecomeMissingQuestions()
    {
        Assert.DoesNotContain(Check(["1. 答卷前，请填写姓名？", "21. 概括。"], Paper(Q("21"))), i => i.IsError);
    }

    private IReadOnlyList<ExamContentIssue> Check(string[] rows, ReadingPaper paper) => ExamContentAudit.Inspect(Word(rows), paper);
    private static ReadingQuestion Q(string number, params string[] options) => new(number, "题干", options.ToList(), [], "", "", "");
    private static ReadingPaper Paper(params ReadingQuestion[] questions) => new("测试", "通用", [new("阅读", [], [], questions.ToList())]);
    private string Word(string[] rows, string[]? tableRows = null)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".docx");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open());
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XElement P(string text) => new(w + "p", new XElement(w + "r", new XElement(w + "t", text)));
        writer.Write(new XDocument(new XElement(w + "document", new XElement(w + "body", rows.Select(P),
            tableRows == null ? null : new XElement(w + "tbl", tableRows.Select(t => new XElement(w + "tr", new XElement(w + "tc", P(t)))))))).ToString());
        return path;
    }
}
