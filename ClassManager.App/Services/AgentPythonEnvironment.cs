using System.Diagnostics;
using System.IO;

namespace ClassManager.App.Services;

public interface IAgentPythonEnvironment
{
    Task<string> EnsureAsync(bool needsPip, IProgress<string>? progress, CancellationToken ct);
}

/// <summary>本机无 Python 时先准备随程序附带的运行时；缺 pip 时自动准备完整环境。</summary>
public sealed class AgentPythonEnvironment : IAgentPythonEnvironment
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly Func<IEnumerable<string?>> _candidates;
    private readonly Func<IProgress<string>?, CancellationToken, Task<string?>> _prepareEmbedded;
    private readonly Func<IProgress<string>?, CancellationToken, Task<PythonBootstrap.InstallResult>> _bootstrap;

    public AgentPythonEnvironment(Func<IEnumerable<string?>>? candidates = null,
        Func<IProgress<string>?, CancellationToken, Task<string?>>? prepareEmbedded = null,
        Func<IProgress<string>?, CancellationToken, Task<PythonBootstrap.InstallResult>>? bootstrap = null)
    {
        _candidates = candidates ?? (() => new[] { ToolInstaller.FindPython(), ToolInstaller.FindBundledPython() });
        _prepareEmbedded = prepareEmbedded ?? PrepareEmbeddedAsync;
        _bootstrap = bootstrap ?? ((progress, ct) => PythonBootstrap.EnsureAsync(progress, ct));
    }

    private static async Task<string?> PrepareEmbeddedAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var engine = AppServices.Exam2Ppt;
        if (engine is null || !await engine.EnsureEngineAsync(progress, ct).ConfigureAwait(false)) return null;
        return Path.Combine(engine.EngineRoot, "runtime", "python.exe");
    }
    public async Task<string> EnsureAsync(bool needsPip, IProgress<string>? progress, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = _candidates().Where(p => p is not null).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var path in candidates)
                if (await ProbeAsync(path!, needsPip, ct).ConfigureAwait(false)) return path!;
            if (!needsPip)
            {
                progress?.Report("正在准备内置 Python，首次使用需要解压…");
                string? bundled = null;
                try { bundled = await _prepareEmbedded(progress, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { progress?.Report("内置环境准备未完成，正在尝试完整运行时：" + ex.Message); }
                if (bundled is not null && await ProbeAsync(bundled, false, ct).ConfigureAwait(false)) return bundled;
                ct.ThrowIfCancellationRequested();
            }
            // 内置运行时失败也继续安装，不在缺少运行时的机器上提前返回。
            progress?.Report("正在自动准备可安装扩展库的 Python 环境…");
            var install = await _bootstrap(progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!install.Ok || install.PythonPath is null || !await ProbeAsync(install.PythonPath, needsPip, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Python 环境准备失败：" + install.Message);
            return install.PythonPath;
        }
        finally { Gate.Release(); }
    }

    public static async Task<bool> ProbeAsync(string path, bool needsPip, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new ProcessStartInfo(path);
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(needsPip ? "import sys,pip;print('CM_PYTHON_READY')" : "import sys;print('CM_PYTHON_READY')");
            var result = await AgentProcess.RunAsync(info, ct, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            return result.ExitCode == 0 && result.Output.Contains("CM_PYTHON_READY", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }
}
