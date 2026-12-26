using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ExamReadingWriterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cm-presentation-").FullName;
    private string Deck => Path.Combine(_root, "测试课件.pptx");
    private string Web => ExamReadingWriter.ScrollPath(Deck);
    public void Dispose() => Directory.Delete(_root, true);
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static XElement Read(ZipArchive zip, string path)
    {
        using var stream = zip.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }

    [Fact]
    public void Sample_HasOneVisibleSlidePerQuestion_AndResolvableLinks()
    {
        var result = ExamReadingWriter.Write(ExamReadingSample.Create(), new() { OutputPath = Deck });
        Assert.True(result.Ok);
        Assert.Empty(result.MissingQuestions);
        using var zip = ZipFile.OpenRead(Deck);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("vba", StringComparison.OrdinalIgnoreCase));
        var visible = new List<string>();
        Assert.Equal(result.SlideCount, Read(zip, "ppt/presentation.xml").Descendants(P + "sldId").Count());
        for (int i = 1; i <= result.SlideCount; i++)
        {
            var slide = Read(zip, $"ppt/slides/slide{i}.xml");
            var relationships = Read(zip, $"ppt/slides/_rels/slide{i}.xml.rels")
                .Elements().ToDictionary(e => (string)e.Attribute("Id")!);
            if ((string?)slide.Attribute("show") != "0") visible.Add(slide.Value);
            foreach (var action in slide.Descendants(A + "hlinkClick"))
            {
                Assert.Equal("ppaction://hlinksldjump", (string?)action.Attribute("action"));
                var rel = relationships[(string)action.Attribute(R + "id")!];
                Assert.Null(rel.Attribute("TargetMode"));
                var dest = (string)rel.Attribute("Target")!;
                Assert.NotNull(zip.GetEntry("ppt/slides/" + dest));
                var button = action.Parent!.Attribute("name")!.Value;
                var target = Read(zip, "ppt/slides/" + dest);
                if (button == "nextQuestion") Assert.Null(target.Attribute("show"));
                if (button == "answer")
                {
                    if (slide.Value.Contains("查看答案")) Assert.Equal("0", (string?)target.Attribute("show"));
                    Assert.NotEqual(slide.Value.Contains("返回题目"), target.Value.Contains("返回题目"));
                }
            }
        }
        Assert.Equal(3, visible.Count);
        Assert.Contains("第 1 题", visible[0]);
        Assert.Contains("第 2 题", visible[1]);
        Assert.Contains("种子的旅行", visible[2]);
        Assert.DoesNotContain(visible, s => s.Contains("返回题目"));
    }

    [Fact]
    public void LongBilingualText_AndRightColumnSurvivePaging_ExcludedAnswersNeverWritten()
    {
        var material = string.Concat(Enumerable.Repeat("一句中文。A long phrase with a quoted word. ", 22)) + "材料末尾";
        var stem = string.Concat(Enumerable.Repeat("What does this mean? ", 15)) + "题干末尾";
        var single = new ReadingQuestion("23", stem, ["A. </script><b>input</b>", "B. 选项末尾"], [], "private-key-answer", "private-details", "private-guide")
        { AnswerImages = ["should-never-be-read.png"] };
        var paper = new ReadingPaper("Test", "英语", [new("Passage A", [material], [], [single])]);
        var result = ExamReadingWriter.Write(paper, new() { OutputPath = Deck, SkipAnswer = true });
        Assert.True(result.SlideCount > 2);
        using var zip = ZipFile.OpenRead(Deck);
        var all = string.Concat(Enumerable.Range(1, result.SlideCount).Select(i => Read(zip, $"ppt/slides/slide{i}.xml").Value));
        Assert.Contains("材料末尾", all);
        Assert.Contains("题干末尾", all);
        Assert.Contains("选项末尾", all);
        Assert.DoesNotContain("private-", all);
        Assert.DoesNotContain("查看答案", all);
        var html = File.ReadAllText(Web).ReplaceLineEndings("\n");
        Assert.DoesNotContain("private-", html);
        Assert.DoesNotContain("</script><b>", html);
        var start = html.IndexOf("const paper=", StringComparison.Ordinal) + "const paper=".Length;
        using var json = JsonDocument.Parse(html[start..html.IndexOf(";\nconst el=", start, StringComparison.Ordinal)]);
        Assert.Equal(material, json.RootElement.GetProperty("Groups")[0].GetProperty("Material")[0].GetString());
    }

    [Fact]
    public void BlankQuestion_OpensOnItsOwnMaterialPageAndAllLinksStayValid()
    {
        var group = new ReadingGroup("语法填空",
            ["The first ___56___ (word).", ..Enumerable.Repeat("Read the passage carefully.", 24), "The last ___57___ (word)."],
            [], [new("56","选择",[],[],"word","",""),new("57","选择",[],[],"word","","")]) { Kind = "语法填空" };
        var result = ExamReadingWriter.Write(new("Test", "英语", [group]), new() { OutputPath = Deck });
        using var zip = ZipFile.OpenRead(Deck);
        var visible = Enumerable.Range(1, result.SlideCount).Select(i => Read(zip, $"ppt/slides/slide{i}.xml"))
            .Where(slide => (string?)slide.Attribute("show") != "0").ToArray();
        Assert.Equal(2, visible.Length);
        Assert.Contains("___56___", visible[0].Value);
        Assert.Contains("___57___", visible[1].Value);
        var target = Read(zip, "ppt/slides/_rels/slide1.xml.rels").Elements()
            .Single(e => e.Attribute("Id")!.Value == "gonextQuestion").Attribute("Target")!.Value;
        Assert.Equal(visible[1].Value, Read(zip, "ppt/slides/" + target).Value);
    }

    [Fact]
    public void ScanLocator_EmbedsCoordinatesOnlyAndStudentExportExcludesScans()
    {
        var paper = ExamLessonSample.Create() with { ReviewDirectory = _root };
        var line = paper.Groups[0].Material[0];
        File.WriteAllText(Path.Combine(_root, "第0001页.json"), JsonSerializer.Serialize(new
        {
            Split = 0.48, Lines = new[] { new { Text = line, Top = .42, Right = true },
                new { Text = "do-not-publish-raw-ocr-index", Top = .8, Right = false } }
        }));
        File.WriteAllBytes(Path.Combine(_root, "第0001页.png"), [1, 2, 3]);
        ExamReadingWriter.Write(paper, new() { OutputPath = Deck });
        string html = File.ReadAllText(Web);
        Assert.Contains(@"""Original"":{""Page"":0,""Right"":true,""Top"":0.42}", html);
        Assert.DoesNotContain("do-not-publish-raw-ocr-index", html);
        Assert.Contains("data:image/png;base64,AQID", html);
        ExamReadingWriter.Write(paper, new() { OutputPath = Deck, SkipAnswer = true });
        Assert.DoesNotContain("data:image/png;base64,AQID", File.ReadAllText(Web));
    }

    [Fact]
    public void ImagesAreEmbeddedOnceAndAnswerFigureIsNeverOnTheQuestion()
    {
        var image = Path.Combine(_root, "原图.png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        var answer = Path.Combine(_root, "答案图.png");
        File.Copy(image, answer);
        var q = new ReadingQuestion("1", "问题", [], [image], "", "", "") { AnswerImages = [answer] };
        var group = new ReadingGroup("示意图", ["上文", "下文"], [image], [q]) { ImageAfter = [1] };
        var result = ExamReadingWriter.Write(new("", "地理", [group]), new() { OutputPath = Deck });
        Assert.Empty(result.MissingQuestions);
        using var zip = ZipFile.OpenRead(Deck);
        Assert.Equal(2, zip.Entries.Count(e => e.FullName.StartsWith("ppt/media/")));
        var first = Read(zip, "ppt/slides/slide1.xml");
        Assert.Contains("问题", first.Value);
        Assert.Equal(2, first.Descendants(P + "pic").Count());
        for (int i = 1; i <= result.SlideCount; i++)
        {
            var slide = Read(zip, $"ppt/slides/slide{i}.xml");
            var rels = Read(zip, $"ppt/slides/_rels/slide{i}.xml.rels");
            Assert.Equal(slide.Value.Contains("返回题目"),
                rels.Elements().Any(e => (string?)e.Attribute("Target") == "../media/image2.png"));
        }
        var html = File.ReadAllText(Web);
        Assert.Contains("data:image/png;base64,", html);
        Assert.DoesNotContain(_root, html);
    }

    [Fact]
    public void CancelledOrInvalidFilesDoNotReplaceExistingOutput()
    {
        File.WriteAllText(Deck, "原课件");
        File.WriteAllText(Web, "旧网页");
        var paper = ExamReadingSample.Create();
        Assert.Throws<OperationCanceledException>(() => ExamReadingWriter.Write(paper, new() { OutputPath = Deck }, new(true)));
        paper.Groups[0].Images.Add(Path.Combine(_root, "缺失.png"));
        Assert.Throws<FileNotFoundException>(() => ExamReadingWriter.Write(paper, new() { OutputPath = Deck }));
        Assert.Equal("原课件", File.ReadAllText(Deck));
        Assert.Equal("旧网页", File.ReadAllText(Web));
        Assert.Empty(Directory.GetDirectories(_root));
    }
}
