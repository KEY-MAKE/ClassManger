using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ReadingFormulaTests
{
    [Fact]
    public void Rich_text_keeps_ascii_scripts_and_has_readable_fallbacks()
    {
        string text = $"x{ReadingRichText.SuperOpen}6-2r{ReadingRichText.SuperClose}+a{ReadingRichText.SubOpen}n+1{ReadingRichText.SubClose}";
        Assert.True(ReadingRichText.HasMarkup(text));
        Assert.Equal("x6-2r+an+1", ReadingRichText.Strip(text));
        Assert.Equal(
            [new RichRun("x", MathScript.Normal), new RichRun("6-2r", MathScript.Super),
             new RichRun("+a", MathScript.Normal), new RichRun("n+1", MathScript.Sub)],
            ReadingRichText.Parse(text));
        Assert.Equal("x⁶⁻²ʳ+aₙ₊₁", ReadingRichText.ToDisplay(text));

        // 指数里有 Unicode 上标没有的字符时，不能把符号悄悄丢掉。
        Assert.Equal("x^(1.5)", ReadingRichText.ToDisplay($"x{ReadingRichText.SuperOpen}1.5{ReadingRichText.SuperClose}"));
        Assert.Equal("a_(N-1)", ReadingRichText.ToDisplay($"a{ReadingRichText.SubOpen}N-1{ReadingRichText.SubClose}"));
        // 截断留下的孤立标记不显示也不吞字。
        Assert.Equal("x2", ReadingRichText.ToDisplay($"x{ReadingRichText.SuperOpen}2"));
        Assert.Equal("普通文字", ReadingRichText.ToDisplay("普通文字"));
    }

    [Fact]
    public async Task Omml_formula_becomes_native_powerpoint_scripts_and_web_markup()
    {
        string root = Directory.CreateTempSubdirectory("cm-math-").FullName;
        try
        {
            string exam = FormulaDocx(root);
            var parser = new ExamReadingParser(new Exam2PptService());
            var paper = await parser.ParseAsync(exam, "", root, null, default);
            var q = Assert.Single(Assert.Single(paper.Groups).Questions);
            Assert.Equal("1", q.Number);
            Assert.Contains($"x{ReadingRichText.SuperOpen}6-2r{ReadingRichText.SuperClose}", q.Stem);
            Assert.Contains($"a{ReadingRichText.SubOpen}n+1{ReadingRichText.SubClose}", q.Stem);
            Assert.Equal("A. 15", q.Options[0]);

            var result = ExamReadingWriter.Write(paper, new() { OutputPath = Path.Combine(root, "公式.pptx") });
            Assert.True(result.Ok);
            using (var zip = ZipFile.OpenRead(result.OutputPath))
            using (var stream = zip.GetEntry("ppt/slides/slide1.xml")!.Open())
            {
                var slide = XDocument.Load(stream);
                XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
                var runs = slide.Descendants(a + "r").ToArray();
                Assert.Contains(runs, r => (string?)r.Element(a + "rPr")?.Attribute("baseline") == "30000"
                    && r.Element(a + "t")?.Value == "6-2r");
                Assert.Contains(runs, r => (string?)r.Element(a + "rPr")?.Attribute("baseline") == "-25000"
                    && r.Element(a + "t")?.Value == "n+1");
                Assert.DoesNotContain(runs, r => r.Element(a + "t")?.Value.Contains('\uE000') == true);
            }

            string html = File.ReadAllText(ExamReadingWriter.ScrollPath(result.OutputPath)).ReplaceLineEndings("\n");
            int start = html.IndexOf("const paper=", StringComparison.Ordinal) + "const paper=".Length;
            int end = html.IndexOf(";\nconst el=", start, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(html[start..end]);
            string stem = json.RootElement.GetProperty("Groups")[0].GetProperty("Questions")[0].GetProperty("Stem").GetString()!;
            Assert.Contains($"x{ReadingRichText.SuperOpen}6-2r{ReadingRichText.SuperClose}", stem);
            Assert.Equal("1/x", json.RootElement.GetProperty("Groups")[0].GetProperty("Questions")[0].GetProperty("Options")[1].GetString()!.Split(' ')[1]);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }


    [Fact]
    public void Long_formula_text_wraps_without_leaking_markers_or_losing_scripts()
    {
        string root = Directory.CreateTempSubdirectory("cm-wrap-").FullName;
        try
        {
            string stem = "已知函数" + string.Concat(Enumerable.Repeat("用于撑满整行的较长题干文字", 2))
                + $"f(x)=x{ReadingRichText.SuperOpen}6-2r{ReadingRichText.SuperClose}+a{ReadingRichText.SubOpen}n+1{ReadingRichText.SubClose}的展开式";
            var question = new ReadingQuestion("1", stem, [], [], "", "", "");
            var paper = new ReadingPaper("公式换行", "数学",
                [new ReadingGroup("阅读材料", [], [], [question])]);
            var result = ExamReadingWriter.Write(paper, new() { OutputPath = Path.Combine(root, "换行.pptx") });
            Assert.True(result.Ok);
            using var zip = ZipFile.OpenRead(result.OutputPath);
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            var runs = Enumerable.Range(1, result.SlideCount)
                .SelectMany(i =>
                {
                    using var stream = zip.GetEntry($"ppt/slides/slide{i}.xml")!.Open();
                    return XDocument.Load(stream).Descendants(a + "r").ToArray();
                }).ToArray();
            Assert.DoesNotContain(runs, r => r.Element(a + "t")?.Value is { } t && t.IndexOfAny(['\uE000', '\uE001', '\uE002', '\uE003']) >= 0);
            var scripts = runs.Where(r => r.Element(a + "rPr")?.Attribute("baseline") != null)
                .Select(r => r.Element(a + "t")!.Value).ToArray();
            Assert.Contains("6-2r", scripts);
            Assert.Contains("n+1", scripts);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static string FormulaDocx(string folder)
    {
        string path = Path.Combine(folder, "数学公式.docx");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Write(string name, string content)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
        Write("[Content_Types].xml", """
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);
        Write("_rels/.rels", """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """);
        Write("word/document.xml", """
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"
              xmlns:m="http://schemas.openxmlformats.org/officeDocument/2006/math">
              <w:body>
                <w:p><w:r><w:t>数学测试</w:t></w:r></w:p>
                <w:p><w:r><w:t>1. 二项式展开式中 </w:t></w:r><m:oMath>
                  <m:sSup><m:e><m:r><m:t>x</m:t></m:r></m:e><m:sup><m:r><m:t>6-2r</m:t></m:r></m:sup></m:sSup>
                </m:oMath><w:r><w:t> 的系数，以及 </w:t></w:r><m:oMath>
                  <m:sSub><m:e><m:r><m:t>a</m:t></m:r></m:e><m:sub><m:r><m:t>n+1</m:t></m:r></m:sub></m:sSub>
                </m:oMath><w:r><w:t> 的值。</w:t></w:r></w:p>
                <w:p><w:r><w:t>A. 15    B. </w:t></w:r><m:oMath>
                  <m:f><m:num><m:r><m:t>1</m:t></m:r></m:num><m:den><m:r><m:t>x</m:t></m:r></m:den></m:f>
                </m:oMath></w:p>
                <w:sectPr/>
              </w:body>
            </w:document>
            """);
        return path;
    }
}
