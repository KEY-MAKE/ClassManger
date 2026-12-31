using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using static ClassManager.App.Services.ExamReadingLayout;

namespace ClassManager.App.Services;

/// <summary>用同一份题目生成本地滚动页和无宏 PowerPoint。放映时只用普通幻灯片内部链接。</summary>
public static class ExamReadingWriter
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static string ScrollPath(string output) => Path.ChangeExtension(output, "html");

    private static Stream Asset(string name) => typeof(ExamReadingWriter).Assembly
        .GetManifestResourceStream("ClassManager.App.Assets.engine." + name)
        ?? throw new InvalidOperationException($"阅读模板缺少 {name}。");

    public static Exam2PptResult Write(ReadingPaper source, Exam2PptOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var paper = Filter(source, options);
        var questions = Paginate(paper, ct);
        var pages = Plan(questions);
        var path = Path.GetFullPath(options.OutputPath);
        if (!path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("课件文件名应以 .pptx 结尾。");
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var scratch = Path.Combine(parent.FullName, ".reading-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var media = new Dictionary<string, Picture>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.Open(Path.Combine(scratch, "deck.pptx"), ZipArchiveMode.Create))
                Build(zip, questions, pages, media, ct);
            ct.ThrowIfCancellationRequested();
            WriteHtml(paper, media, Path.Combine(scratch, "lesson.html"));
            ct.ThrowIfCancellationRequested();
            // 两份文件均已完整写入再发布。若第二次移动失败，恢复原来的讲评页。
            var html = ScrollPath(path);
            var backup = Path.Combine(scratch, "previous.html");
            if (File.Exists(html)) File.Move(html, backup);
            try
            {
                File.Move(Path.Combine(scratch, "lesson.html"), html);
                File.Move(Path.Combine(scratch, "deck.pptx"), path, true);
            }
            catch
            {
                if (File.Exists(backup)) File.Move(backup, html, true);
                else if (!File.Exists(Path.Combine(scratch, "lesson.html"))) File.Delete(html);
                throw;
            }
            return new Exam2PptResult
            {
                Ok = true, SlideCount = pages.Count, OutputPath = path,
                MissingQuestions = options.SkipAnswer ? [] : questions.Where(q => q.Answers.Length == 0).Select(q => q.Number).ToArray(),
                LogLines = [$"共 {questions.Count} 题，另有 {pages.Count - questions.Count} 张隐藏页用于翻阅材料、题图和答案。",
                    "放映时点“下一段”翻阅左栏，按方向键换题。滚轮阅读请打开同目录的网页。", html]
            };
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch (IOException) { }
        }
    }

    private static ReadingPaper Filter(ReadingPaper source, Exam2PptOptions options) => source with
    {
        ReviewDirectory = options.SkipMaterial || options.SkipAnswer ? null : source.ReviewDirectory,
        Groups = source.Groups.Select(g => g with
        {
            Material = options.SkipMaterial ? [] : g.Material,
            Images = options.SkipMaterial ? [] : g.Images,
            ImageAfter = options.SkipMaterial ? [] : g.ImageAfter,
            Notes = options.SkipMaterial || options.SkipAnswer || options.SkipAnalysis ? null : g.Notes,
            Questions = g.Questions.Select(q => q with
            {
                Answer = options.SkipAnswer ? "" : q.Answer,
                Analysis = options.SkipAnswer || options.SkipAnalysis ? "" : q.Analysis,
                Guide = options.SkipAnswer || options.SkipGuide ? "" : q.Guide,
                AnswerImages = options.SkipAnswer ? [] : q.AnswerImages
            }).ToList()
        }).Where(g => g.Questions.Count > 0).ToList()
    };

    private static void WriteHtml(ReadingPaper paper, Dictionary<string, Picture> media, string file)
    {
        using var html = new StreamReader(Asset("reading.html"));
        // 默认 JSON 编码转义 <、>、& 等字符。试卷原文只能作为文本节点显示。
        var originals = ReadOriginals(paper.ReviewDirectory).ToArray();
        // 网页用真正的上/下标元素显示公式（脚本按标记拆分）；JSON 中保留标记，不显示成 Unicode 拼凑字符。
        var json = JsonSerializer.Serialize(new
        {
            paper.Title, paper.Subject,
            Words = ExamVocabulary.ForPaper(paper),
            License = ExamVocabulary.License(),
            Originals = originals.Select(o => new { o.Label, o.Image, o.Split }),
            Groups = paper.Groups.Select(g => new
            {
                g.Title, g.Kind, g.Section, g.Material, g.Notes,
                Original = FindOriginal(originals, g),
                Figures = Figures(g).Select(f => new { f.After, Image = media[f.File].Id }),
                Questions = g.Questions.Select(q => new
                {
                    q.Number, q.Stem, q.Options, q.Answer, q.Analysis, q.Guide,
                    Images = q.Images.Select(path => media[path].Id),
                    AnswerImages = q.AnswerImages.Select(path => media[path].Id)
                })
            }),
            Media = media.Values.ToDictionary(p => p.Id, p => "data:image/" + p.Format + ";base64," + Convert.ToBase64String(p.Bytes))
        });
        File.WriteAllText(file, html.ReadToEnd().Replace("/*PAPER*/", json), new UTF8Encoding(false));
    }

    // 只带入原卷转换器留存的复核页，答案原件、文件路径及配置均不进入网页。
    private sealed record SourceLine(string Text, double Top, bool Right);
    private sealed record SourceIndex(double Split, List<SourceLine> Lines);
    private sealed record Original(string Label, string Image, double Split, List<SourceLine> Lines);

    private static IEnumerable<Original> ReadOriginals(string? directory)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (string path in Directory.EnumerateFiles(directory, "第????页.png").Order())
        {
            SourceIndex? index = null;
            string sidecar = Path.ChangeExtension(path, ".json");
            try
            {
                if (File.Exists(sidecar))
                    index = JsonSerializer.Deserialize<SourceIndex>(File.ReadAllText(sidecar));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            { /* 旧版或已手改的复核目录仍可直接浏览原图。 */ }
            yield return new(Path.GetFileNameWithoutExtension(path),
                "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(path)),
                index?.Split is >= .35 and <= .65 ? index.Split : 0, index?.Lines ?? []);
        }
    }

    private static object? FindOriginal(Original[] originals, ReadingGroup group)
    {
        if (originals.Length == 0) return null;
        static string Compact(string value) => new(value.Where(char.IsLetterOrDigit).ToArray());
        var material = Compact(ReadingRichText.Strip(string.Concat(group.Material.Take(6))));
        if (material.Length < 15) material = Compact(ReadingRichText.Strip(group.Questions[0].Stem));
        // 起始段可能有重复的考试说明。仅匹配有辨识度的整行，找不到时允许手动翻页。
        for (int i = 0; i < originals.Length; i++)
        {
            foreach (var line in originals[i].Lines)
            {
                if (line == null || string.IsNullOrWhiteSpace(line.Text) || line.Top is < 0 or > 1) continue;
                var text = Compact(line.Text);
                if (text.Length >= 14 && material.Contains(text, StringComparison.OrdinalIgnoreCase))
                    return new { Page = i, line.Right, line.Top };
            }
        }
        return null;
    }

    private static void Build(ZipArchive zip, List<Question> questions, List<Page> pages,
        Dictionary<string, Picture> media, CancellationToken ct)
    {
        using var resource = Asset("reading-template.pptx");
        using var seed = new ZipArchive(resource);
        XElement Read(string path)
        {
            using var stream = seed.GetEntry(path)!.Open();
            return XElement.Load(stream);
        }
        void Save(string path, XElement content)
        {
            using var stream = zip.CreateEntry(path, CompressionLevel.Fastest).Open();
            content.Save(stream, SaveOptions.DisableFormatting);
        }
        const string pres = "ppt/presentation.xml", rels = "ppt/_rels/presentation.xml.rels", types = "[Content_Types].xml";
        var presentation = Read(pres);
        var links = Read(rels);
        var contentTypes = Read(types);
        var template = Read("ppt/slides/slide1.xml");
        // 用幻灯片本身的背景分栏，避免额外的遮挡图层。
        XElement Stop(int pos, string color) => new(A + "gs", new XAttribute("pos", pos),
            new XElement(A + "srgbClr", new XAttribute("val", color)));
        template.Descendants(P + "bgPr").First().ReplaceNodes(new XElement(A + "gradFill",
            new XElement(A + "gsLst", Stop(0, "FBF9F2"), Stop(65000, "FBF9F2"),
                Stop(65001, "F1EEE4"), Stop(100000, "F1EEE4")),
            new XElement(A + "lin", new XAttribute("ang", "0"), new XAttribute("scaled", "1"))));
        foreach (var sp in template.Descendants(P + "sp"))
        {
            string? name = (string?)sp.Descendants(P + "cNvPr").First().Attribute("name");
            if (name is "material" or "question" or "index" or "part" or "section")
                foreach (var run in sp.Descendants(A + "rPr")) run.SetAttributeValue("b", "0");
        }
        var ids = presentation.Element(P + "sldIdLst")!;
        ids.RemoveNodes();
        links.Elements().Where(e => (string?)e.Attribute("Type") == R.NamespaceName + "/slide").Remove();
        contentTypes.Elements().Where(e => ((string?)e.Attribute("PartName"))?.StartsWith("/ppt/slides/") == true ||
            ((string?)e.Attribute("PartName"))?.StartsWith("/ppt/notesSlides/") == true).Remove();
        foreach (var entry in seed.Entries)
        {
            if (entry.FullName is pres or rels or types || entry.FullName.StartsWith("ppt/slides/") ||
                entry.FullName.StartsWith("ppt/notesSlides/")) continue;
            using var output = zip.CreateEntry(entry.FullName).Open();
            using var input = entry.Open();
            input.CopyTo(output);
        }
        var numbers = pages.Select((p, i) => (p, i)).ToDictionary(pair => pair.p, pair => pair.i + 1);
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            var n = numbers[page];
            var slide = new XElement(template);
            var q = questions[page.Question];
            var detail = page.Reveal ? q.Answers : q.Right;
            if (page.Part != q.FirstPart || page.Reveal || page.Detail != 0) slide.SetAttributeValue("show", "0");
            var relationships = new XElement(Rel + "Relationships", Link("layout", "slideLayout", "../slideLayouts/slideLayout6.xml"));
            var fields = slide.Descendants(P + "sp").ToDictionary(sp => (string)sp.Descendants(P + "cNvPr").First().Attribute("name")!);

            void Label(string field, string value, Page? target = null)
            {
                var sp = fields[field];
                if (string.IsNullOrEmpty(value)) { sp.Remove(); return; }
                sp.Descendants(A + "t").First().Value = ReadingRichText.ToDisplay(value);
                if (target is not Page go) return;
                var refId = "go" + field;
                relationships.Add(Link(refId, "slide", $"slide{numbers[go]}.xml"));
                sp.Descendants(P + "cNvPr").First().AddFirst(new XElement(A + "hlinkClick",
                    new XAttribute(R + "id", refId), new XAttribute("action", "ppaction://hlinksldjump")));
            }
            void Navigate(string field, string text, bool active, Page target) =>
                Label(field, active ? text : "", active ? target : null);

            var title = q.Title.Length == 0 ? $"阅读材料 {q.Group}" : q.Title;
            var left = q.Left[page.Part];
            Label("title", title);
            Label("section", $"材料 {q.Group:D2}");
            Label("number", page.Reveal ? $"第 {q.Number} 题讲解" : $"第 {q.Number} 题");
            Label("index", $"{page.Question + 1} / {questions.Count}");
            Label("part", q.Left.Length > 1 ? $"{page.Part + 1} / {q.Left.Length}" : "");
            Navigate("previousPart", "上一段", page.Part > 0, page with { Part = page.Part - 1 });
            Navigate("nextPart", "下一段", page.Part + 1 < q.Left.Length, page with { Part = page.Part + 1 });
            Navigate("previousDetail", "上页", page.Detail > 0, page with { Detail = page.Detail - 1 });
            Navigate("nextDetail", "下页", page.Detail + 1 < detail.Length, page with { Detail = page.Detail + 1 });
            Navigate("answer", page.Reveal ? "返回题目" : "查看答案", q.Answers.Length > 0,
                page with { Reveal = !page.Reveal, Detail = 0 });
            Page First(int index) => new(index, index >= 0 && index < questions.Count ? questions[index].FirstPart : 0);
            Navigate("previousQuestion", "上一题", page.Question > 0, First(page.Question - 1));
            Navigate("nextQuestion", "下一题", page.Question + 1 < questions.Count, First(page.Question + 1));
            Draw(fields["material"], left, true, relationships, zip, media, $"___{q.Number}___");
            Draw(fields["question"], detail[page.Detail], false, relationships, zip, media);

            var file = $"slides/slide{n}.xml";
            Save("ppt/" + file, slide);
            Save($"ppt/slides/_rels/slide{n}.xml.rels", relationships);
            links.Add(Link("page" + n, "slide", file));
            ids.Add(new XElement(P + "sldId", new XAttribute("id", n + 255), new XAttribute(R + "id", "page" + n)));
            contentTypes.Add(new XElement(Types + "Override", new XAttribute("PartName", "/ppt/" + file),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml")));
        }
        foreach (var format in media.Values.Select(f => f.Format).Distinct())
            if (!contentTypes.Elements().Any(e => (string?)e.Attribute("Extension") == format))
                contentTypes.AddFirst(new XElement(Types + "Default", new XAttribute("Extension", format),
                    new XAttribute("ContentType", "image/" + format)));
        Save(pres, presentation);
        Save(rels, links);
        Save(types, contentTypes);
    }

    private static XElement Link(string id, string type, string target) => new(Rel + "Relationship",
        new XAttribute("Type", R.NamespaceName + "/" + type), new XAttribute("Id", id), new XAttribute("Target", target));

    private static void Draw(XElement shape, Panel panel, bool left, XElement relationships,
        ZipArchive zip, Dictionary<string, Picture> media, string? focus = null)
    {
        if (panel.Image is string path)
        {
            if (!media.TryGetValue(path, out var pic))
            {
                media[path] = pic = Picture.Load(path, media.Count + 1);
                using var output = zip.CreateEntry("ppt/media/" + pic.Name, CompressionLevel.NoCompression).Open();
                output.Write(pic.Bytes);
            }
            var id = left ? "leftImage" : "rightImage";
            relationships.Add(Link(id, "image", "../media/" + pic.Name));
            double width = left ? 772 : 386;
            double top = panel.Lines.Length == 0 ? 0 : panel.Lines.Length * (left ? 46 : 51) + 12;
            var scale = Math.Min(width / pic.Width, (516 - top) / pic.Height);
            var w = scale * pic.Width;
            var h = scale * pic.Height;
            shape.AddAfterSelf(new XElement(P + "pic",
                new XElement(P + "nvPicPr", new XElement(P + "cNvPr", new XAttribute("id", left ? 301 : 302),
                    new XAttribute("name", id)), new XElement(P + "cNvPicPr"), new XElement(P + "nvPr")),
                new XElement(P + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", id)),
                    new XElement(A + "stretch", new XElement(A + "fillRect"))),
                new XElement(P + "spPr", new XElement(A + "xfrm",
                    new XElement(A + "off", new XAttribute("x", (long)(((left ? 44 : 860) + (width - w) / 2) * 9525)),
                        new XAttribute("y", (long)((100 + (516 + top - h) / 2) * 9525))),
                    new XElement(A + "ext", new XAttribute("cx", (long)(w * 9525)), new XAttribute("cy", (long)(h * 9525)))),
                    new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst")))));
            if (panel.Lines.Length == 0)
            {
                shape.Remove();
                return;
            }
            shape.Descendants(A + "xfrm").First().Element(A + "ext")!.SetAttributeValue("cy", (long)(top * 9525));
        }
        var body = shape.Element(P + "txBody")!;
        body.Element(A + "bodyPr")!.SetAttributeValue("anchor", "t");
        var style = new XElement(body.Descendants(A + "rPr").First());
        body.Elements(A + "p").Remove();
        foreach (var line in panel.Lines)
        {
            var runs = ReadingRichText.Parse(line);
            string plainLine = string.Concat(runs.Select(r => r.Text));
            bool choice = !left && plainLine.Length > 1 && plainLine[0] is >= 'A' and <= 'H' && ".、．)）".Contains(plainLine[1]);
            var paragraph = new XElement(A + "p",
                new XElement(A + "pPr", new XElement(A + "lnSpc", new XElement(A + "spcPts",
                    new XAttribute("val", left ? 3400 : 2900))),
                    choice && panel.Lines.Length <= 10 ? new XElement(A + "spcBef", new XElement(A + "spcPts", new XAttribute("val", 900))) : null,
                    new XElement(A + "buNone")));
            void Run(string value, bool accent = false, MathScript script = MathScript.Normal)
            {
                if (value.Length == 0) return;
                var props = new XElement(style);
                if (script != MathScript.Normal)
                {
                    // 真正的上/下标：缩小字号并抬高/压低基线，不用 Unicode 拼凑字符，避免缺字成方框。
                    if (props.Attribute("sz") is { } size && int.TryParse(size.Value, out int baseSize))
                        props.SetAttributeValue("sz", Math.Max(900, (int)Math.Round(baseSize * 0.66)));
                    props.SetAttributeValue("baseline", script == MathScript.Super ? "30000" : "-25000");
                }
                if (accent)
                {
                    props.SetAttributeValue("b", "1");
                    props.Element(A + "solidFill")?.Remove();
                    props.AddFirst(new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", "B93C18"))));
                }
                paragraph.Add(new XElement(A + "r", props, new XElement(A + "t", value)));
            }
            int focusAt = focus == null ? -1 : plainLine.IndexOf(focus, StringComparison.Ordinal);
            int position = 0;
            foreach (var run in runs)
            {
                int start = position, end = position + run.Text.Length;
                position = end;
                if (focusAt < 0)
                {
                    Run(run.Text, false, run.Kind);
                    continue;
                }
                int focusEnd = focusAt + focus!.Length;
                if (end <= focusAt || start >= focusEnd)
                {
                    Run(run.Text, false, run.Kind);
                    continue;
                }
                int from = Math.Max(start, focusAt), to = Math.Min(end, focusEnd);
                if (from > start) Run(run.Text[..(from - start)], false, run.Kind);
                Run(run.Text[(from - start)..(to - start)], true, run.Kind);
                if (to < end) Run(run.Text[(to - start)..], false, run.Kind);
            }
            body.Add(paragraph);
        }
    }

    private sealed record Picture(int Id, byte[] Bytes, int Width, int Height, string Format)
    {
        public string Name => $"image{Id}.{Format}";

        public static Picture Load(string path, int id)
        {
            using var input = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var format = decoder is JpegBitmapDecoder ? "jpeg" : "png";
            using var data = new MemoryStream();
            if (decoder is PngBitmapDecoder or JpegBitmapDecoder)
            {
                input.Position = 0;
                input.CopyTo(data);
            }
            else
            {
                var writer = new PngBitmapEncoder();
                writer.Frames.Add(frame);
                writer.Save(data);
            }
            return new(id, data.ToArray(), frame.PixelWidth, frame.PixelHeight, format);
        }
    }
}

