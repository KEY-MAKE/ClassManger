using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ClassManager.App.Models;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

public sealed class ExamLessonTests
{
    private static ExamLessonProfile Demo() => new()
        { Url = "https://teacher.invalid/v1", Model = "example", Key = "dummy-lesson-test-only" };

    [Fact]
    public void Profile_EncryptedForCurrentUser_DeletionAndBrokenDataAreSafe()
    {
        var folder = Directory.CreateTempSubdirectory("lesson-profile-");
        try
        {
            var store = new ExamLessonStore(folder.FullName);
            var profile = Demo();
            store.Save(profile);
            var file = Assert.Single(folder.GetFiles()).FullName;
            Assert.DoesNotContain(profile.Key, Encoding.UTF8.GetString(File.ReadAllBytes(file)));
            Assert.Equal(profile.Key, store.Load()!.Key);
            File.WriteAllText(file, "broken");
            Assert.Null(store.Load());
            store.Save(null);
            Assert.Empty(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("http://teacher.invalid")]
    [InlineData("https://user@teacher.invalid/v1")]
    [InlineData("file:///example")]
    [InlineData("https://teacher.invalid/v1?key=no")]
    public void NonSecureOrAmbiguousUrlIsRejected(string url)
    {
        var profile = Demo();
        profile.Url = url;
        Assert.Throws<ArgumentException>(() => profile.Endpoint());
    }

    [Fact]
    public void LocalhostDoesNotRequireKeyOrDuplicateEndpoint()
    {
        var local = new ExamLessonProfile { Url = "http://localhost:5000/v1/chat/completions/", Model = "local" };
        Assert.Equal("http://localhost:5000/v1/chat/completions", local.Endpoint().AbsoluteUri);
    }

    private sealed class Fake(string output, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal("https://teacher.invalid/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer dummy-lesson-test-only", request.Headers.Authorization?.ToString());
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("dummy-lesson", body);
            Assert.DoesNotContain("data:image", body);
            return new HttpResponseMessage(code)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = output }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 120, completion_tokens = 32 }
                }))
            };
        }
    }

    [Fact]
    public async Task Enrichment_VerifiesQuotes_ReusesGroups_AndNeverSubstitutesTheAnswer()
    {
        var handler = new Fake("""
          {"Translations":[],"Words":[{"Word":"birds","Context":"鸟"},{"Word":"unrelated","Context":"x"}],
           "Sentences":[],"Questions":[{"Number":"21","Quote":"this quote does not exist","Answer":"D","Reason":"reason"},
           {"Number":"22","Quote":"For the next six weeks we kept a record.","Reason":"ok"},{"Number":"99"}]}
          """);
        using var http = new HttpClient(handler);
        var api = new ExamLessonApi(Demo(), http);
        var service = new ExamLessonNotes(api);
        var original = ExamLessonSample.Create();
        var input = original with { Groups = [original.Groups[0] with { Notes = null }] };
        var result = await service.EnrichAsync(input, "英语", null, default);
        var notes = Assert.Single(result.Groups).Notes!;
        Assert.Single(notes.Words);
        Assert.Equal(2, notes.Questions.Count);
        Assert.Empty(notes.Questions[0].Quote);
        Assert.NotEmpty(notes.Questions[1].Quote);
        Assert.Equal("B", result.Groups[0].Questions[0].Answer);
        await service.EnrichAsync(input, "英语", null, default);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(120, api.InputTokens);
        Assert.Equal(32, api.OutputTokens);
    }

    [Fact]
    public async Task FailedCall_StopsFurtherBillableGroups_AndKeepsThePaper()
    {
        var handler = new Fake("bad", HttpStatusCode.TooManyRequests);
        using var http = new HttpClient(handler);
        var service = new ExamLessonNotes(new ExamLessonApi(Demo(), http));
        var paper = ExamLessonSample.Create();
        var result = await service.EnrichAsync(paper, "英语", null, default);
        Assert.Equal(paper.Groups.Count, result.Groups.Count);
        Assert.Equal(1, handler.Requests);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.EnrichAsync(paper, "英语", null, new CancellationToken(true)));
    }

    [Fact]
    public void NoAnswers_DoesNotExportLessonHints_OrSourcePaths()
    {
        var folder = Directory.CreateTempSubdirectory("lesson-publish-");
        try
        {
            var file = Path.Combine(folder.FullName, "demo.pptx");
            ExamReadingWriter.Write(ExamLessonSample.Create(), new() { OutputPath = file, SkipAnswer = true });
            string html = File.ReadAllText(ExamReadingWriter.ScrollPath(file));
            Assert.DoesNotContain("easier to see " + @"\u8868", html);
            Assert.Contains(@"""Notes"":null", html);
            Assert.Contains(@"""reflection"":[", html);
            Assert.DoesNotContain(folder.FullName, html);
            Assert.DoesNotContain("api.deepseek.com", html);
        }
        finally { folder.Delete(true); }
    }
}
