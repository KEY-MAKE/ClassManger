using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Wpf.Ui.Controls;
using Xunit;

namespace ClassManager.Tests;

/// <summary>AI 办公首次进入时：系统直接检查并准备 Python（带 pip），不依赖 AI 调工具安装。</summary>
public sealed class AiPythonFirstUseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-pyfirst-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private sealed class FakeShell : IShell
    {
        public void SetStatus(string message) { }
        public void SetCurrentModule(string moduleName) { }
        public void ShowToast(string title, string message, ControlAppearance appearance) { }
        public Task ImportRosterAsync() => Task.CompletedTask;
    }

    private sealed class FakeChat : IAiChatService
    {
        public string ModelName => "x";
        public string ActiveKeyLabel => "api1";
        public string LastUsedModel => "x";
        public string PrimaryModel => "x";
        public IReadOnlyList<AiModelOption> AvailableModels => Array.Empty<AiModelOption>();
        public string PreferredModel { get; set; } = string.Empty;
        public AiUsageTotals SessionUsage { get; } = new();

        public Task<AiTurnResult> CompleteAsync(
            IReadOnlyList<AiMessage> history,
            IReadOnlyList<AiToolSpec> tools,
            IProgress<AiStreamUpdate>? stream,
            CancellationToken ct)
            => Task.FromResult(new AiTurnResult { Ok = true, Content = "ok" });
    }

    private sealed class FakePython : IAgentPythonEnvironment
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool SawNeedsPip;

        public Task<string> EnsureAsync(bool needsPip, IProgress<string>? progress, CancellationToken ct)
        {
            SawNeedsPip = needsPip;
            Interlocked.Increment(ref Calls);
            _done.TrySetResult();
            return Task.FromResult("C:/fake/python.exe");
        }

        public Task Done => _done.Task;
    }

    [Fact]
    public async Task First_use_ensures_pip_ready_python_once()
    {
        var store = new AiStore(_dir);
        var python = new FakePython();
        var vm = new AiOfficeViewModel(new FakeShell(), new FakeChat(), store, python);

        vm.EnsurePythonRuntimeForFirstUse();
        await python.Done.WaitAsync(TimeSpan.FromSeconds(5));

        // 再次调用不应重复安装
        vm.EnsurePythonRuntimeForFirstUse();
        await Task.Delay(60);

        Assert.Equal(1, python.Calls);
        Assert.True(python.SawNeedsPip, "AI 办公首次使用应准备带 pip 的完整 Python");
    }
}
