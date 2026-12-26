using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ClassManager.App.Models;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ExamLessonReviewTests : IDisposable
{
    private readonly string _root=Directory.CreateTempSubdirectory("cm-review-").FullName;
    private static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Png1="iVBORw0KGgoAAAANSUhEUgAAABQAAAAMCAIAAADtbgqsAAAAF0lEQVR4nGP8z0A+YKJA76jmUc001gwA/W8BF8qVJrkAAAAASUVORK5CYII=";
    private const string Png2="iVBORw0KGgoAAAANSUhEUgAAABQAAAAMCAIAAADtbgqsAAAAGUlEQVR4nGNsYGhgIBcwka1zVPOoZpprBgD/SgEY7c2G/wAAAABJRU5ErkJggg==";
    private const string Empty="""{"Sections":[],"Fixes":[],"Images":[],"Issues":[]}""";
    public void Dispose()=>Directory.Delete(_root,true);

    private sealed class Fake(bool vision, Func<string,string,IReadOnlyList<LessonReviewImage>,string> respond) : IExamLessonReviewClient
    {
        public bool CanSeeImages=>vision;
        public int Calls;
        public Task<AiTurnResult> ReviewAsync(string system,string content,IReadOnlyList<LessonReviewImage> images,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new AiTurnResult{Ok=true,Content=respond(system,content,images),FinishReason="stop"});
        }
    }

    [Fact]
    public async Task Review_RemovesOnlySeenConfidentJunk_AndPreservesOriginalAndQuestionFigure()
    {
        string source=Word();
        byte[] original=File.ReadAllBytes(source);
        var fake=new Fake(true,(_,content,images)=>
        {
            Assert.Equal(3,images.Count);
            Assert.StartsWith("data:image/png;base64,",images[0].DataUrl);
            using var request=JsonDocument.Parse(content);
            Assert.True(request.RootElement.GetProperty("HasOriginalPage").GetBoolean());
            return """
                {"Sections":[{"Id":1,"Kind":"语法填空","Reason":"第二节"}],
                 "Fixes":[{"Id":2,"Before":"schol","After":"school","Reason":"错字"},
                          {"Id":2,"Before":"56","After":"99","Reason":"不得改号"}],
                 "Images":[{"Id":"I1","Category":"student_info","Confidence":0.99,"Reason":"纯姓名栏"},
                           {"Id":"I2","Category":"question","Confidence":1,"Reason":"必要题图"},
                           {"Id":"I999","Category":"blank","Confidence":1,"Reason":"编造图号"}],
                 "Issues":[]}
                """;
        });
        var service=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        string result=await service.PrepareAsync(source,"英语",false,_root,_root,null,default);
        Assert.Equal(original,File.ReadAllBytes(source));
        using(var zip=ZipFile.OpenRead(result))
        {
            using var input=zip.GetEntry("word/document.xml")!.Open();
            var doc=XDocument.Load(input);
            Assert.Equal("语法填空",doc.Descendants(W+"p").First().Value);
            Assert.Contains("He 56 walks to school.",doc.Root!.Value);
            Assert.DoesNotContain("99",doc.Root.Value);
            XNamespace a="http://schemas.openxmlformats.org/drawingml/2006/main";
            Assert.Single(doc.Descendants(a+"blip"));
            Assert.Equal(3,doc.Descendants(W+"p").Single(p=>p.Value.Contains("school")).Elements(W+"r").Count());
        }
        Assert.Equal(result,await service.PrepareAsync(source,"英语",false,_root,_root,null,default));
        Assert.Equal(1,fake.Calls);
        Assert.Contains("移除图 I1",File.ReadAllText(Path.ChangeExtension(result,".核对记录.txt")));
    }

    [Fact]
    public async Task TextOnlyReview_CannotRemoveUnseenImagesOrRewriteOcr()
    {
        var fake=new Fake(false,(_,_,images)=>
        {
            Assert.Empty(images);
            return """
                {"Sections":[],"Fixes":[{"Id":2,"Before":"schol","After":"invented","Reason":"没看图"}],
                 "Images":[{"Id":"I1","Category":"blank","Confidence":1,"Reason":"仅猜测"}],"Issues":[]}
                """;
        });
        string result=await new ExamLessonReview(fake,Path.Combine(_root,"cache")).PrepareAsync(Word(),"英语",false,_root,_root,null,default);
        using var zip=ZipFile.OpenRead(result);
        using var input=zip.GetEntry("word/document.xml")!.Open();
        var doc=XDocument.Load(input);
        Assert.Contains("schol",doc.Root!.Value);
        Assert.Equal(2,doc.Descendants().Count(e=>e.Name.LocalName=="blip"));
    }

    [Fact]
    public async Task LowConfidenceJunk_StaysAndReferenceAnswersAreNeverRewritten()
    {
        var fake=new Fake(true,(_,_,_)=>"""
            {"Sections":[],"Fixes":[{"Id":2,"Before":"schol","After":"changed","Reason":"答案不改"}],
             "Images":[{"Id":"I1","Category":"seal_line","Confidence":0.96,"Reason":"不确定"}],"Issues":[]}
            """);
        string result=await new ExamLessonReview(fake,Path.Combine(_root,"cache")).PrepareAsync(Word(),"英语",true,_root,_root,null,default);
        using var zip=ZipFile.OpenRead(result);
        using var input=zip.GetEntry("word/document.xml")!.Open();
        var doc=XDocument.Load(input);
        Assert.Contains("schol",doc.Root!.Value);
        Assert.Equal(2,doc.Descendants().Count(e=>e.Name.LocalName=="blip"));
    }

    [Fact]
    public async Task FullPageImage_IsProtectedEvenIfModelCallsItANameField()
    {
        string source=Word();
        ReplaceSourceText(source,"<w:drawing>","""
            <w:drawing><wp:inline xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing">
            <wp:extent cx="7000000" cy="9700000"/></wp:inline>
            """);
        var fake=new Fake(true,(_,_,_)=>"""
            {"Sections":[],"Fixes":[],"Images":[{"Id":"I1","Category":"student_info","Confidence":1,"Reason":"有姓名"}],"Issues":[]}
            """);
        string result=await new ExamLessonReview(fake,Path.Combine(_root,"cache")).PrepareAsync(source,"英语",false,_root,_root,null,default);
        using var zip=ZipFile.OpenRead(result);
        using var input=zip.GetEntry("word/document.xml")!.Open();
        var doc=XDocument.Load(input);
        Assert.Equal(2,doc.Descendants().Count(e=>e.Name.LocalName=="blip"));
        Assert.Contains("占据大半张纸",File.ReadAllText(Path.ChangeExtension(result,".核对记录.txt")));
    }

    [Fact]
    public async Task MalformedReview_FallsBackWithoutRepeatingPaidCalls_AndSavesResponse()
    {
        var fake=new Fake(true,(_,_,_)=>"not a JSON response");
        var service=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        string result=await service.PrepareAsync(Word(),"英语",false,_root,_root,null,default);
        Assert.True(File.Exists(result));
        Assert.True(service.AttentionCount>0);
        Assert.Contains("not a JSON response",File.ReadAllText(Assert.Single(Directory.GetFiles(_root,"*.失败响应.txt"))));
        Assert.Equal(1,fake.Calls);
    }

    [Fact]
    public async Task CompatibleJson_AcceptsCompactPatchesFencesNullAndMissingListsLocally()
    {
        var fake=new Fake(true,(_,_,_)=>"核对结果\n"+new string((char)96,3)+"json\n"+
            """{"Fixes":[["2","schol","school"]],"Images":null,}"""+
            "\n"+new string((char)96,3));
        var service=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        string result=await service.PrepareAsync(Word(),"英语",false,_root,_root,null,default);
        using var zip=ZipFile.OpenRead(result);
        using var input=zip.GetEntry("word/document.xml")!.Open();
        Assert.Contains("school",XDocument.Load(input).Root!.Value);
        Assert.Equal(0,service.AttentionCount);
        Assert.Equal(1,fake.Calls);
    }

    [Fact]
    public async Task ModelOnlyError_IsShownAsAttention_WithoutDiscardingUsableWork()
    {
        var fake=new Fake(true,(_,_,_)=>"""
            {"Issues":[["error","He 56 walks","疑似另一批的内容缺失"]]}
            """);
        var service=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        string result=await service.PrepareAsync(Word(),"英语",false,_root,_root,null,default);
        Assert.True(File.Exists(result));
        Assert.Equal(1,service.AttentionCount);
        Assert.Contains("待复核",File.ReadAllText(Path.ChangeExtension(result,".核对记录.txt")));
    }

    [Fact]
    public async Task OutputReview_DetectsLostBlanksBeforeSpending_AndReportsModelIssues()
    {
        string exam=Word();
        var fake=new Fake(false,(_,_,_)=>Empty);
        var service=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        var paper=new ReadingPaper("Test","英语",[new("语法填空",["He ___56___ walks."],[],[new("56","fill",[],[],"","","")])]);
        await service.VerifyOutputAsync(exam,paper,_root,null,default);
        await service.VerifyOutputAsync(exam,paper,_root,null,default);
        Assert.Equal(0,fake.Calls);
        var broken=paper with { Groups=[paper.Groups[0] with {Questions=[new("57","fill",[],[],"","","")]}] };
        // Replace with explicit blank in the source so the deterministic comparison can verify loss.
        ReplaceSourceText(exam,"56","___56___");
        await Assert.ThrowsAsync<InvalidDataException>(()=>service.VerifyOutputAsync(exam,broken,_root,null,default));
        Assert.Equal(0,fake.Calls);

        var error=new Fake(false,(_,_,_)=>"""{"Issues":[{"Severity":"error","Evidence":"He ___56___","Message":"输出漏了原文"}]}""");
        ReplaceSourceText(exam,"l.</w:t>","l. A substantial source paragraph about returning home was completely lost from the generated material and must be reviewed.</w:t>");
        var checker=new ExamLessonReview(error,Path.Combine(_root,"cache-error"));
        await checker.VerifyOutputAsync(exam,paper,_root,null,default);
        Assert.True(checker.AttentionCount>0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.PrepareAsync(exam,"英语",false,null,_root,null,new(true)));
    }

    [Fact]
    public async Task VisionApi_UsesOnlyConfiguredVisualEndpointAndCountsUsage()
    {
        var profile=new ExamLessonProfile{Url="https://text.invalid/v1",Model="text",Key="test-text-only",
            VisionUrl="https://vision.invalid/v1",VisionModel="vision",VisionKey="test-vision-only"};
        using var http=new HttpClient(new Handler(async request=>
        {
            Assert.Equal("https://vision.invalid/v1/chat/completions",request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-vision-only",request.Headers.Authorization!.Parameter);
            string body=await request.Content!.ReadAsStringAsync();
            Assert.Contains(@"""model"":""vision""",body);
            Assert.Contains(@"""type"":""image_url""",body);
            Assert.DoesNotContain("test-text-only",body);
            return new(HttpStatusCode.OK){Content=new StringContent("""
                {"choices":[{"message":{"content":"{\"Issues\":[]}"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":100,"completion_tokens":10}}
                """)};
        }));
        var api=new ExamLessonApi(profile,http);
        var reply=await api.ReviewAsync("核对","数据",[new("图","data:image/png;base64,"+Png1)],default);
        Assert.True(reply.Ok);
        Assert.Equal(1,api.Calls);
        Assert.Equal(100,api.InputTokens);
    }

    [Fact]
    public async Task EntireScanPage_StaysInOneRequest_AndCompletedPagesResumeAcrossInstances()
    {
        string source=Word();
        string p=string.Concat(Enumerable.Range(0,90).Select(i=>$"<w:p><w:r><w:t>Same page line {i} with enough source context.</w:t></w:r></w:p>"));
        ReplaceSourceText(source,"<w:sectPr/>",p+"""
            <w:p><w:bookmarkStart w:id="900002" w:name="_cm_pdf_page_0002"/><w:r><w:t>Second page needs review.</w:t></w:r></w:p><w:sectPr/>
            """);
        File.WriteAllBytes(Path.Combine(_root,"第0002页.png"),Convert.FromBase64String(Png2));
        int attempts=0;
        var fake=new Fake(true,(_,content,_)=>{
            using var doc=JsonDocument.Parse(content);
            int page=doc.RootElement.GetProperty("Scope").GetProperty("Page").GetInt32();
            Assert.True(doc.RootElement.GetProperty("Scope").GetProperty("CompletePage").GetBoolean());
            if(page==1)
            {
                Assert.True(doc.RootElement.GetProperty("Source").GetArrayLength()>75);
                return Empty;
            }
            attempts++;
            return attempts==1?"broken":Empty;
        });
        var first=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        await first.PrepareAsync(source,"英语",false,_root,_root,null,default);
        Assert.Equal(2,fake.Calls);
        Assert.True(first.AttentionCount>0);
        var next=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        next.BeginRun();
        await next.PrepareAsync(source,"英语",false,_root,_root,null,default);
        Assert.Equal(3,fake.Calls);
        Assert.Equal(0,next.AttentionCount);
        Assert.Equal(2,Directory.GetFiles(Path.Combine(_root,"cache"),"*.dat").Length);
        Assert.All(Directory.GetFiles(Path.Combine(_root,"cache"),"*.dat"),
            file=>Assert.DoesNotContain("Fixes",Encoding.UTF8.GetString(File.ReadAllBytes(file))));
    }

    [Fact]
    public async Task OriginalPage_CanRestoreVerifiedMissingLine_WithoutDuplicatingExistingText()
    {
        var fake=new Fake(true,(_,_,_)=>"""
            {"Insertions":[[2,"A sentence clearly visible in the original scan was missed."],[2,"He 56 walks to schol."]]}
            """);
        string result=await new ExamLessonReview(fake,Path.Combine(_root,"cache")).PrepareAsync(Word(),"英语",false,_root,_root,null,default);
        using var zip=ZipFile.OpenRead(result);
        using var input=zip.GetEntry("word/document.xml")!.Open();
        var doc=XDocument.Load(input);
        Assert.Single(doc.Descendants(W+"p"),p=>p.Value.Contains("clearly visible"));
        Assert.Single(doc.Descendants(W+"p"),p=>p.Value.Contains("He 56 walks"));
    }

    [Fact]
    public async Task Api_EnforcesReviewBudget_ReportsReasoning_AndLeavesOrdinaryChatIndependent()
    {
        int requests=0;
        var profile=new ExamLessonProfile{Url="https://budget.invalid/v1",Model="deepseek-chat",
            Key="dummy-test",ReviewMaxRequests=1,ReviewMaxOutputTokens=2048,ReviewReduceThinking=true};
        using var http=new HttpClient(new Handler(async request=>{
            requests++;
            using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if(body.RootElement.TryGetProperty("max_tokens",out var max))
            {
                Assert.Equal(2048,max.GetInt32());
                Assert.Equal("disabled",body.RootElement.GetProperty("thinking").GetProperty("type").GetString());
            }
            return new(HttpStatusCode.OK){Content=new StringContent("""
                {"choices":[{"message":{"content":"{\"Issues\":[]}"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":90,"completion_tokens":80,"completion_tokens_details":{"reasoning_tokens":60}}}
                """)};
        }));
        var api=new ExamLessonApi(profile,http);
        Assert.True((await api.ReviewAsync("check","source",[],default)).Ok);
        Assert.Contains("思考 60",api.LastReviewUsage);
        var stopped=await api.ReviewAsync("check","source",[],default);
        Assert.False(stopped.Ok);Assert.Equal("budget_exhausted",stopped.FinishReason);
        Assert.Equal(1,requests);Assert.Equal(60,api.ReasoningTokens);
        Assert.Contains("未发起网络请求",api.LastReviewUsage);
        Assert.True((await api.CompleteAsync([new(){Role="user",Content="test"}],[],null,default)).Ok);
        Assert.Equal(2,requests);
        api.BeginReviewRun();
        Assert.True((await api.ReviewAsync("check","source",[],default)).Ok);
        Assert.Equal(3,requests);
    }

    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>send(request);
    }
    [Fact]
    public async Task ShortOrNumericOptionLoss_StopsLocallyWithoutPaidCalls()
    {
        string source=Word();
        ReplaceSourceText(source,"<w:sectPr/>","""
            <w:p><w:r><w:t>1. Which answer is right?</w:t></w:r></w:p>
            <w:p><w:r><w:t>A. 25</w:t></w:r></w:p><w:p><w:r><w:t>B. 35</w:t></w:r></w:p>
            <w:p><w:r><w:t>C. 45</w:t></w:r></w:p><w:p><w:r><w:t>D. 55</w:t></w:r></w:p><w:sectPr/>
            """);
        var fake=new Fake(false,(_,_,_)=>throw new Exception("明确的选项缺失不应花钱询问 AI"));
        var paper=new ReadingPaper("Test","英语",[new("选择",[],[],[new("1","Which answer is right?",["A. 25","B. 35"],[],"","","")])]);
        var check=new ExamLessonReview(fake,Path.Combine(_root,"cache"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>check.VerifyOutputAsync(source,paper,_root,null,default));
        Assert.Equal(0,fake.Calls);
    }
    private static void ReplaceSourceText(string file,string before,string after)
    {
        using var zip=ZipFile.Open(file,ZipArchiveMode.Update);
        var entry=zip.GetEntry("word/document.xml")!;
        string text;
        using(var reader=new StreamReader(entry.Open())) text=reader.ReadToEnd();
        using var output=entry.Open();output.SetLength(0);
        using var writer=new StreamWriter(output);writer.Write(text.Replace(before,after));
    }
    private string Word()
    {
        string path=Path.Combine(_root,Guid.NewGuid()+".docx");
        using var zip=ZipFile.Open(path,ZipArchiveMode.Create);
        void Put(string name,string text)
        {using var writer=new StreamWriter(zip.CreateEntry(name).Open());writer.Write(text);}
        const string rel="http://schemas.openxmlformats.org/package/2006/relationships";
        const string office="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        Put("[Content_Types].xml","""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
            <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
            <Default Extension="png" ContentType="image/png"/>
            <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);
        Put("_rels/.rels",$"""<Relationships xmlns="{rel}"><Relationship Id="rId1" Type="{office}/officeDocument" Target="word/document.xml"/></Relationships>""");
        Put("word/_rels/document.xml.rels",$"""<Relationships xmlns="{rel}"><Relationship Id="rId1" Type="{office}/image" Target="media/a.png"/><Relationship Id="rId2" Type="{office}/image" Target="media/b.png"/></Relationships>""");
        Put("word/document.xml",$"""
            <w:document xmlns:w="{W}" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="{office}">
            <w:body><w:p><w:bookmarkStart w:id="900001" w:name="_cm_pdf_page_0001"/><w:r><w:t>第二节</w:t></w:r></w:p>
            <w:p><w:r><w:t xml:space="preserve">He 56 walks to sc</w:t></w:r><w:r><w:t>ho</w:t></w:r><w:r><w:t>l.</w:t></w:r></w:p>
            <w:p><w:r><w:drawing><a:blip r:embed="rId1"/></w:drawing></w:r></w:p>
            <w:p><w:r><w:drawing><a:blip r:embed="rId2"/></w:drawing></w:r></w:p>
            <w:sectPr/></w:body></w:document>
            """);
        foreach(var (name,bytes) in new[]{("a.png",Png1),("b.png",Png2)})
        {using var s=zip.CreateEntry("word/media/"+name).Open();s.Write(Convert.FromBase64String(bytes));}
        File.WriteAllBytes(Path.Combine(_root,"第0001页.png"),Convert.FromBase64String(Png1));
        return path;
    }
}

