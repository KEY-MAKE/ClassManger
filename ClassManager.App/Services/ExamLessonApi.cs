using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassManager.App.Models;

namespace ClassManager.App.Services;

/// <summary>课件专用配置。独立于办公助手，不读取、不轮换任何内置密钥。</summary>
public sealed class ExamLessonProfile
{
    public string Url { get; set; } = "https://api.deepseek.com/v1";
    public string Model { get; set; } = "";
    public string Key { get; set; } = "";
    public string VisionModel { get; set; } = "";
    public string VisionUrl { get; set; } = "";
    public string VisionKey { get; set; } = "";
    public int ReviewMaxOutputTokens { get; set; } = 16384;
    public int ReviewMaxRequests { get; set; } = 24;
    /// <summary>默认不关闭深度思考（保留模型思考）；勾选后才会发送关闭思考参数。</summary>
    public bool ReviewReduceThinking { get; set; } = false;
    public ExamLessonProfile VisionProfile() => new()
    {
        Model = VisionModel.Trim(),
        Url = string.IsNullOrWhiteSpace(VisionUrl) ? Url : VisionUrl,
        Key = string.IsNullOrWhiteSpace(VisionUrl) ? Key : VisionKey
    };
    public Uri Endpoint()
    {
        if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请填写 HTTPS 接口地址。本机服务可使用 http://localhost 或 127.0.0.1。");
        if (string.IsNullOrWhiteSpace(Model) || Model.Any(char.IsControl))
            throw new ArgumentException("请填写模型名称。");
        if ((!uri.IsLoopback && string.IsNullOrWhiteSpace(Key)) || Key.Any(c => c <= 32 || c >= 127))
            throw new ArgumentException("请填写有效的个人 API Key。");
        var url = uri.AbsoluteUri.TrimEnd('/');
        return new Uri(url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? url : url + "/chat/completions");
    }
}

public sealed class ExamLessonStore(string directory)
{
    private readonly string _file = Path.Combine(directory, "lesson-api.dat");
    public ExamLessonProfile? Load()
    {
        if (!File.Exists(_file)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_file), null, DataProtectionScope.CurrentUser);
            try
            {
                var profile = JsonSerializer.Deserialize<ExamLessonProfile>(bytes);
                profile?.Endpoint();
                return profile;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is IOException or JsonException or CryptographicException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    public void Save(ExamLessonProfile? profile)
    {
        if (profile == null) { File.Delete(_file); return; }
        profile.Endpoint();
        if (!string.IsNullOrWhiteSpace(profile.VisionModel)) profile.VisionProfile().Endpoint();
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile);
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, _file, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }
}

/// <summary>一次请求只使用配置的地址和模型。禁止重定向，不把密钥、接口响应或试卷内容写入日志。</summary>
public sealed record LessonReviewImage(string Label, string DataUrl);
public interface IExamLessonReviewClient
{
    bool CanSeeImages { get; }
    string CacheIdentity => GetType().FullName + ":" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    string LastReviewUsage => "";
    void BeginReviewRun() { }
    Task<AiTurnResult> ReviewAsync(string system, string content, IReadOnlyList<LessonReviewImage> images, CancellationToken ct);
}

public sealed class ExamLessonApi(ExamLessonProfile profile, HttpClient? client = null, Func<TimeSpan, CancellationToken, Task>? delay = null) : IAiChatService, IExamLessonReviewClient
{
    // 429 限流：书生等平台按分钟/秒限流，高峰期一次就 429。
    // 优先级：Retry-After 头 > 指数退避（2s → 4s → 8s … 最多 30s）；最多重试 5 次，加抖动避免同点撞车。
    private const int RateLimitMaxRetries = 5;
    private static readonly TimeSpan RateLimitBaseDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RateLimitMaxDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RateLimitRetryAfterCap = TimeSpan.FromSeconds(120);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay =
        delay ?? ((wait, token) => Task.Delay(wait, token));

    private DateTimeOffset _rateLimitedUntil = DateTimeOffset.MinValue;

    private static readonly HttpClient Direct = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromMinutes(3),
        MaxResponseContentBufferSize = 8_388_608
    };

    public string ModelName => profile.Model;
    public string PrimaryModel => profile.Model;
    public string LastUsedModel => profile.Model;
    public string ActiveKeyLabel => "课件个人接口";
    public IReadOnlyList<AiModelOption> AvailableModels => [];
    public string PreferredModel { get; set; } = profile.Model;
    public AiUsageTotals SessionUsage { get; } = new();
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public int Calls { get; private set; }
    public bool CanSeeImages => !string.IsNullOrWhiteSpace(profile.VisionModel);
    public string CacheIdentity => profile.Url + "|" + profile.Model + "|" + profile.VisionUrl + "|" + profile.VisionModel;
    public string LastReviewUsage { get; private set; } = "";
    public int ReviewRequestsUsed { get; private set; }
    public long ReasoningTokens { get; private set; }
    public void BeginReviewRun() { ReviewRequestsUsed = 0; LastReviewUsage = ""; }

    public Task<AiTurnResult> CompleteAsync(IReadOnlyList<AiMessage> history, IReadOnlyList<AiToolSpec> tools,
        IProgress<AiStreamUpdate>? stream, CancellationToken ct)
    {
        if (tools.Count > 0) throw new ArgumentException("课件请求不使用工具。");
        return SendAsync(profile, history.Select(m => new { role = m.Role, content = (object)m.Content }).ToArray(), ct);
    }

    public Task<AiTurnResult> ReviewAsync(string system, string content,
        IReadOnlyList<LessonReviewImage> images, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReviewRequestsUsed >= Math.Clamp(profile.ReviewMaxRequests, 1, 100))
        {
            LastReviewUsage = "本次核对请求预算已用完，未发起网络请求。";
            return Task.FromResult(new AiTurnResult { Error = "本次核对请求预算已用完。", FinishReason = "budget_exhausted" });
        }
        ReviewRequestsUsed++;
        if (images.Count == 0)
            return SendAsync(profile, new object[] { new { role="system", content=system }, new { role="user", content } }, ct, review: true);
        if (!CanSeeImages) throw new InvalidOperationException("图片核对需要在个人 API 中填写支持识图的模型。");
        var parts = new List<object> { new { type = "text", text = content } };
        foreach (var image in images)
        {
            if (!image.DataUrl.StartsWith("data:image/", StringComparison.Ordinal) || image.DataUrl.Length > 12_000_000)
                throw new ArgumentException("核对图片格式或大小不符合要求。");
            parts.Add(new { type = "text", text = image.Label });
            parts.Add(new { type = "image_url", image_url = new { url = image.DataUrl, detail = "high" } });
        }
        return SendAsync(profile.VisionProfile(),
            new object[] { new { role="system", content=(object)system }, new { role="user", content=(object)parts } }, ct, review: true);
    }

    private async Task<AiTurnResult> SendAsync(ExamLessonProfile target, object messages, CancellationToken ct, bool review = false)
    {
        ct.ThrowIfCancellationRequested();
        // 【核对专用】thinking 型模型（如 deepseek-v4.1-flash-1214）默认开思考，
        // 若关闭思考的选项没开，思考会把 max_tokens 全吃光 → content 为空 + length。
        // 捕获到这种情况时，自动改发一次「关闭思考」的请求恢复结果。
        var suppressThinking = review && profile.ReviewReduceThinking;
        var autoThinkingFallbackUsed = false;
        var rateLimitAttempt = 0;

        object BuildPayload(bool withThinkingSuppressed)
        {
            var payload = new Dictionary<string, object> { ["model"] = target.Model, ["stream"] = false, ["messages"] = messages };
            if (review)
            {
                bool openAiReasoning = System.Text.RegularExpressions.Regex.IsMatch(target.Model, @"^(?:gpt-5|o[134](?:-|$))",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                payload[openAiReasoning ? "max_completion_tokens" : "max_tokens"] = Math.Clamp(profile.ReviewMaxOutputTokens, 1024, 16384);
                if (withThinkingSuppressed)
                {
                    if (target.Model.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                        target.Model.StartsWith("kimi-", StringComparison.OrdinalIgnoreCase))
                        payload["thinking"] = new { type = "disabled" };
                    else if (target.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase))
                        payload["enable_thinking"] = false;
                    else if (openAiReasoning) payload["reasoning_effort"] = "low";
                }
                _ = openAiReasoning;
            }
            return payload;
        }
        static AiTurnResult Failure(string message) => new() { Error = message };

        Calls++;
        if (review) LastReviewUsage = $"模型 {target.Model}，输出预算 {Math.Clamp(profile.ReviewMaxOutputTokens, 1024, 16384)} tokens";

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await WaitForRateLimitAsync(ct).ConfigureAwait(false);

            // HttpRequestMessage / JsonContent 只能发一次，重试时每次新建
            using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint())
            {
                Content = JsonContent.Create(BuildPayload(suppressThinking))
            };
            if (target.Key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);

            try
            {
                using var response = await (client ?? Direct).SendAsync(request, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var wait = ResolveRateLimitDelay(response, rateLimitAttempt);

                    if (rateLimitAttempt >= RateLimitMaxRetries)
                    {
                        if (review) LastReviewUsage += $"；HTTP 429 限流，已重试 {rateLimitAttempt} 次仍未恢复";
                        return Failure($"个人课件接口返回 HTTP 429（请求过于频繁），已重试 {rateLimitAttempt} 次仍未恢复，请稍后再试。");
                    }

                    rateLimitAttempt++;
                    _rateLimitedUntil = DateTimeOffset.UtcNow + wait;
                    if (review) LastReviewUsage += $"；HTTP 429 限流，{wait.TotalSeconds:0.#} 秒后第 {rateLimitAttempt} 次重试";
                    continue;   // 下一轮循环开头 WaitForRateLimitAsync 统一等冷却（只等一次）
                }

                if (!response.IsSuccessStatusCode)
                    return Failure($"个人课件接口返回 HTTP {(int)response.StatusCode}，请检查地址、模型、密钥和余额。");

                using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                var root = result.RootElement;
                long completionReported = 0;
                long reasoningReported = 0;
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("prompt_tokens", out var input) && input.TryGetInt64(out long i)) InputTokens += i;
                    if (usage.TryGetProperty("completion_tokens", out var output) && output.TryGetInt64(out long o))
                    {
                        OutputTokens += o;
                        completionReported = o;
                    }
                    long reasoning = 0;
                    bool hasReasoning = false;
                    if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
                        details.TryGetProperty("reasoning_tokens", out var thinking) && thinking.TryGetInt64(out var r))
                    { reasoning = r; hasReasoning = true; }
                    ReasoningTokens += reasoning;
                    reasoningReported = reasoning;
                    if (review) LastReviewUsage += $"，本次输入 {(input.ValueKind == JsonValueKind.Number ? input.ToString() : "未报告")}，输出 {(output.ValueKind == JsonValueKind.Number ? output.ToString() : "未报告")}，思考 {(hasReasoning ? reasoning.ToString() : "未报告")}（思考计入输出，不重复相加）";
                }
                var choice = root.GetProperty("choices")[0];
                var text = choice.GetProperty("message").GetProperty("content").GetString();
                var finish = choice.TryGetProperty("finish_reason", out var reason) ? reason.GetString() : null;

                // 核对被截断且思考吃掉了大半输出预算 → 自动按「关闭思考」重发一次（最多一次）
                if (review && finish == "length" && !suppressThinking && !autoThinkingFallbackUsed
                    && CanSuppressThinking(target.Model)
                    && reasoningReported > 0 && reasoningReported * 2 >= completionReported)
                {
                    autoThinkingFallbackUsed = true;
                    suppressThinking = true;
                    LastReviewUsage += "；输出被思考占满（思考 " + reasoningReported + "/" + completionReported + "），自动关闭思考重试一次";
                    continue;
                }

                if (review) LastReviewUsage += "，结束原因 " + (finish ?? "未报告");
                return string.IsNullOrWhiteSpace(text) || finish is "length" or "content_filter"
                    ? new AiTurnResult { Error = finish == "length" ? "本次输出达到模型或核对预算上限，结果未完整返回。" : "个人课件接口未返回完整结果。",
                        Content = text ?? "", FinishReason = finish ?? "empty" }
                    : new AiTurnResult { Ok = true, Content = text, FinishReason = finish ?? "stop" };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Failure("个人课件接口超时。"); }
            catch (HttpRequestException) { return Failure("无法连接个人课件接口，请检查地址和网络。"); }
            catch (Exception ex) when (ex is KeyNotFoundException or JsonException or InvalidOperationException or IndexOutOfRangeException)
            { return Failure("个人接口响应格式异常，请使用兼容 OpenAI Chat Completions 的服务。"); }
        }
    }

    /// <summary>是否是已知可发送「关闭思考」参数的模型族（未知模型发参数可能被拒）。</summary>
    private static bool CanSuppressThinking(string model) =>
        model.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("kimi-", StringComparison.OrdinalIgnoreCase)
        || model.Contains("qwen3", StringComparison.OrdinalIgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(model, @"^(?:gpt-5|o[134](?:-|$))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>上一次被 429 后约定的冷却时间：后面的请求（例如下一批段落）先等它过去，避免连续撞限流。</summary>
    private async Task WaitForRateLimitAsync(CancellationToken ct)
    {
        var wait = _rateLimitedUntil - DateTimeOffset.UtcNow;
        _rateLimitedUntil = DateTimeOffset.MinValue;   // 冷却只消费一次，避免下一次尝试重复等待
        if (wait <= TimeSpan.Zero)
        {
            return;
        }

        if (wait > RateLimitRetryAfterCap)
        {
            wait = RateLimitRetryAfterCap;
        }

        await _delay(wait, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 429 之后等多久：优先听服务端 Retry-After（秒数或 HTTP 日期）；
    /// 没给就指数退避（2s → 4s → 8s → 16s → 30s），最后加一点随机抖动。
    /// </summary>
    private TimeSpan ResolveRateLimitDelay(HttpResponseMessage response, int attempt)
    {
        TimeSpan wait = TimeSpan.Zero;
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            wait = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            wait = date - DateTimeOffset.UtcNow;
        }

        if (wait <= TimeSpan.Zero)
        {
            wait = TimeSpan.FromMilliseconds(RateLimitBaseDelay.TotalMilliseconds * Math.Pow(2, attempt));
            wait = wait > RateLimitMaxDelay ? RateLimitMaxDelay : wait;
        }
        else if (wait > RateLimitRetryAfterCap)
        {
            wait = RateLimitRetryAfterCap;
        }

        return wait + TimeSpan.FromMilliseconds(Random.Shared.Next(150, 450));
    }
}
