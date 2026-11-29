using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClassManager.App.Services;

/// <summary>
/// 远程凭据（私有 Gist）配置。
/// <para>
/// 开发者换 key 时不用重新发版：本地网页工具把新凭据加密后推到私有 Gist，
/// 每台机器启动时后台拉一次、解密、落到本机缓存，下一次（以及本次）就用新 key。
/// </para>
/// </summary>
public sealed class RemoteConfig
{
    /// <summary>Gist ID。</summary>
    public string GistId { get; init; } = string.Empty;

    /// <summary>Gist 里的文件名（约定 <c>config.txt</c>）。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>只读 token（含 gist 权限）。不会写进日志、不会进 Gist。</summary>
    public string Token { get; init; } = string.Empty;

    /// <summary>关掉开关就不拉远程（学校内网/离线环境的应急开关）。</summary>
    public bool Enabled { get; init; }

    /// <summary>四个字段齐了才值得发请求。</summary>
    public bool IsUsable => Enabled
                            && !string.IsNullOrWhiteSpace(GistId)
                            && !string.IsNullOrWhiteSpace(FileName)
                            && !string.IsNullOrWhiteSpace(Token);
}

/// <summary>
/// AI 凭据仓库：负责把「加密的内置凭据」「远程缓存」「用户自填的凭据」读出来。
/// <para>
/// <b>为什么要加密</b>：之前 <c>credentials.json</c> 以明文形式进了公开仓库，
/// 被爬虫扫走后四天烧光 6 把 key。现在明文只留在本机（.gitignore 排除），
/// 进仓库的是 AES 密文，用 <c>strings</c> 之类的手段扫不到 <c>sk-</c>。
/// </para>
/// <para>
/// <b>三级优先级</b>：
/// ① <c>%AppData%\ClassManager\ai-credentials.remote.json</c>（远程缓存，24 小时内有效）
/// ② <c>%AppData%\ClassManager\ai-credentials.json</c>（用户自填，明文）
/// ③ 程序内置的 AES 密文。
/// 远程缓存排在最前，是因为它代表开发者刚推上去的最新 key；过期就自动作废重新拉。
/// </para>
/// <para>
/// <b>诚实说明</b>：加密提高的是「提取成本」，不是绝对安全。真正的零风险只有
/// 「程序不内置任何 key」。所以设置页提供了自填入口，远程开关也能关。
/// </para>
/// </summary>
public static class AiCredentialVault
{
    /// <summary>内置密文的资源名后缀。</summary>
    private const string EncryptedResourceSuffix = "ai.credentials.enc";

    // !! 改动这里必须同步改 tools/encrypt-credentials.py 的 _PASSPHRASE_PARTS !!
    // !! 以及 tools/ai-key-console.html 的 PASSPHRASE_PARTS —— 三方必须字节级一致 !!
    // 拆成几段是刻意的：单看某一处常量拼不出完整口令，静态扫描更难命中。
    private static readonly string[] PassphraseParts =
    {
        "cm", "-ai-", "vault", "-2026", "-K#9", "xQ7",
    };

    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("classmanager-ai-vault");
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("credentials");

    /// <summary>远程拉取的超时。启动时后台跑，卡住也不能拖太久。</summary>
    private static readonly TimeSpan RemoteTimeout = TimeSpan.FromSeconds(10);

    /// <summary>远程缓存的保质期：超过就重拉（开发者换 key 后最多一天生效）。</summary>
    private static readonly TimeSpan RemoteCacheMaxAge = TimeSpan.FromHours(24);

    private static readonly HttpClient RemoteHttp = CreateRemoteHttpClient();

    /// <summary>本机配置目录（%AppData%\ClassManager）。</summary>
    private static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ClassManager");

    /// <summary>用户自填的凭据路径（明文，只在用户自己机器上）。</summary>
    public static string UserCredentialPath => Path.Combine(ConfigDirectory, "ai-credentials.json");

    /// <summary>远程拉取的临时缓存（解密后的 JSON，只有本机这个用户能读）。</summary>
    public static string RemoteCachePath => Path.Combine(ConfigDirectory, "ai-credentials.remote.json");

    /// <summary>
    /// 读取凭据 JSON 文本（按 远程缓存 → 用户自填 → 内置密文 的优先级）。
    /// <para>返回 null 表示三条路都拿不到（没缓存 + 用户没填 + 内置密文损坏）。</para>
    /// </summary>
    public static string? ReadJson()
    {
        // ① 远程缓存：开发者刚推的新 key 在这里
        var cached = ReadRemoteCache();

        if (cached is not null)
        {
            return cached;
        }

        // ② 用户自填优先
        try
        {
            if (File.Exists(UserCredentialPath))
            {
                var text = File.ReadAllText(UserCredentialPath, Encoding.UTF8);

                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch
        {
            // 读不了就退到内置
        }

        // ③ 内置密文
        return ReadBuiltinJson();
    }

    /// <summary>凭据来源（界面提示用）：remote / user / builtin / none。</summary>
    public static string Source
    {
        get
        {
            try
            {
                if (ReadRemoteCache() is not null)
                {
                    return "remote";
                }
            }
            catch
            {
                // 忽略
            }

            try
            {
                if (File.Exists(UserCredentialPath)
                    && new FileInfo(UserCredentialPath).Length > 2)
                {
                    return "user";
                }
            }
            catch
            {
                // 忽略
            }

            return ReadEmbedded() is null ? "none" : "builtin";
        }
    }

    /// <summary>把用户自填的凭据写到 %AppData%（设置页保存时调用）。</summary>
    public static void SaveUserJson(string json)
    {
        var dir = Path.GetDirectoryName(UserCredentialPath)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(UserCredentialPath, json, new UTF8Encoding(false));
    }

    /// <summary>删掉用户自填凭据（回退到内置）。</summary>
    public static void ClearUserJson()
    {
        try
        {
            if (File.Exists(UserCredentialPath))
            {
                File.Delete(UserCredentialPath);
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>删掉远程缓存（下次启动重新拉，或彻底回到内置密文）。</summary>
    public static void ClearRemoteCache()
    {
        TryDeleteFile(RemoteCachePath);
    }

    /// <summary>
    /// 从私有 Gist 拉一次凭据并写本机缓存。
    /// <para>
    /// 全流程失败都静默返回 false（断网、超时、token 过期、密文损坏都是常态，
    /// 不能因此让 AI 功能挂掉 —— 调用方继续用缓存或内置密文）。
    /// </para>
    /// </summary>
    /// <returns>true 表示拉到了合法凭据并已写入缓存。</returns>
    public static async Task<bool> RefreshFromRemoteAsync(CancellationToken ct = default)
    {
        try
        {
            // 只看内置那份配置：它带着 remote（gistId/token），缓存里刻意不带，避免 token 进 Gist
            var remote = Parse(ReadBuiltinJson())?.Remote;

            if (remote is null || !remote.IsUsable)
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RemoteTimeout);

            var cipherText = await FetchGistFileAsync(remote, timeout.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(cipherText))
            {
                return false;
            }

            // 用同一套内置解密逻辑；解不开就当这次没拉到
            var json = Decrypt(cipherText.Trim());
            var credentials = Parse(json);

            if (credentials is null || credentials.Keys.Count == 0)
            {
                return false;
            }

            return WriteRemoteCache(json);
        }
        catch
        {
            // 超时/断网/取消/格式错误：一律静默回退
            return false;
        }
    }

    private static async Task<string?> FetchGistFileAsync(RemoteConfig remote, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.github.com/gists/" + Uri.EscapeDataString(remote.GistId));

        // Gist API 要求显式 UA；token 走 Authorization 头，不放 URL（免得进日志）
        request.Headers.TryAddWithoutValidation("Authorization", "token " + remote.Token);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("User-Agent", "ClassManager");

        using var response = await RemoteHttp
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var file = FindGistFile(body, remote.FileName);

        if (file is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(file.Content))
        {
            return file.Content;
        }

        // 文件大到被 GitHub 截断时，content 是空的，得顺着 raw_url 再取一次
        if (string.IsNullOrWhiteSpace(file.RawUrl))
        {
            return null;
        }

        using var rawRequest = new HttpRequestMessage(HttpMethod.Get, file.RawUrl);
        rawRequest.Headers.TryAddWithoutValidation("Authorization", "token " + remote.Token);
        rawRequest.Headers.TryAddWithoutValidation("User-Agent", "ClassManager");

        using var rawResponse = await RemoteHttp
            .SendAsync(rawRequest, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!rawResponse.IsSuccessStatusCode)
        {
            return null;
        }

        return await rawResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Gist 响应里的单个文件（只关心内容和原始地址）。</summary>
    private sealed record GistFile(string? Content, string? RawUrl);

    private static GistFile? FindGistFile(string body, string fileName)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in files.EnumerateObject())
            {
                if (!string.Equals(property.Name, fileName, StringComparison.OrdinalIgnoreCase)
                    || property.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                return new GistFile(Str(property.Value, "content"), Str(property.Value, "raw_url"));
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>内置密文解出来的 JSON（不经过任何缓存）。</summary>
    private static string? ReadBuiltinJson()
    {
        try
        {
            var encrypted = ReadEmbedded();

            return encrypted is null ? null : Decrypt(encrypted);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读远程缓存（含时间戳）。
    /// <para>
    /// 内容坏了（JSON 不合法 / 解不出 keys / 时间戳异常）就删掉并返回 null —— 这正是
    /// 「缓存坏了必须能自动回退内置」的开关，不然老师会卡在一个永远修不好的坏文件上。
    /// </para>
    /// </summary>
    private static string? ReadRemoteCache()
    {
        var path = RemoteCachePath;

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);

            if (string.IsNullOrWhiteSpace(text))
            {
                TryDeleteFile(path);
                return null;
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("fetchedAt", out var fetchedElement)
                || !fetchedElement.TryGetDateTimeOffset(out var fetchedAt))
            {
                TryDeleteFile(path);
                return null;
            }

            var now = DateTimeOffset.UtcNow;

            // 过期，或者时间戳在未来（系统时间被人改过）→ 都当坏缓存处理
            if (now - fetchedAt > RemoteCacheMaxAge || fetchedAt - now > TimeSpan.FromMinutes(5))
            {
                TryDeleteFile(path);
                return null;
            }

            if (!root.TryGetProperty("json", out var jsonElement)
                || jsonElement.ValueKind != JsonValueKind.String)
            {
                TryDeleteFile(path);
                return null;
            }

            var json = jsonElement.GetString();
            var credentials = Parse(json);

            if (credentials is null || credentials.Keys.Count == 0)
            {
                TryDeleteFile(path);
                return null;
            }

            return json;
        }
        catch
        {
            TryDeleteFile(path);
            return null;
        }
    }

    private static bool WriteRemoteCache(string json)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);

            var wrapper = new JsonObject
            {
                ["fetchedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["json"] = json,
            };

            // 先写临时文件再替换：写一半断电不会留下半个 JSON 把老师卡死
            var temp = RemoteCachePath + ".tmp";
            File.WriteAllText(temp, wrapper.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, RemoteCachePath, overwrite: true);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删不掉就算了（下次还会再判一次）
        }
    }

    private static HttpClient CreateRemoteHttpClient()
    {
        // 单例 HttpClient：每次启动只拉一次，别为它开连接池
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
        };

        return new HttpClient(handler)
        {
            // 超时统一由 CancellationToken 控制（这里不设，避免和链接令牌打架）
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private static string? ReadEmbedded()
    {
        var assembly = typeof(AiCredentialVault).Assembly;

        var name = Array.Find(
            assembly.GetManifestResourceNames(),
            n => n.EndsWith(EncryptedResourceSuffix, StringComparison.OrdinalIgnoreCase));

        if (name is null)
        {
            return null;
        }

        using var stream = assembly.GetManifestResourceStream(name);

        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }

    /// <summary>AES-256-CBC 解密。密文格式：Base64(IV 16 字节 + 密文)。</summary>
    private static string Decrypt(string token)
    {
        var raw = Convert.FromBase64String(token);

        if (raw.Length < 17)
        {
            throw new CryptographicException("密文长度不对");
        }

        var iv = new byte[16];
        Array.Copy(raw, 0, iv, 0, 16);

        var body = new byte[raw.Length - 16];
        Array.Copy(raw, 16, body, 0, body.Length);

        var passphrase = Encoding.UTF8.GetBytes(string.Concat(PassphraseParts));

        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, passphrase, 32, Salt, Info);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(body, 0, body.Length);

        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>把 JSON 反序列化成 AiCredentials（字段名大小写不敏感）。</summary>
    public static AiCredentials? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var credentials = new AiCredentials
            {
                BaseUrl = Str(root, "baseUrl") ?? string.Empty,
                Model = Str(root, "model") ?? string.Empty,
                Remote = ParseRemote(root),
            };

            if (root.TryGetProperty("models", out var models)
                && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in models.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = Str(item, "id");

                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    credentials.Models.Add(new AiModelOption
                    {
                        Id = id,
                        Label = Str(item, "label") ?? id,
                        Note = Str(item, "note") ?? string.Empty,
                        Cost = item.TryGetProperty("cost", out var costElement)
                               && costElement.TryGetInt32(out var cost) ? cost : 1,
                    });
                }
            }

            if (root.TryGetProperty("fallbacks", out var fallbacks)
                && fallbacks.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in fallbacks.EnumerateArray())
                {
                    var value = item.GetString();

                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        credentials.Fallbacks.Add(value);
                    }
                }
            }

            if (root.TryGetProperty("keys", out var keys)
                && keys.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in keys.EnumerateArray())
                {
                    var value = item.GetString();

                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        credentials.Keys.Add(value);
                    }
                }
            }

            return credentials;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 <c>remote</c> 段。对象存在但没有 <c>enabled</c> 时按「开」处理 ——
    /// 写了 remote 就是想用远程，漏个开关不该把功能关掉。
    /// </summary>
    private static RemoteConfig? ParseRemote(JsonElement root)
    {
        if (!TryGetObject(root, "remote", out var remote))
        {
            return null;
        }

        return new RemoteConfig
        {
            GistId = Str(remote, "gistId") ?? string.Empty,
            FileName = Str(remote, "fileName") ?? string.Empty,
            Token = Str(remote, "token") ?? string.Empty,
            Enabled = Bool(remote, "enabled", true),
        };
    }

    private static bool TryGetObject(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return value.ValueKind == JsonValueKind.Object;
            }
        }

        value = default;
        return false;
    }

    private static bool Bool(JsonElement root, string name, bool fallback)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return property.Value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(property.Value.GetString(), out var parsed)
                    ? parsed
                    : fallback,
                _ => fallback,
            };
        }

        return fallback;
    }

    private static string? Str(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }
}
