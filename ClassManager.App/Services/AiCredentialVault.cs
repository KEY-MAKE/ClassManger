using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClassManager.App.Services;

/// <summary>
/// 远程凭据（私有 Gist）配置。
/// <para>
/// 开发者换 key 时不用重新发版：本地网页工具把新凭据加密后推到私有 Gist，
/// 每台机器启动时后台拉一次、解密、只放进内存供本次运行使用 ——
/// 用户要求 key 不在本地缓存，所以任何情况下都不落盘。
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
/// AI 凭据仓库：按「用户自填 → 本次运行拉到的远程（仅内存）→ 内置」的优先级读取配置。
/// </summary>
public static class AiCredentialVault
{
    /// <summary>内置凭据的资源名后缀。</summary>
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

    /// <summary>旧版本留下的本机缓存文件名（只用于退出时清理，不再读也不再写）。</summary>
    private const string LegacyRemoteCacheFileName = "ai-credentials.remote.json";

    private static readonly object RemoteMemoryGate = new();

    /// <summary>
    /// 远程凭据只活在本进程内存里 —— 写过盘就等于把 key 缓存在本机，
    /// 用户明确要求「不落盘、每次启动在线解析、关闭即清」，所以这个字段是唯一载体。
    /// </summary>
    private static string? _remoteJsonInMemory;

    private static readonly HttpClient RemoteHttp = CreateRemoteHttpClient();

    /// <summary>本机配置目录（%AppData%\ClassManager）。</summary>
    private static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ClassManager");

    /// <summary>用户自填的凭据路径（明文，只在用户自己机器上）。</summary>
    public static string UserCredentialPath => Path.Combine(ConfigDirectory, "ai-credentials.json");

    /// <summary>旧版本远程缓存的文件路径（只在退出时按这个固定路径清理）。</summary>
    public static string RemoteCachePath => Path.Combine(ConfigDirectory, LegacyRemoteCacheFileName);

    /// <summary>
    /// 读取凭据 JSON 文本（按 用户自填 → 本次运行拉到的远程 → 内置 的优先级）。
    /// <para>远程凭据不落盘，只有启动时拉成功过才会存在于内存里。</para>
    /// <para>返回 null 表示三条路都拿不到。</para>
    /// </summary>
    public static string? ReadJson()
    {
        // ① 用户自填优先（用户自己的 key 永远最高优先级）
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
            // 读不了就往下退
        }

        // ② 本次运行从 Gist 拉到的凭据（只在内存里）
        var remote = Volatile.Read(ref _remoteJsonInMemory);

        if (!string.IsNullOrWhiteSpace(remote))
        {
            return remote;
        }

        // ③ 内置密文
        return ReadBuiltinJson();
    }

    /// <summary>凭据来源（界面提示用）：user / remote / builtin / none。</summary>
    public static string Source
    {
        get
        {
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

            if (!string.IsNullOrWhiteSpace(Volatile.Read(ref _remoteJsonInMemory)))
            {
                return "remote";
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

    /// <summary>
    /// 清掉本次运行内存里的远程凭据。
    /// </summary>
    public static void ClearRemoteCache()
    {
        lock (RemoteMemoryGate)
        {
            _remoteJsonInMemory = null;
        }
    }

    /// <summary>
    /// 删掉旧版本留在本机的远程缓存文件（兼容残留），并清空内存里的远程凭据。
    /// <para>
    /// 只删这一个写死的路径，且必须校验文件名完全相等 —— 这个项目有过误删用户目录的事故，
    /// 绝不允许通配符或递归删除。
    /// </para>
    /// </summary>
    /// <returns>true 表示确实删掉了一个残留文件。</returns>
    public static bool PurgeLegacyRemoteCache()
    {
        ClearRemoteCache();

        try
        {
            var path = RemoteCachePath;

            // 双重校验：文件名必须完全相等，目录必须是本程序的配置目录
            if (!string.Equals(
                    Path.GetFileName(path),
                    LegacyRemoteCacheFileName,
                    StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals(
                    Path.GetFullPath(Path.GetDirectoryName(path)!).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(ConfigDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch
        {
            // 删不掉就算了：反正已经不再读写它，也不影响功能
            return false;
        }
    }

    /// <summary>
    /// 从私有 Gist 拉一次凭据，成功后只放在内存里供本次运行使用。
    /// <para>
    /// 用户自己填了 key 就直接跳过（他的优先级最高，没必要也不该去拉远程）。
    /// </para>
    /// <para>
    /// 全流程失败都静默返回 false（断网、超时、token 过期、内容损坏都是常态，
    /// 不能因此让 AI 功能挂掉 —— 调用方继续用内置密文）。
    /// </para>
    /// </summary>
    /// <returns>true 表示拉到了合法凭据并已放进内存。</returns>
    public static async Task<bool> RefreshFromRemoteAsync(CancellationToken ct = default)
    {
        try
        {
            // 用户自填的就别打扰远程了
            if (HasUserJson())
            {
                return false;
            }

            // 只看内置那份配置：它带着 remote（gistId/token），拉回来的内容刻意不带，避免 token 进 Gist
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

            lock (RemoteMemoryGate)
            {
                _remoteJsonInMemory = json;
            }

            return true;
        }
        catch
        {
            // 超时/断网/取消/格式错误：一律静默回退到内置
            return false;
        }
    }

    /// <summary>用户是否已经填了自己的 key（填了就不该被远程覆盖）。</summary>
    private static bool HasUserJson()
    {
        try
        {
            return File.Exists(UserCredentialPath)
                   && new FileInfo(UserCredentialPath).Length > 2;
        }
        catch
        {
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

    /// <summary>把内置凭据还原成 JSON 文本。</summary>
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
