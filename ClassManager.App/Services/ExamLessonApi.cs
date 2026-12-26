using System.IO;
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
    public int ReviewMaxOutputTokens { get; set; } = 6144;
    public int ReviewMaxRequests { get; set; } = 8;
    public bool ReviewReduceThinking { get; set; } = true;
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

public sealed class ExamLessonApi(ExamLessonProfile profile, HttpClient? client = null) : IAiChatService, IExamLessonReviewClient
{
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
        var payload = new Dictionary<string, object> { ["model"] = target.Model, ["stream"] = false, ["messages"] = messages };
        if (review)
        {
            bool openAiReasoning = System.Text.RegularExpressions.Regex.IsMatch(target.Model, @"^(?:gpt-5|o[134](?:-|$))",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            payload[openAiReasoning ? "max_completion_tokens" : "max_tokens"] = Math.Clamp(profile.ReviewMaxOutputTokens, 1024, 16384);
            if (profile.ReviewReduceThinking)
            {
                if (target.Model.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                    target.Model.StartsWith("kimi-", StringComparison.OrdinalIgnoreCase))
                    payload["thinking"] = new { type = "disabled" };
                else if (target.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase))
                    payload["enable_thinking"] = false;
                else if (openAiReasoning) payload["reasoning_effort"] = "low";
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint())
        {
            Content = JsonContent.Create(payload)
        };
        if (target.Key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);
        static AiTurnResult Failure(string message) => new() { Error = message };
        try
        {
            Calls++;
            if (review) LastReviewUsage = $"模型 {target.Model}，输出预算 {Math.Clamp(profile.ReviewMaxOutputTokens, 1024, 16384)} tokens";
            using var response = await (client ?? Direct).SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failure($"个人课件接口返回 HTTP {(int)response.StatusCode}，请检查地址、模型、密钥和余额。");
            using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var root = result.RootElement;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var input) && input.TryGetInt64(out long i)) InputTokens += i;
                if (usage.TryGetProperty("completion_tokens", out var output) && output.TryGetInt64(out long o)) OutputTokens += o;
                long reasoning = 0;
                bool hasReasoning = false;
                if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
                    details.TryGetProperty("reasoning_tokens", out var thinking) && thinking.TryGetInt64(out var r))
                { reasoning = r; hasReasoning = true; }
                ReasoningTokens += reasoning;
                if (review) LastReviewUsage += $"，本次输入 {(input.ValueKind == JsonValueKind.Number ? input.ToString() : "未报告")}，输出 {(output.ValueKind == JsonValueKind.Number ? output.ToString() : "未报告")}，思考 {(hasReasoning ? reasoning.ToString() : "未报告")}（思考计入输出，不重复相加）";
            }
            var choice = root.GetProperty("choices")[0];
            var text = choice.GetProperty("message").GetProperty("content").GetString();
            var finish = choice.TryGetProperty("finish_reason", out var reason) ? reason.GetString() : null;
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

