using System.Diagnostics;
using System.IO;
using System.Text;

namespace ClassManager.App.Services;

public sealed record AgentProcessResult(int ExitCode, string Output, string Error);

/// <summary>统一进程管线：有界日志、并行读 stdout/stderr，取消时结束子进程树。</summary>
public static class AgentProcess
{
    public static async Task<AgentProcessResult> RunAsync(ProcessStartInfo info, CancellationToken ct, TimeSpan? timeout = null)
    {
        ct.ThrowIfCancellationRequested();
        info.UseShellExecute = false; info.CreateNoWindow = true;
        info.RedirectStandardOutput = true; info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8; info.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动运行环境。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } limit) deadline.CancelAfter(limit);
        using var registration = deadline.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
        var output = ReadBoundedAsync(process.StandardOutput, 24000);
        var error = ReadBoundedAsync(process.StandardError, 12000);
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("此步骤等待超时，进程已终止；请缩小输入或分步处理。");
        }
        return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit)
    {
        var text = new StringBuilder(); var buffer = new char[2048]; int count; var truncated = false;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        { var keep = Math.Min(count, limit - text.Length); if (keep > 0) text.Append(buffer, 0, keep); if (keep < count) truncated = true; }
        if (truncated) text.Append("\n…日志已截断，请将完整数据写入文件。");
        return text.ToString();
    }
}
