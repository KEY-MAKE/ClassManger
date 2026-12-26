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
    public void LessonProfile_Defaults_Are_16384_output_24_requests_and_thinking_enabled()
    {
        var profile = new ExamLessonProfile();

        Assert.Equal(16384, profile.ReviewMaxOutputTokens);
        Assert.Equal(24, profile.ReviewMaxRequests);
        Assert.False(profile.ReviewReduceThinking);   // 默认保留深度思考（不发送关闭思考）
    }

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
        var handler = new Fake("bad", HttpStatusCode.BadRequest);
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

    /// <summary>按脚本依次返回状态码（最后一个状态重复），可带 Retry-After 头。</summary>
    private sealed class RetryFake(string output, HttpStatusCode[] codes, string? retryAfter = null) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var index = Math.Min(Requests, codes.Length - 1);
            Requests++;

            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = output }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 5 }
            });
            var response = new HttpResponseMessage(codes[index]) { Content = new StringContent(body) };
            if (retryAfter is not null)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Review_429_is_retried_with_backoff_then_succeeds()
    {
        var handler = new RetryFake("{\"x\":1}", new[]
        {
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.OK,
        });
        var delays = new List<TimeSpan>();
        using var http = new HttpClient(handler);
        var api = new ExamLessonApi(Demo(), http, (wait, _) => { delays.Add(wait); return Task.CompletedTask; });
        api.BeginReviewRun();

        var result = await api.ReviewAsync("sys", "user", Array.Empty<LessonReviewImage>(), default);

        Assert.True(result.Ok);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(2, delays.Count);
        Assert.InRange(delays[0].TotalSeconds, 2.0, 2.7);
        Assert.InRange(delays[1].TotalSeconds, 4.0, 4.7);
        Assert.Contains("429", api.LastReviewUsage);
    }

    [Fact]
    public async Task Review_429_honors_retry_after_header()
    {
        var handler = new RetryFake("{}", new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.OK }, "3");
        var delays = new List<TimeSpan>();
        using var http = new HttpClient(handler);
        var api = new ExamLessonApi(Demo(), http, (wait, _) => { delays.Add(wait); return Task.CompletedTask; });
        api.BeginReviewRun();

        var result = await api.ReviewAsync("sys", "user", Array.Empty<LessonReviewImage>(), default);

        Assert.True(result.Ok);
        Assert.Equal(2, handler.Requests);
        Assert.Single(delays);
        Assert.InRange(delays[0].TotalSeconds, 3.0, 3.6);
    }

    [Fact]
    public async Task Review_429_gives_up_after_five_retries_with_clear_error()
    {
        var handler = new RetryFake("x", new[] { HttpStatusCode.TooManyRequests });
        var delays = new List<TimeSpan>();
        using var http = new HttpClient(handler);
        var api = new ExamLessonApi(Demo(), http, (wait, _) => { delays.Add(wait); return Task.CompletedTask; });
        api.BeginReviewRun();

        var result = await api.ReviewAsync("sys", "user", Array.Empty<LessonReviewImage>(), default);

        Assert.False(result.Ok);
        Assert.Contains("429", result.Error);
        Assert.Contains("重试", result.Error);
        Assert.Equal(6, handler.Requests);   // 1 次初次 + 5 次重试
        Assert.Equal(5, delays.Count);
        Assert.Equal(1, api.ReviewRequestsUsed);   // 限流重试不额外扣核对预算
    }

    [Fact]
    public async Task Review_429_after_retries_stops_further_billable_groups()
    {
        var handler = new RetryFake("x", new[] { HttpStatusCode.TooManyRequests });
        using var http = new HttpClient(handler);
        var api = new ExamLessonApi(Demo(), http, (_, _) => Task.CompletedTask);
        var service = new ExamLessonNotes(api);

        var result = await service.EnrichAsync(ExamLessonSample.Create(), "英语", null, default);

        Assert.Equal(ExamLessonSample.Create().Groups.Count, result.Groups.Count);
        Assert.Equal(6, handler.Requests);
    }

    /// <summary>第一次回「思考吃满预算」的 length（content 空），第二次回正常答案。</summary>
    private sealed class ThinkingFake : HttpMessageHandler
    {
        public int Requests;
        public readonly List<string> Bodies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));

            var body = Requests == 1
                ? JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = "" }, finish_reason = "length" } },
                    usage = new { prompt_tokens = 100, completion_tokens = 6144, completion_tokens_details = new { reasoning_tokens = 6144 } }
                })
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = "{\"ok\":true}" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 100, completion_tokens = 20, completion_tokens_details = new { reasoning_tokens = 0 } }
                });

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    [Fact]
    public async Task Review_auto_disables_thinking_when_length_is_eaten_by_reasoning()
    {
        var handler = new ThinkingFake();
        using var http = new HttpClient(handler);
        var profile = Demo();
        profile.Model = "deepseek-v4.1-flash-1214";
        profile.ReviewReduceThinking = false;   // 用户没开「优先关闭思考」；1214 默认思考
        var api = new ExamLessonApi(profile, http, (_, _) => Task.CompletedTask);
        api.BeginReviewRun();

        var result = await api.ReviewAsync("sys", "user", Array.Empty<LessonReviewImage>(), default);

        Assert.True(result.Ok);
        Assert.Equal(2, handler.Requests);
        Assert.DoesNotContain("\"thinking\"", handler.Bodies[0]);
        Assert.Contains("\"thinking\"", handler.Bodies[1]);
        Assert.Contains("disabled", handler.Bodies[1]);
        Assert.Contains("自动关闭思考", api.LastReviewUsage);
    }
}
