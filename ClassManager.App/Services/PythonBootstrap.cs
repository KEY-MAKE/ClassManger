using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;

namespace ClassManager.App.Services;

/// <summary>
/// 按需准备 Python 运行时。
/// <para>
/// 背景：程序本身**自带一份完整 Python**（exe 同级的 <c>python\runtime</c>，
/// embeddable 包 + pip），老师电脑什么都不用装。
/// 只有用户手动把那份删了（或升级时丢了），这里才联网装一份完整版兜底。
/// </para>
/// <para>
/// 走用户级安装（<c>InstallAllUsers=0</c>），不需要管理员权限，
/// 装到 <c>%LocalAppData%\Programs\Python\Python3xx</c> —— 那个路径
/// <see cref="ToolInstaller.FindPython"/> 本来就会去找。
/// </para>
/// </summary>
public static class PythonBootstrap
{
    /// <summary>要装的版本。</summary>
    private const string Version = "3.12.10";

    /// <summary>
    /// 安装包候选地址（国内优先，逐个试）。
    /// <para>
    /// 实测 2026-11：阿里云、中科大都有完整安装包（25.7MB）；清华对 HEAD 请求返回 403，
    /// 华为云当前 502 —— 所以这两个排在后面，别当主选。
    /// </para>
    /// </summary>
    private static readonly string[] InstallerUrls =
    {
        "https://mirrors.aliyun.invalid/python-release/windows/python-3.12.10-amd64.exe",
        "https://mirrors.aliyun.com/python-release/windows/python-3.12.10-amd64.exe",
        "https://mirrors.ustc.edu.cn/python/3.12.10/python-3.12.10-amd64.exe",
        "https://mirrors.tuna.tsinghua.edu.cn/python/3.12.10/python-3.12.10-amd64.exe",
        "https://mirrors.huaweicloud.com/python/3.12.10/python-3.12.10-amd64.exe",
        "https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe",
    };

    /// <summary>下载超时。</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>安装超时。</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(8);

    /// <summary>
    /// 一轮镜像全部失败后，等多久再开下一轮（退避，别疯狂打镜像站）。
    /// <para>整体下载**没有**总时长上限：没 Python 就一直试，只有用户取消/程序退出才停。</para>
    /// </summary>
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(8);

    /// <summary><see cref="DownloadInstallerAsync"/> 保留的失败明细条数上限（跑几天也不会把内存撑爆）。</summary>
    private const int MaxAttemptRecords = 50;

    /// <summary>内置运行时压缩副本的资源名后缀（真实名带 RootNamespace 前缀，用后缀匹配更稳）。</summary>
    private const string BundledResourceSuffix = "python.runtime.zip";

    /// <summary>安装结果。</summary>
    public sealed record InstallResult(bool Ok, string Message, string? PythonPath, bool InstalledNow);

    /// <summary>
    /// 确保有一个**带 pip** 的 Python 可用。
    /// <para>
    /// 1) 先用程序自带的（离线，不下载）；2) 再用系统已有的；3) 都没有才联网装。
    /// </para>
    /// </summary>
    public static async Task<InstallResult> EnsureAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        // 1) 内置运行时：exe 同级 python\runtime；不在就尝试从内嵌副本解压出来
        var bundled = EnsureBundledRuntime(progress);

        if (bundled is not null
            && await HasPipAsync(bundled, ct).ConfigureAwait(false)
            && CanInstallInto(bundled))
        {
            return new InstallResult(true, "已使用内置 Python 运行时。", bundled, false);
        }

        if (bundled is not null && !CanInstallInto(bundled))
        {
            // 装到了 Program Files 这类只读目录：能跑标准库脚本，但 pip 装不进它的
            // site-packages。这类调用方要的是"能装包"，那就另外装一份到用户目录。
            progress?.Report("内置 Python 所在目录不可写，改用用户目录的 Python…");
        }

        // 2) 系统里已经有的（含内置但 pip 坏了以外的情况）
        var existing = ToolInstaller.FindPython();

        if (existing is not null
            && !string.Equals(existing, bundled, StringComparison.OrdinalIgnoreCase)
            && await HasPipAsync(existing, ct).ConfigureAwait(false))
        {
            return new InstallResult(true, "已找到可用的 Python。", existing, false);
        }

        progress?.Report($"正在下载 Python {Version}（约 25MB，仅首次需要）…");

        // 3) 下载安装包（逐个镜像试，失败明细全程记录）
        string installer;
        List<string> downloadAttempts;

        try
        {
            (installer, downloadAttempts) = await DownloadInstallerAsync(progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "已取消安装。", null, false);
        }
        catch (Exception ex)
        {
            return new InstallResult(
                false,
                "内置 Python 运行时缺失，联网下载安装包也失败：\n" + ex.Message,
                null,
                false);
        }

        try
        {
            // 4) 静默安装（用户级，不需要管理员）
            progress?.Report("正在安装 Python（约 1–2 分钟，请勿关闭程序）…");

            var (code, log) = await RunInstallerAsync(installer, ct).ConfigureAwait(false);

            if (code != 0)
            {
                return new InstallResult(
                    false,
                    $"安装程序返回错误码 {code}。"
                    + (string.IsNullOrWhiteSpace(log) ? string.Empty : "\n安装日志（前 300 字）：\n" + log),
                    null,
                    false);
            }

            // 5) 重新找一遍并确认 pip 可用
            var installed = ToolInstaller.FindPython();

            if (installed is null)
            {
                return new InstallResult(false, "安装完成但找不到 python.exe，可能需要重启程序。", null, true);
            }

            if (!await HasPipAsync(installed, ct).ConfigureAwait(false))
            {
                return new InstallResult(
                    false,
                    "Python 已安装，但 pip 不可用，无法安装第三方包。",
                    installed,
                    true);
            }

            // 装完顺手把 pip 全局源配成国内镜像 —— 之后用户在任何地方跑 pip 都快，
            // 不用再记 -i 参数（老师更不可能记这个）。
            PackageMirrors.ConfigureGlobalPipIndex();

            return new InstallResult(true, "Python 安装完成，pip 已配置国内镜像源。", installed, true);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, "已取消安装。", null, false);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"安装失败：{ex.GetType().Name} {ex.Message}", null, false);
        }
        finally
        {
            TryDelete(installer);
        }
    }

    /// <summary>
    /// 确保内置运行时已解压可用，返回 <c>python.exe</c> 的路径（失败返回 null）。
    /// <para>
    /// 正常情况下 publish 出来的 <c>python\runtime</c> 就在 exe 旁边，直接返回；
    /// 单文件 exe 被单独拷走（更新只发 exe）时会缺这个目录，这时从内嵌的
    /// <c>python.runtime.zip</c> 解压 —— 先试 exe 同级，不可写就退到 LocalAppData。
    /// </para>
    /// </summary>
    public static string? EnsureBundledRuntime(IProgress<string>? progress = null)
    {
        var found = ToolInstaller.FindBundledFullPython();

        if (found is not null)
        {
            return found;
        }

        try
        {
            var zip = OpenBundledResource();

            if (zip is null)
            {
                return null;
            }

            using (zip)
            {
                foreach (var root in ToolInstaller.BundledRuntimeRoots())
                {
                    var target = Path.Combine(root, "runtime");

                    if (TryExtract(zip, target, progress))
                    {
                        var exe = Path.Combine(target, "python.exe");

                        if (File.Exists(exe))
                        {
                            return exe;
                        }
                    }
                }
            }
        }
        catch
        {
            // 解压失败就交给后面的联网安装兜底
        }

        return null;
    }

    /// <summary>打开内嵌的运行时压缩包（没有就返回 null）。</summary>
    private static Stream? OpenBundledResource()
    {
        var assembly = Assembly.GetExecutingAssembly();

        var name = assembly
            .GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(BundledResourceSuffix, StringComparison.OrdinalIgnoreCase));

        return name is null ? null : assembly.GetManifestResourceStream(name);
    }

    /// <summary>
    /// 把运行时解压到指定目录。目录不可写（比如装在 Program Files）时返回 false，
    /// 让调用方换下一个候选目录 —— 绝不抛异常打断启动。
    /// </summary>
    private static bool TryExtract(Stream zip, string target, IProgress<string>? progress)
    {
        try
        {
            progress?.Report("首次运行：正在解压内置 Python 运行时（约 30MB，只需一次）…");

            Directory.CreateDirectory(target);

            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);

            archive.ExtractToDirectory(target, overwriteFiles: true);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 下载安装包到临时目录。**一直下到成功为止**：每一轮把所有镜像逐个试一遍，
    /// 全失败就等几秒再开下一轮，只有 <paramref name="ct"/> 被取消才退出。
    /// <para>
    /// 单次 HTTP 请求仍受 <see cref="DownloadTimeout"/>（10 分钟）约束 ——
    /// 防止某个镜像把连接吊在半路永远不返回；但**整体重试次数不设上限**。
    /// 没网/镜像全挂时用户会看到"第 N 轮重试"，而不是几秒钟后就报失败。
    /// </para>
    /// <para>整个方法在后台线程跑（调用方 await），不阻塞 UI。</para>
    /// </summary>
    private static async Task<(string Path, List<string> Attempts)> DownloadInstallerAsync(
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var target = Path.Combine(Path.GetTempPath(), $"python-{Version}-amd64.exe");

        // 之前下过且完整就直接用（同一台机器重装/重试时不重复下载）
        if (File.Exists(target) && new FileInfo(target).Length > 20 * 1024 * 1024)
        {
            progress?.Report("已存在下载好的安装包，直接使用。");
            return (target, new List<string> { "本地缓存: 成功" });
        }

        using var client = new HttpClient { Timeout = DownloadTimeout };

        // 只当诊断日志用：每轮压成一行，超过上限就丢掉最老的，跑再久也不会撑爆内存
        var attempts = new List<string>();
        var round = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            round++;

            if (round > 1)
            {
                progress?.Report($"第 {round} 轮重试下载（上次全部镜像都失败）…");
            }

            var roundFailures = new List<string>();

            foreach (var url in InstallerUrls)
            {
                ct.ThrowIfCancellationRequested();

                var host = SafeHost(url);

                progress?.Report($"第 {round} 轮，正在试 {host}…");

                try
                {
                    using var response = await client
                        .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);

                    response.EnsureSuccessStatusCode();

                    await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var destination = File.Create(target);

                    await source.CopyToAsync(destination, ct).ConfigureAwait(false);

                    var size = new FileInfo(target).Length;

                    if (size < 20 * 1024 * 1024)
                    {
                        throw new InvalidOperationException($"下载到的文件太小（{size} 字节），可能不是安装包");
                    }

                    attempts.Add($"{host}: 成功（{size / 1024 / 1024}MB）");

                    return (target, attempts);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 只有"用户取消/程序退出"才真退出
                    TryDelete(target);
                    throw;
                }
                catch (Exception ex)
                {
                    // 注意：HttpClient 自己那 10 分钟超时也抛 TaskCanceledException（是
                    // OperationCanceledException 的子类），ct 没取消就说明只是这一个镜像超时，
                    // 记下来换下一个，绝不能当成用户取消把整轮作废。
                    TryDelete(target);
                    roundFailures.Add($"{host}: {Describe(ex)}");
                }
            }

            // 这一轮全挂：记账、提示、退避，然后继续下一轮（不抛异常）
            attempts.Add(
                $"第 {round} 轮全部失败（{roundFailures.Count}/{InstallerUrls.Length}）："
                + string.Join("；", roundFailures));

            if (attempts.Count > MaxAttemptRecords)
            {
                attempts.RemoveAt(0);
            }

            progress?.Report(
                $"第 {round} 轮 {InstallerUrls.Length} 个镜像全部失败，"
                + $"{RetryBackoff.TotalSeconds:0} 秒后自动重试（点「停止」可取消）…");

            await Task.Delay(RetryBackoff, ct).ConfigureAwait(false);
        }
    }

    private static string SafeHost(string url)
    {
        try
        {
            return new Uri(url).Host;
        }
        catch
        {
            return url;
        }
    }

    /// <summary>把异常压成一行可读的明细（类型 + 消息，消息最长 300 字）。</summary>
    private static string Describe(Exception ex)
    {
        var message = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();

        if (message.Length > 300)
        {
            message = message[..300] + "…";
        }

        // HttpRequestException 的内层才是真正原因（DNS / TLS / 连接被重置）
        var inner = ex.InnerException;

        while (inner is not null)
        {
            var text = inner.Message.Replace("\r", " ").Replace("\n", " ").Trim();

            if (text.Length > 200)
            {
                text = text[..200] + "…";
            }

            message += $"（内层 {inner.GetType().Name}: {text}）";
            inner = inner.InnerException;
        }

        return $"{ex.GetType().Name} {message}";
    }

    /// <summary>
    /// 静默安装。用户级安装，不弹 UAC。
    /// <para>返回退出码 + 安装日志前 300 字（失败时给用户看，别只说「失败」）。</para>
    /// </summary>
    private static async Task<(int Code, string Log)> RunInstallerAsync(string installer, CancellationToken ct)
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"python-install-{Guid.NewGuid():N}.log");

        var startInfo = new ProcessStartInfo(installer)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // InstallAllUsers=0 → 装到当前用户目录，不需要管理员
        // PrependPath=1   → 加进 PATH，之后 FindPython 能直接找到
        // Include_pip=1   → 一定要带 pip（否则装不了 pdf2docx 之类）
        // /log            → 出错时能把原因抄给用户
        startInfo.ArgumentList.Add("/quiet");
        startInfo.ArgumentList.Add("InstallAllUsers=0");
        startInfo.ArgumentList.Add("PrependPath=1");
        startInfo.ArgumentList.Add("Include_test=0");
        startInfo.ArgumentList.Add("Include_pip=1");
        startInfo.ArgumentList.Add("Include_launcher=1");
        startInfo.ArgumentList.Add("/log");
        startInfo.ArgumentList.Add(logPath);

        using var process = Process.Start(startInfo);

        if (process is null)
        {
            return (-1, "无法启动安装程序");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(InstallTimeout);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 忽略
            }

            throw;
        }

        var code = process.ExitCode;
        var log = string.Empty;

        if (code != 0)
        {
            log = ReadLogHead(logPath, 300);
        }

        TryDelete(logPath);

        return (code, log);
    }

    /// <summary>读日志开头若干字（安装器日志把错误原因写在前面的命令行参数里）。</summary>
    private static string ReadLogHead(string path, int max)
    {
        try
        {
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            var text = File.ReadAllText(path);

            // 优先挑带 error / failed 的那几行，比粗暴截前 300 字有用得多
            var lines = text
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                            || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                            || l.Contains("exit code", StringComparison.OrdinalIgnoreCase))
                .Take(6)
                .ToList();

            var picked = lines.Count > 0
                ? string.Join("\n", lines)
                : text[..Math.Min(text.Length, max)];

            return picked.Length > max ? picked[..max] + "…" : picked;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 这个 python 的 site-packages 能不能写（pip install 不带 --target 时要写进这里）。
    /// <para>装在 Program Files 之类的只读目录时返回 false，调用方要另找一份可写的。</para>
    /// </summary>
    private static bool CanInstallInto(string python)
    {
        try
        {
            var sitePackages = Path.Combine(Path.GetDirectoryName(python)!, "Lib", "site-packages");

            Directory.CreateDirectory(sitePackages);

            var probe = Path.Combine(sitePackages, $".cm-write-{Guid.NewGuid():N}.tmp");

            File.WriteAllText(probe, "1");
            File.Delete(probe);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>检查这个 python 有没有 pip。</summary>
    private static async Task<bool> HasPipAsync(string python, CancellationToken ct)
    {
        try
        {
            var startInfo = new ProcessStartInfo(python)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add("pip");
            startInfo.ArgumentList.Add("--version");

            using var process = Process.Start(startInfo);

            if (process is null)
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            return process.ExitCode == 0 && output.Contains("pip", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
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
            // 删不掉就留着，下次还能复用
        }
    }
}
