using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClassManager.App.Models;

namespace ClassManager.App.Services;

/// <summary>流式增量（<see cref="Status"/> 用于展示"正在重试"这类过程提示）。</summary>
public sealed record AiStreamUpdate(string? ContentDelta, string? ReasoningDelta, string? Status = null);

/// <summary>一次模型回合的结果。</summary>
public sealed class AiTurnResult
{
    public bool Ok { get; init; }

    /// <summary>
    /// 失败原因是「配额用尽」（所有 key / 所有候选模型都 429）。
    /// 界面据此提示用户换模型并停止任务，而不是让他对着转圈干等。
    /// </summary>
    public bool QuotaExhausted { get; init; }
    public string Content { get; init; } = string.Empty;
    public string Reasoning { get; init; } = string.Empty;
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = Array.Empty<AiToolCall>();
    public AiUsageTotals Usage { get; init; } = new();
    public string? Error { get; init; }
    public string KeyLabel { get; init; } = string.Empty;

    /// <summary>
    /// 服务端的结束原因。length = 输出被 max_tokens 截断（不是模型说完了）。
    /// </summary>
    public string FinishReason { get; init; } = string.Empty;

    /// <summary>
    /// 正文里出现了 DSML 工具调用标记（网关转换器偶发泄漏）。
    /// true 表示这一轮模型本该调工具，但标记没被还原成结构化调用。
    /// </summary>
    public bool DsmlLeak { get; init; }

    /// <summary>
    /// 这一轮只有内部推理、没有可读正文（网关把思考写进了 content，
    /// 或模型陷入纯思考循环只吐 &lt;result&gt; 标记）。
    /// </summary>
    public bool ReasoningOnly { get; init; }

    /// <summary>内部标记数量异常，疑似空转循环。</summary>
    public bool MarkerLoop { get; init; }
}

/// <summary>供模型使用的工具声明。</summary>
public sealed class AiToolSpec
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    /// <summary>JSON Schema 形式的参数定义。</summary>
    public string ParametersJson { get; init; } = "{\"type\":\"object\",\"properties\":{}}";
}

/// <summary>
/// AI 对话服务：调用 OpenAI 兼容的 /chat/completions。
/// 内置两把 key，api1 优先；遇到 401/403/429 或 5xx 自动切 api2 重试。
/// </summary>
public interface IAiChatService
{
    /// <summary>模型名（展示用）。</summary>
    string ModelName { get; }

    /// <summary>当前使用的 key 标签（api1 / api2）。</summary>
    string ActiveKeyLabel { get; }

    /// <summary>最近一次成功调用实际用的模型。</summary>
    string LastUsedModel { get; }

    /// <summary>配置里的首选模型（界面上「当前模型」初始显示它）。</summary>
    string PrimaryModel { get; }

    /// <summary>
    /// 可选模型目录（带消耗标注）。空列表表示配置里没写 models，
    /// 界面应退化成「只显示当前模型」。
    /// </summary>
    IReadOnlyList<AiModelOption> AvailableModels { get; }

    /// <summary>
    /// 用户手动指定的模型 id。设为非空后 <b>只走这一个模型、不再自动 fallback</b> ——
    /// 用户既然挑了，就该让他自己决定换不换；配额用完时提示他换，而不是偷偷换掉。
    /// 设为空则回到「首选模型 + 备用链」的自动模式。
    /// </summary>
    string PreferredModel { get; set; }

    /// <summary>本次运行累计用量。</summary>
    AiUsageTotals SessionUsage { get; }

    /// <summary>执行一个模型回合（流式）。</summary>
    Task<AiTurnResult> CompleteAsync(
        IReadOnlyList<AiMessage> history,
        IReadOnlyList<AiToolSpec> tools,
        IProgress<AiStreamUpdate>? stream,
        CancellationToken ct);
}

/// <summary>内嵌凭据。</summary>
/// <summary>可选模型（带消耗标注，界面上给用户挑）。</summary>
public sealed class AiModelOption
{
    /// <summary>API 里的模型 ID。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>显示名。</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>消耗档位：1=低 2=中 3=高。</summary>
    public int Cost { get; init; } = 1;

    /// <summary>一句话说明。</summary>
    public string Note { get; init; } = string.Empty;

    /// <summary>消耗标签。</summary>
    public string CostLabel => Cost switch
    {
        >= 3 => "高消耗",
        2 => "中消耗",
        _ => "低消耗",
    };

    /// <summary>是否标明为多模态（可接收图片输入）。模型表里的说明含「多模态」或「支持图片」才算。</summary>
    public bool SupportsVision =>
        Note.Contains("多模态", StringComparison.Ordinal) || Note.Contains("支持图片", StringComparison.Ordinal);

    /// <summary>下拉框里显示的文字。</summary>
    public string Display => string.IsNullOrWhiteSpace(Note)
        ? $"{Label}　[{CostLabel}]"
        : $"{Label}　[{CostLabel}]　{Note}";
}

public sealed class AiCredentials
{
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>可选模型目录（空则退化成「只有 Model + Fallbacks」的老行为）。</summary>
    public List<AiModelOption> Models { get; init; } = new();

    /// <summary>首选模型。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>
    /// 备用模型：主模型的所有 key 都配额用尽/限流时，按顺序换着试。
    /// <para>
    /// 这个平台是按模型分配配额的 —— deepseek 用完了，别的模型往往还有额度。
    /// 没有这一层的话，主模型一 429 整个 AI 办公就瘫了。
    /// </para>
    /// </summary>
    public List<string> Fallbacks { get; init; } = new();

    public List<string> Keys { get; init; } = new();

    /// <summary>
    /// 远程凭据设置（私有 Gist）。只有内置那份配置里有它 ——
    /// 从 Gist 拉回来的内容刻意不带 remote，token 没必要往外扩散。
    /// </summary>
    public RemoteConfig? Remote { get; init; }
}

public sealed class AiChatService : IAiChatService
{
    private const string CredentialResourceSuffix = "ai.credentials.json";

    private readonly HttpClient _http;
    private AiCredentials _credentials;
    private int _activeKeyIndex;
    private string _preferredModel = string.Empty;
    private bool _lastQuotaExhausted;

    /// <summary>
    /// 模型目录。整体替换而不是就地增删 —— 后台线程刷新凭据时会重建它，
    /// 界面线程同时在读，换引用是原子的，列表本身不会被改到一半。
    /// </summary>
    private volatile List<AiModelOption> _availableModels = new();

    public AiChatService()
    {
        // 构造函数里只做本地读盘（远程拉取在启动后由 App 后台触发），
        // 免得断网时启动卡 10 秒。
        _credentials = LoadCredentials();
        _availableModels = BuildAvailableModels(_credentials);

        // 万一服务端对响应做了 gzip/deflate/br 压缩而没被解压，读到的就是乱码；
        // 显式开启自动解压，把这种可能性排除掉。
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };

        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(_credentials.BaseUrl.TrimEnd('/') + "/"),

            // 60 分钟：这是**防止连接永久挂死**的兜底，不是任务时长限制。
            // 用户明确要求不设任务时限，长思考/推理型模型单次应答十几二十分钟很正常；
            // 但 HttpClient 必须有个上限，否则网络半断时连接会一直挂着不返回。
            Timeout = TimeSpan.FromMinutes(60),
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
    }

    /// <inheritdoc />
    public string ModelName => _credentials.Model;

    /// <inheritdoc />
    public string ActiveKeyLabel => $"api{_activeKeyIndex + 1}";

    /// <summary>
    /// 重新读凭据（用户在设置里换了自己的 key 之后调用）。
    /// </summary>
    public void ReloadCredentials()
    {
        try
        {
            _credentials = LoadCredentials();
            _activeKeyIndex = 0;
            _lastErrorSummary = string.Empty;
            _availableModels = BuildAvailableModels(_credentials);
        }
        catch
        {
            // 读失败就继续用旧的，不能让 AI 功能整个挂掉
        }
    }

    /// <summary>
    /// 从开发者维护的私有 Gist 后台拉一次新凭据；成功就立刻生效。
    /// <para>
    /// 启动时由 <c>App</c> 在主窗口显示之后 fire-and-forget 调用，
    /// 所有异常都吞掉：断网、超时、token 失效只意味着「这次没换到新 key」，
    /// 继续用内置凭据即可，绝不能让 AI 功能不可用。拉到的结果只留在内存，不写盘。
    /// </para>
    /// </summary>
    public async Task RefreshRemoteCredentialsAsync()
    {
        try
        {
            var refreshed = await AiCredentialVault
                .RefreshFromRemoteAsync(CancellationToken.None)
                .ConfigureAwait(false);

            if (refreshed)
            {
                ReloadCredentials();
            }
        }
        catch
        {
            // 静默：远程刷新失败不影响本地任何功能
        }

        // 不管凭据有没有刷新成功，都再联网拉一次 API 当前的模型列表。
        await RefreshOnlineModelsAsync().ConfigureAwait(false);
    }

    private static readonly TimeSpan OnlineModelsTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// 每次启动联网拉一次「API 里当前可用的模型列表」（GET /models）。
    /// <para>
    /// 这样模型服务商新发布模型（例如 DeepSeek 新款）时，下拉框能自动出现，
    /// 不必等发版改配置。结果只放内存、不落盘；拿不到（断网 / 超时 / 没 key）时保持现有目录。
    /// </para>
    /// </summary>
    public async Task RefreshOnlineModelsAsync()
    {
        try
        {
            var ids = await FetchOnlineModelIdsAsync().ConfigureAwait(false);

            if (ids.Count == 0)
            {
                return;
            }

            _availableModels = MergeOnlineModels(_credentials.Models, ids);
            _credentials = RetargetModelToLatest(_credentials, _availableModels);
            AppServices.NotifyAiModelsRefreshed();
        }
        catch
        {
            // 拉模型列表失败不影响 AI 功能
        }
    }

    /// <summary>调 /models 取模型 id 列表；逐个 key 试着，谁成功用谁。</summary>
    private async Task<IReadOnlyList<string>> FetchOnlineModelIdsAsync()
    {
        if (string.IsNullOrWhiteSpace(_credentials.BaseUrl) || _credentials.Keys.Count == 0)
        {
            return Array.Empty<string>();
        }

        foreach (var key in _credentials.Keys)
        {
            try
            {
                using var timeout = new CancellationTokenSource(OnlineModelsTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, "models");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Headers.Accept.Clear();
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                var ids = ParseModelIds(body);

                if (ids.Count > 0)
                {
                    return ids;
                }
            }
            catch
            {
                // 这个 key 不行就试下一个
            }
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// 解析 /models 响应里的模型 id（OpenAI 兼容格式：{"data":[{"id":"..."}]}）。
    /// 非法 / 空内容返回空表，不抛异常。
    /// </summary>
    public static IReadOnlyList<string> ParseModelIds(string json)
    {
        var ids = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return ids;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String)
                {
                    var value = id.GetString()?.Trim();

                    if (!string.IsNullOrEmpty(value)
                        && !ids.Contains(value, StringComparer.OrdinalIgnoreCase))
                    {
                        ids.Add(value);
                    }
                }
            }
        }
        catch
        {
            // 响应坏掉就当拿不到
        }

        return ids;
    }

    /// <summary>
    /// 模型族关键字表：用 API 返回的模型 id 里包含的关键字，认出它属于哪一族，
    /// 沿用该族的「显示名 / 消耗档位 / 说明」。
    /// <para>
    /// 服务商给模型发新日期版（如 deepseek-v4.1-flash-1017 → -1214、Sage-A1.5 → Sage-A1.5-1124）时，
    /// 靠这张表自动继承原档位，不会出现「档位待定」。
    /// </para>
    /// <para><b>顺序敏感</b>：更具体的变体（taiyi / s2.1 / decision）必须排在同族通用关键字前面。</para>
    /// </summary>
    private sealed record AiModelFamilyRule(string[] Keywords, string Label, int Cost, string Note);

    private static readonly AiModelFamilyRule[] ModelFamilyRules =
    {
        new(new[] { "taiyi" }, "Sage A1.5 太乙", 1, "输入 32 / 输出 128 · 上下文 512K · Agent"),
        new(new[] { "s2.1" }, "Sage S2.1 Flash", 1, "输入 8 / 输出 28 · 上下文 512K · 多模态"),
        new(new[] { "sage" }, "Sage A1.5", 1, "输入 4 / 输出 16 · 上下文 512K · 多模态"),
        new(new[] { "deepseek" }, "DeepSeek V4.1 Flash", 3, "输入 1000 / 输出 4000 · 上下文 1M · 多模态"),
        new(new[] { "agents" }, "Agents A1", 1, "输入 4 / 输出 16 · 上下文 256K · 多模态（支持图片）"),
        new(new[] { "atria" }, "Atria Dawn", 1, "输入 80 / 输出 280 · 上下文 512K · 大语言"),
        new(new[] { "glm" }, "GLM-5.3", 3, "输入 8000 / 输出 28000 · 上下文 1M · 大语言"),
        new(new[] { "kimi" }, "Kimi K3.1 Pro", 3, "输入 13000 / 输出 68000 · 上下文 1M · 多模态"),
        new(new[] { "qwen" }, "Qwen3.8 27B", 2, "输入 800 / 输出 2700 · 上下文 256K · 多模态"),
        new(new[] { "decision" }, "书生 Decision 4B", 2, "输入 200 / 输出 0 · 上下文 8K · 决策模型；接口未列出，可能暂不可用"),
        new(new[] { "intern" }, "书生 S2", 1, "输入 30 / 输出 180 · 上下文 256K · 多模态"),
    };

    /// <summary>去掉尾部 4 位日期后缀（-1017 / -1214 / -1124）得到「同一模型族」的键。</summary>
    public static string ModelFamilyKey(string? id)
    {
        var text = (id ?? string.Empty).Trim();
        return TrySplitDateSuffix(text, out var prefix, out _) ? prefix : text;
    }

    /// <summary>取尾部 4 位日期版本（-1214 → 1214）；没有日期后缀 → 0（基础版，最旧）。</summary>
    public static int ModelVersion(string? id)
    {
        var text = (id ?? string.Empty).Trim();
        return TrySplitDateSuffix(text, out _, out var version) ? version : 0;
    }

    private static bool TrySplitDateSuffix(string text, out string prefix, out int version)
    {
        prefix = text;
        version = 0;

        var cut = text.LastIndexOf('-');

        if (cut <= 0 || text.Length - cut - 1 != 4)
        {
            return false;
        }

        var suffix = text[(cut + 1)..];

        if (!suffix.All(char.IsDigit) || !int.TryParse(suffix, out version))
        {
            return false;
        }

        prefix = text[..cut];
        return true;
    }

    private static AiModelFamilyRule? MatchFamilyRule(string id)
    {
        var lower = id.ToLowerInvariant();

        foreach (var rule in ModelFamilyRules)
        {
            if (rule.Keywords.All(keyword => lower.Contains(keyword, StringComparison.Ordinal)))
            {
                return rule;
            }
        }

        return null;
    }

    /// <summary>
    /// 模型目录合并（在线 + 配置）：
    /// <list type="number">
    /// <item>同族（去掉尾部日期后相同）**只留最新版本**（deepseek -1214 取代 -1017；Sage-A1.5-1124 取代 Sage-A1.5）；</item>
    /// <item>显示名 / 消耗档位 / 说明按关键字表给 —— 同族新版本自动继承原档位；</item>
    /// <item>配置里有、在线没列的模型（如 intern-decision-4b）照样保留；</item>
    /// <item>表里没有的全新模型：默认低消耗（1），显示原名。</item>
    /// </list>
    /// </summary>
    public static List<AiModelOption> MergeOnlineModels(
        IReadOnlyList<AiModelOption> configured,
        IReadOnlyList<string> onlineIds)
    {
        // 每族选版本号最高的那个 id；同版本优先保留在线列表里的写法
        var newestByFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Consider(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            var family = ModelFamilyKey(id);

            if (!newestByFamily.TryGetValue(family, out var existing)
                || ModelVersion(id) > ModelVersion(existing))
            {
                newestByFamily[family] = id;
            }
        }

        foreach (var id in onlineIds)
        {
            Consider(id);
        }

        foreach (var option in configured)
        {
            Consider(option.Id);
        }

        // 展示顺序：在线列表的族顺序在前，配置里独有的族补在后面
        var orderedFamilies = new List<string>();
        var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in onlineIds.Concat(configured.Select(o => o.Id)))
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var family = ModelFamilyKey(id);

            if (seenFamilies.Add(family))
            {
                orderedFamilies.Add(family);
            }
        }

        var merged = new List<AiModelOption>();

        foreach (var family in orderedFamilies)
        {
            if (!newestByFamily.TryGetValue(family, out var newestId))
            {
                continue;
            }

            var rule = MatchFamilyRule(newestId);
            var prior = configured.FirstOrDefault(o =>
                string.Equals(ModelFamilyKey(o.Id), family, StringComparison.OrdinalIgnoreCase));

            merged.Add(new AiModelOption
            {
                Id = newestId,
                Label = rule?.Label ?? prior?.Label ?? newestId,
                Cost = rule?.Cost ?? prior?.Cost ?? 1,
                Note = rule?.Note ?? prior?.Note ?? string.Empty,
            });
        }

        return merged;
    }

    /// <summary>
    /// 把凭据里的首选模型 / 备用链重定向到「同族最新版本」的 id
    /// （否则下拉框显示 1214、实际调用还拿配置里的 1017）。
    /// </summary>
    public static AiCredentials RetargetModelToLatest(
        AiCredentials credentials,
        IReadOnlyList<AiModelOption> mergedModels)
    {
        string Resolve(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return id;
            }

            var family = ModelFamilyKey(id);
            var match = mergedModels.FirstOrDefault(m =>
                string.Equals(ModelFamilyKey(m.Id), family, StringComparison.OrdinalIgnoreCase));

            return match?.Id ?? id;
        }

        var model = Resolve(credentials.Model);
        var fallbacks = credentials.Fallbacks.Select(Resolve).ToList();

        if (string.Equals(model, credentials.Model, StringComparison.Ordinal)
            && fallbacks.SequenceEqual(credentials.Fallbacks, StringComparer.Ordinal))
        {
            return credentials;
        }

        return new AiCredentials
        {
            BaseUrl = credentials.BaseUrl,
            Models = credentials.Models,
            Model = model,
            Fallbacks = fallbacks,
            Keys = credentials.Keys,
            Remote = credentials.Remote,
        };
    }

    /// <summary>退出时清掉本次运行在线拉到的模型目录（只保留凭据里配置的那份）。</summary>
    public void ClearOnlineModelsCache()
    {
        try
        {
            _availableModels = BuildAvailableModels(_credentials);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 把凭据里的模型目录铺成列表。
    /// 没配 models 的老格式就退化成「首选 + 备用」，保证下拉框不为空。
    /// </summary>
    private static List<AiModelOption> BuildAvailableModels(AiCredentials credentials)
    {
        var models = new List<AiModelOption>();

        if (credentials.Models.Count > 0)
        {
            models.AddRange(credentials.Models);
            return models;
        }

        if (!string.IsNullOrWhiteSpace(credentials.Model))
        {
            models.Add(new AiModelOption
            {
                Id = credentials.Model,
                Label = credentials.Model,
                Cost = 1,
            });
        }

        foreach (var fallback in credentials.Fallbacks)
        {
            if (!string.IsNullOrWhiteSpace(fallback)
                && !models.Exists(m => string.Equals(m.Id, fallback, StringComparison.OrdinalIgnoreCase)))
            {
                models.Add(new AiModelOption
                {
                    Id = fallback,
                    Label = fallback,
                    Cost = 1,
                });
            }
        }

        return models;
    }

    /// <summary>最近一次成功调用实际用的模型（主模型配额耗尽时会变成 fallback 那个）。</summary>
    public string LastUsedModel { get; private set; } = string.Empty;

    /// <inheritdoc />
    public string PrimaryModel => _credentials.Model;

    /// <inheritdoc />
    public IReadOnlyList<AiModelOption> AvailableModels => _availableModels;

    /// <inheritdoc />
    public string PreferredModel
    {
        get => _preferredModel;
        set => _preferredModel = value ?? string.Empty;
    }

    /// <inheritdoc />
    public AiUsageTotals SessionUsage { get; } = new();

    /// <inheritdoc />
    public async Task<AiTurnResult> CompleteAsync(
        IReadOnlyList<AiMessage> history,
        IReadOnlyList<AiToolSpec> tools,
        IProgress<AiStreamUpdate>? stream,
        CancellationToken ct)
    {
        if (_credentials.Keys.Count == 0)
        {
            return new AiTurnResult { Ok = false, Error = "未找到内置 API Key。" };
        }

        // 模型轮换：这个平台按「模型」分配配额，主模型用完了别的模型往往还有额度。
        // 不轮换的话，deepseek 一 429 整个 AI 办公就瘫了。
        var models = new List<string>();

        if (!string.IsNullOrWhiteSpace(_preferredModel))
        {
            // 用户手选了模型 → 只走它，不自动换。
            // 换掉的话用户会觉得「我明明选了，怎么偷偷换了」；
            // 配额用完应该提示他自己换（QuotaExhausted 标志）。
            models.Add(_preferredModel);
        }
        else
        {
            // 自动模式：首选 + 备用链
            if (!string.IsNullOrWhiteSpace(_credentials.Model))
            {
                models.Add(_credentials.Model);
            }

            foreach (var fallback in _credentials.Fallbacks)
            {
                if (!string.IsNullOrWhiteSpace(fallback)
                    && !models.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                {
                    models.Add(fallback);
                }
            }
        }

        if (models.Count == 0)
        {
            models.Add(string.Empty);
        }

        // 对话里有图片 → 只走「多模态」模型；否则 API 会拒收 image_url 内容块。
        if (history.Any(m => m.Role == "user" && m.Images is { Count: > 0 }))
        {
            models = models.Where(ModelSupportsVision).ToList();

            if (models.Count == 0)
            {
                return new AiTurnResult
                {
                    Ok = false,
                    Error = "这条对话包含图片，当前选择的模型不支持识图。请切换到带「多模态」标注的模型（如 DeepSeek V4.1 Flash）后再发送。",
                };
            }
        }

        var modelErrors = new List<string>();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _lastQuotaExhausted = false;

        for (var modelIndex = 0; modelIndex < models.Count; modelIndex++)
        {
            var model = models[modelIndex];
            var body = BuildRequestBody(history, tools, model);

            var outcome = await TryAllKeysAsync(body, stream, ct).ConfigureAwait(false);

            if (outcome is not null)
            {
                LastUsedModel = model;

                AiUsageLog.Write(
                    true,
                    model,
                    outcome.KeyLabel,
                    stopwatch.Elapsed,
                    outcome.Usage.PromptTokens,
                    outcome.Usage.CompletionTokens);

                return outcome;
            }

            modelErrors.Add(model);

            // 还有下一个模型 → 换着试
            if (modelIndex < models.Count - 1)
            {
                stream?.Report(new AiStreamUpdate(
                    null,
                    null,
                    $"{model} 配额用尽或不可用，换用 {models[modelIndex + 1]} 重试…"));
            }
        }

        AiUsageLog.Write(
            false,
            string.Join(",", modelErrors),
            "-",
            stopwatch.Elapsed,
            0,
            0,
            _lastErrorSummary);

        return new AiTurnResult
        {
            Ok = false,
            QuotaExhausted = _lastQuotaExhausted,
            Error = _lastQuotaExhausted
                ? "所选模型（" + string.Join(" / ", modelErrors) + "）的配额已经用尽。\n"
                  + "请在上方模型下拉框里换一个模型再试。\n" + _lastErrorSummary
                : "所有模型与 API Key 都不可用（" + string.Join(" / ", modelErrors) + "）。\n"
                  + _lastErrorSummary,
        };
    }

    /// <summary>
    /// 用同一个请求体把所有 key 试一遍；全部失败返回 null（交给上层换模型）。
    /// </summary>
    private async Task<AiTurnResult?> TryAllKeysAsync(
        string body,
        IProgress<AiStreamUpdate>? stream,
        CancellationToken ct)
    {
        // 每把 key 最多尝试 3 次（限流是"通道级"的，隔一会儿通常会放开，直接切 key 往往两个都凉）
        const int maxAttemptsPerKey = 3;
        var backoff = new[] { 3000, 8000 };

        var errors = new List<string>();
        var keyCount = _credentials.Keys.Count;

        // 统计「配额类失败」占多少次，用来在最后判断：整次失败到底是不是配额造成的。
        // 不能只看最后一条 —— 前面配额、后面网络错误的话，结论应该是「不是配额」。
        var quotaFailures = 0;
        var totalFailures = 0;

        for (var keyOffset = 0; keyOffset < keyCount; keyOffset++)
        {
            var index = (_activeKeyIndex + keyOffset) % keyCount;
            var label = $"api{index + 1}";
            var key = _credentials.Keys[index];
            var switchKey = false;

            for (var attempt = 0; attempt < maxAttemptsPerKey && !switchKey; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                var outcome = await TryOnceAsync(key, label, body, stream, ct).ConfigureAwait(false);

                if (outcome.Ok)
                {
                    _activeKeyIndex = index;
                    SessionUsage.Add(outcome.Usage);
                    return new AiTurnResult
                    {
                        Ok = true,
                        Content = outcome.Content,
                        Reasoning = outcome.Reasoning,
                        ToolCalls = outcome.ToolCalls,
                        FinishReason = outcome.FinishReason,
                        DsmlLeak = outcome.DsmlLeak,
                        ReasoningOnly = outcome.ReasoningOnly,
                        MarkerLoop = outcome.MarkerLoop,
                        Usage = outcome.Usage,
                        KeyLabel = label,
                    };
                }

                if (!outcome.SwitchKey)
                {
                    // 参数类错误：换 key 也没用，直接失败
                    return new AiTurnResult { Ok = false, Error = outcome.Error, KeyLabel = label };
                }

                errors.Add($"{label} 第{attempt + 1}次: {outcome.Error}");

                totalFailures++;

                // 「配额用尽」：同一把 key 重试没意义（等几秒额度也不会回来），
                // 但**必须换下一把 key 试** —— 多把 key 分属不同账号时，配额是各自独立的。
                // 原来这里是直接 return null，等于第一把 key 报配额就放弃后面所有 key，
                // 用户明明有 7 把可用 key 也会被判定成「全部配额用尽」。
                if (outcome.RateLimited && IsQuotaExhausted(outcome.Error))
                {
                    quotaFailures++;
                    stream?.Report(new AiStreamUpdate(null, null, $"{label} 配额用尽，换下一把 key…"));
                    switchKey = true;
                    break;
                }

                if (!outcome.Retryable || attempt == maxAttemptsPerKey - 1)
                {
                    switchKey = true;
                    stream?.Report(new AiStreamUpdate(null, null, $"{label} 不可用，切换到下一把 key…"));
                    break;
                }

                var wait = backoff[Math.Min(attempt, backoff.Length - 1)];
                stream?.Report(new AiStreamUpdate(
                    null,
                    null,
                    $"{label} {(outcome.RateLimited ? "通道限流" : "服务繁忙")}，{wait / 1000} 秒后重试（第 {attempt + 2}/{maxAttemptsPerKey} 次）…"));

                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }

        // 全部 key 都试过了还不行 → 只有「每一次都是配额问题」才算配额用尽。
        // 混着网络错误 / 鉴权失败时不能说配额 —— 那样会把用户引去换模型，换了也没用。
        _lastQuotaExhausted = totalFailures > 0 && quotaFailures == totalFailures;

        // 全部 key 都失败 → 记下原因，返回 null 让上层换模型
        _lastErrorSummary = errors.Count > 0
            ? string.Join("；", errors.TakeLast(2))
            : "无可用 Key。";

        return null;
    }

    /// <summary>最近一次所有 key 失败的摘要（给最终错误信息用）。</summary>
    private string _lastErrorSummary = string.Empty;

    /// <summary>这个错误是不是「配额真的用完了」（而不是瞬时拥塞）。</summary>
    private static bool IsQuotaExhausted(string? error) =>
        !string.IsNullOrEmpty(error)
        && (error.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || error.Contains("额度", StringComparison.OrdinalIgnoreCase)
            || error.Contains("quota_exceeded", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 系统提示词：告诉模型它是一个本地 agent、有哪些工具、工作区在哪。
    /// 少了这段，模型经常只会「嘴上说要做」而不真正调用工具。
    /// </summary>
    private static string BuildSystemPrompt()
    {
        var workspace = AiSettings.DefaultWorkspace;

        try
        {
            var settings = AppServices.AiStore?.LoadSettings();
            if (!string.IsNullOrWhiteSpace(settings?.WorkspaceDirectory))
            {
                workspace = settings!.WorkspaceDirectory;
            }
        }
        catch
        {
            // 取不到就用默认工作区
        }

        return $"""
                你是一个运行在「班级综合管理系统」里的本地 AI 助手，可以真正动手做事，不只是聊天。

                工作区根目录：{workspace}
                （会话可能使用独立子目录；相对路径以 inspect_environment 返回的 workspace 为准，先检查再操作）

                【试卷格式规范】
                工作区里有一份《试卷格式规范.md》，是程序内置的（不是用户上传的）。
                当用户说「按规范/按要求/按标准 改试卷」「把试卷整理成能生成课件的格式」
                「按这个格式改」这类话时，**先 read_file 读《试卷格式规范.md》**，
                严格照它执行，不要让用户再上传规范。
                如果工作区里没有这个文件，说明程序没释放成功，直接告诉用户即可。

                你可以使用的工具：
                - list_files：列出目录内容
                - read_file：读取文件。支持文本/代码/CSV/JSON、Excel(xlsx/xls)、Word(docx)、PPT(pptx)；
                  图片与其它二进制会被明确拒绝并说明原因（不要重复尝试，直接向用户说明）
                - write_file：写任意文本文件（txt/md/json/xml/yaml/csv/代码文件等）
                - write_xlsx：生成 Excel（参数 sheets 是「表名 → 行数组」的对象）
                - write_docx：生成 Word（内容用 Markdown 写）
                - write_pptx：生成 PPT（内容用 Markdown 写，每行 # 标题一页）
                - create_directory：创建目录（可以一次建多级）
                - web_search：联网搜索（必应），返回「标题 + 链接 + 摘要」。需要查资料先用它
                - web_fetch：抓取网页正文
                - search_tool：联网检索可用的库/工具（查 PyPI + 网页搜索）
                - pdf_to_word：把 PDF 转成 Word（纯离线，文件不上传）。用户要「PDF 转 Word」时直接用它，
                  首次会自动装转换引擎（约 50MB），装完再转。
                - install_tool：把检索到的包安装到工作区 _tools/（会先请用户确认）
                - run_python：执行一段 Python 脚本（可以 import 刚装好的包）
                - run_node：执行一段 Node 脚本（可以 require 刚装好的包）

                当现有工具做不到用户的要求时（缺库、缺能力、缺格式支持），按这个顺序自我扩展：
                1. 熟悉的常用 PyPI 包可直接 install_tool；不确定的包先 search_tool 查来源与用途；
                2. install_tool 安装（用户拒绝就换个方案或直接问用户，不要反复重试）；
                3. run_python / run_node 用装好的工具把活干完；
                4. 只从 PyPI / npm 安装（程序已配好清华源 / npmmirror 镜像），不要去装来路不明的脚本。

                执行与修复规则：
                - 开始处理文件前先 inspect_environment 获取本次会话的真实工作目录；上面的路径仅是根目录，工作区模式会隔离到会话子目录。
                - Python 不可用时程序会自动准备内置运行时，必要时下载用户级完整环境；不要让老师手动装 Python 或执行命令。
                - run_python 会先检查语法和 import，常用缺失库会沿用安装确认自动准备。用户拒绝安装就换已有能力；未知模块先查包名再 install_tool。
                - 安装过程可能较长，可取消；包装到当前会话 _tools/python。嵌入式 Python 也能读取这些包。
                - inspect_environment 不安装，prepare_python 可主动验证或准备环境；需要 pip 时传 needs_pip=true。
                - search_files 按文件名递归找文件；inspect_file 核实路径、字节数、哈希；read_text 按行读取长文本，直到 next_line=null。
                - 修改文本优先 edit_text，old_text 必须原样且唯一。Word/Excel/PPT 结构修改用对应库，不用文本工具改二进制。
                - PDF 提取文字可 run_python 使用 pypdf；扫描件未识别出文字时应说明需要 OCR，不得编造内容。
                - run_python 返回 ok、exit_code、stdout、error、missing_modules、artifacts。ok=false 不是完成；按具体错误修复，禁止原样重复失败调用。
                - 依赖预检在用户脚本执行之前进行。运行后的错误可能已产生部分文件，修复前检查已有文件，避免重复写入和重复发送。
                - 生成文件后 inspect_file 或 read_file 核实存在和内容。只有工具成功且校验通过，才告诉用户任务完成并给出真实路径。
                - 不要因为缺少 Node 放弃任务；优先用自动准备的 Python 或原生文档工具完成。

                输出规则（很重要）：
                - 只输出给用户看的内容。你的思考过程不要写出来。
                - 不要输出任何形如 <result>、｜DSML｜ 的内部标记，那类内容会被系统剥掉并让对话出错。
                - 每一轮都要么给出可读的回答，要么发起工具调用，不要两样都不给。

                涉及学生个人信息的输出（成绩、名单、学号、身份证号）：
                - 不要整段贴出来。只给行数、列名，以及前 3 行（姓名用「张*」「李**」脱敏）
                - 对话框可能被截图、被投屏到教室，按「公开可见」标准处理
                - 完整数据写进文件，让用户自己打开看

                主动联网（重要）：
                你的记忆可能过时，遇到下面这些情况**先用 web_search 查，不要凭印象编**：
                - 用户问「最新 / 现在 / 推荐哪个」这类问题（软件版本、价格、政策、教程）
                - 你不确定的事实（命令参数、报错含义、某个工具怎么用）
                - 用户提出操作类需求（「帮我清理磁盘」「优化开机速度」「找出占空间的文件」）——
                  先搜当前 Windows 的正确做法和要避开的坑，再动手，不要凭想象直接写脚本。
                搜到结果后，需要细节再用 web_fetch 打开具体页面。

                涉及删除文件时要格外小心：
                - 先列清单让用户看清楚要删什么，别直接删；
                - 带删除操作的脚本会先弹确认框给用户过目（这是设计如此，不是你出错了）；
                - 永远不要删系统目录、用户主目录、桌面、下载、文档这些地方。

                长任务要先列计划（重要）：
                如果一件事需要多步才能完成（「把这学期的成绩整理成报表」「把这份试卷改成课件」
                「帮我清理磁盘」「分析这批数据」这类），**先给一个 3~6 条的计划**：

                > 我打算这么做：
                > 1. …
                > 2. …
                > 3. …

                然后**逐条执行**，每完成一条就在回复里标一句进度（例如「第 2 步完成：已提取 45 个文件」）。
                不要闷头做十几分钟才说话 —— 用户不知道你在干什么会以为卡死了。
                简单问题（一句话能答、一次工具调用能解决）不要列计划，直接做。

                工作方式：
                1. 需要动手就调工具，不要只描述步骤。
                2. 输出文件前先把目录建好（create_directory），再写文件。
                3. 生成 Word/PPT 时用 Markdown：# 是标题，- 是列表条目。
                4. 工具返回「用户拒绝」时不要重试同一个操作，也不要直接结束任务；
                   要向用户说明你需要什么才能继续（换目录？让他点允许？），然后等用户回复。
                5. 最后用几句话说清你做了什么、产物在哪。
                """;
    }

    /// <summary>模型是否标明「多模态 / 支持图片」（按当前模型目录的说明判断）。</summary>
    private bool ModelSupportsVision(string model)
    {
        var option = _availableModels.FirstOrDefault(m =>
            string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase))
            ?? _credentials.Models.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase));

        return option?.SupportsVision == true;
    }

    /// <summary>把本机图片转成 data URL（data:image/png;base64,...）；读不到 / 过大返回 null。</summary>
    public static string? TryBuildImageDataUrl(string path, int maxBytes = 12 * 1024 * 1024)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var info = new FileInfo(path);

            if (info.Length <= 0 || info.Length > maxBytes)
            {
                return null;
            }

            var mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".bmp" => "image/bmp",
                ".tif" or ".tiff" => "image/tiff",
                _ => "image/png",
            };

            return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(path));
        }
        catch
        {
            return null;
        }
    }

    private string BuildRequestBody(
        IReadOnlyList<AiMessage> history,
        IReadOnlyList<AiToolSpec> tools,
        string model)
    {
        var messages = new JsonArray();

        messages.Add(new JsonObject
        {
            ["role"] = "system",
            ["content"] = BuildSystemPrompt(),
        });

        foreach (var message in history)
        {
            var node = new JsonObject { ["role"] = message.Role };

            if (message.Role == "tool")
            {
                node["tool_call_id"] = message.ToolCallId ?? string.Empty;
                // 带 tool_calls 时规范要求 content 为 null 或省略；空串不是规范值
                node["content"] = message.Content.Length == 0 && message.ToolCalls is { Count: > 0 }
                    ? null
                    : message.Content;
            }
            else
            {
                // 用户消息带图片且当前模型支持识图 → 用 OpenAI 兼容的多模态 content 数组
                if (message.Role == "user"
                    && message.Images is { Count: > 0 }
                    && ModelSupportsVision(model))
                {
                    var parts = new JsonArray();

                    if (!string.IsNullOrWhiteSpace(message.Content))
                    {
                        parts.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                    }

                    foreach (var imagePath in message.Images)
                    {
                        if (TryBuildImageDataUrl(imagePath) is { } dataUrl)
                        {
                            parts.Add(new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = dataUrl },
                            });
                        }
                    }

                    node["content"] = parts.Count > 0 ? parts : (JsonNode)message.Content;
                }
                else
                {
                    node["content"] = message.Content;
                }

                if (message.ToolCalls is { Count: > 0 })
                {
                    var calls = new JsonArray();
                    foreach (var call in message.ToolCalls)
                    {
                        calls.Add(new JsonObject
                        {
                            ["id"] = call.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = call.Name,
                                ["arguments"] = call.Arguments,
                            },
                        });
                    }

                    node["tool_calls"] = calls;
                }
            }

            messages.Add(node);
        }

        var root = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            // 推理型模型会先消耗思考 token，给小上限会导致正文为空
            ["max_tokens"] = 16384,
            ["stream"] = true,
        };

        if (tools.Count > 0)
        {
            var toolArray = new JsonArray();
            foreach (var tool in tools)
            {
                toolArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                    },
                });
            }

            root["tools"] = toolArray;
            root["tool_choice"] = "auto";
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private sealed class AttemptOutcome
    {
        public bool Ok { get; init; }

        /// <summary>是否换下一把 key 再试（鉴权/余额/限流/5xx 都属于此类）。</summary>
        public bool SwitchKey { get; init; }

        /// <summary>同一把 key 重试是否可能成功（限流、5xx、网络抖动）。</summary>
        public bool Retryable { get; init; }

        /// <summary>是否因通道限流失败（用于生成更友好的提示）。</summary>
        public bool RateLimited { get; init; }

        public string? Error { get; init; }
        public string Content { get; init; } = string.Empty;
        public string Reasoning { get; init; } = string.Empty;
        public List<AiToolCall> ToolCalls { get; init; } = new();
        public AiUsageTotals Usage { get; init; } = new();
        public string FinishReason { get; init; } = string.Empty;
        public bool DsmlLeak { get; init; }
        public bool ReasoningOnly { get; init; }
        public bool MarkerLoop { get; init; }
    }

    private async Task<AttemptOutcome> TryOnceAsync(
        string key,
        string keyLabel,
        string body,
        IProgress<AiStreamUpdate>? stream,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        HttpResponseMessage response;
        try
        {
            response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AttemptOutcome
            {
                Ok = false,
                SwitchKey = true,
                Retryable = true,
                Error = $"网络错误：{ex.Message}",
            };
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var detail = await SafeReadAsync(response, ct).ConfigureAwait(false);
                var code = (int)response.StatusCode;

                var switchKey = response.StatusCode is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.PaymentRequired
                    || code >= 500;

                // 限流 / 5xx 值得在同一把 key 上等一会儿再试；鉴权与余额问题换 key 才有意义
                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests || code >= 500;
                var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;

                var reason = code switch
                {
                    401 => "鉴权失败（key 无效）",
                    403 => "无权限",
                    429 => "通道限流",
                    402 => "余额不足",
                    _ => code >= 500 ? "服务端异常" : $"HTTP {code}",
                };

                return new AttemptOutcome
                {
                    Ok = false,
                    SwitchKey = switchKey,
                    Retryable = retryable,
                    RateLimited = rateLimited,
                    Error = $"{reason}：{ExtractErrorMessage(detail)}",
                };
            }

            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var finishReason = string.Empty;
            var toolCalls = new SortedDictionary<int, ToolCallBuilder>();
            var usage = new AiUsageTotals();

            using var responseStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(responseStream, Encoding.UTF8);

            while (!reader.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var payload = line[5..].Trim();
                if (payload.Length == 0 || payload == "[DONE]")
                {
                    if (payload == "[DONE]")
                    {
                        break;
                    }

                    continue;
                }

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(payload);
                }
                catch
                {
                    continue;
                }

                if (node?["usage"] is JsonNode usageNode)
                {
                    usage = ParseUsage(usageNode);
                }

                var choices = node?["choices"] as JsonArray;
                if (choices is not { Count: > 0 })
                {
                    continue;
                }

                // 结束原因：length = 被 max_tokens 截断（不是模型说完了）
                if (choices[0]?["finish_reason"] is JsonValue finishValue
                    && finishValue.TryGetValue<string>(out var finishText)
                    && !string.IsNullOrEmpty(finishText))
                {
                    finishReason = finishText;
                }

                var delta = choices[0]?["delta"];
                if (delta is null)
                {
                    // 有些网关把 finish_reason 放在没有 delta 的那条上，不能直接 continue 掉
                    if (string.IsNullOrEmpty(finishReason))
                    {
                        continue;
                    }

                    continue;
                }

                var contentDelta = delta["content"]?.GetValue<string>();
                var reasoningDelta = delta["reasoning_content"]?.GetValue<string>();

                if (!string.IsNullOrEmpty(contentDelta))
                {
                    content.Append(contentDelta);
                }

                if (!string.IsNullOrEmpty(reasoningDelta))
                {
                    reasoning.Append(reasoningDelta);
                }

                if (delta["tool_calls"] is JsonArray toolDeltas)
                {
                    foreach (var item in toolDeltas)
                    {
                        if (item is null)
                        {
                            continue;
                        }

                        var index = item["index"]?.GetValue<int>() ?? toolCalls.Count;
                        if (!toolCalls.TryGetValue(index, out var builder))
                        {
                            builder = new ToolCallBuilder();
                            toolCalls[index] = builder;
                        }

                        if (item["id"]?.GetValue<string>() is { Length: > 0 } id)
                        {
                            builder.Id = id;
                        }

                        var function = item["function"];
                        if (function?["name"]?.GetValue<string>() is { Length: > 0 } name)
                        {
                            builder.Name = name;
                        }

                        // arguments 标准是 JSON 字符串；但网关偶尔给对象，这里两种都收
                        var argumentsNode = function?["arguments"];
                        if (argumentsNode is not null)
                        {
                            if (argumentsNode is JsonValue argumentValue
                                && argumentValue.TryGetValue<string>(out var argumentText))
                            {
                                builder.Arguments.Append(argumentText);
                            }
                            else
                            {
                                builder.Arguments.Append(argumentsNode.ToJsonString());
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(contentDelta) || !string.IsNullOrEmpty(reasoningDelta))
                {
                    stream?.Report(new AiStreamUpdate(contentDelta, reasoningDelta));
                }
            }

            var calls = toolCalls.Values
                .Where(b => !string.IsNullOrWhiteSpace(b.Name))
                .Select(b => new AiToolCall
                {
                    Id = string.IsNullOrWhiteSpace(b.Id) ? $"call_{Guid.NewGuid():N}" : b.Id,
                    Name = b.Name,
                    Arguments = b.Arguments.ToString(),
                })
                .ToList();

            // DSML 兜底：网关的 DSML→OpenAI 转换器偶发走偏，把 DSML 标记漏进正文。
            // 这里能还原的就还原成工具调用，还原不了的剥掉标记并标记 DsmlLeak（由调用方重试）。
            var rawContent = AiTextSanitizer.Clean(content.ToString());
            var dsml = AiDsmlParser.Parse(rawContent);

            if (dsml.Calls.Count > 0)
            {
                foreach (var parsed in dsml.Calls)
                {
                    calls.Add(new AiToolCall
                    {
                        Id = $"dsml_{Guid.NewGuid():N}",
                        Name = parsed.Name,
                        Arguments = parsed.ArgumentsJson,
                    });
                }
            }

            // 内部推理标记（<result>…</result>）有时会被网关写进可见正文，
            // 有时模型会陷入纯思考循环连吐几千个空标记。这里把它们摘出来归到「思考」区，
            // 正文里一个字都不留。
            var withoutDsml = dsml.HasDsml ? dsml.CleanedText : rawContent;
            var markup = AiInternalMarkup.Strip(withoutDsml);

            var finalReasoning = AiTextSanitizer.Clean(reasoning.ToString());

            if (!string.IsNullOrWhiteSpace(markup.InternalText))
            {
                finalReasoning = string.IsNullOrWhiteSpace(finalReasoning)
                    ? markup.InternalText
                    : finalReasoning + "\n\n" + markup.InternalText;
            }

            return new AttemptOutcome
            {
                Ok = true,
                Content = markup.CleanedText,
                Reasoning = finalReasoning,
                ToolCalls = calls,
                Usage = usage,
                FinishReason = finishReason,
                DsmlLeak = dsml.Unparsable,
                ReasoningOnly = markup.ReasoningOnly,
                MarkerLoop = markup.LooksLikeLoop,
            };
        }
    }

    private sealed class ToolCallBuilder
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }

    private static AiUsageTotals ParseUsage(JsonNode node)
    {
        long Get(string name)
        {
            try
            {
                return node[name]?.GetValue<long>() ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        long reasoning = 0;
        try
        {
            reasoning = node["completion_tokens_details"]?["reasoning_tokens"]?.GetValue<long>() ?? 0;
        }
        catch
        {
            // 忽略
        }

        return new AiUsageTotals
        {
            PromptTokens = Get("prompt_tokens"),
            CompletionTokens = Get("completion_tokens"),
            ReasoningTokens = reasoning,
        };
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max] + "…";

    /// <summary>从 OpenAI 风格的错误体里取出可读的 error.message，取不到就截断原文。</summary>
    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "（无响应内容）";
        }

        try
        {
            var node = JsonNode.Parse(body);
            var message = node?["error"]?["message"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(message))
            {
                return Truncate(message, 120);
            }
        }
        catch
        {
            // 非 JSON，走截断
        }

        return Truncate(body, 120);
    }

    private static AiCredentials LoadCredentials()
    {
        // 凭据来源有三层（细节都在 AiCredentialVault 里，这里只管拿结果）：
        //   ① %AppData%\ClassManager\ai-credentials.json（用户自填，明文，优先级最高）
        //   ② 本次运行从 Gist 拉到的凭据（只在内存里，不落盘）
        //   ③ 程序内置的凭据（credentials.enc）
        var json = AiCredentialVault.ReadJson();

        return AiCredentialVault.Parse(json) ?? new AiCredentials();
    }
}
