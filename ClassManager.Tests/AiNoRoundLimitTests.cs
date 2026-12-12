using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Wpf.Ui.Controls;
using Xunit;

namespace ClassManager.Tests;

/// <summary>
/// 0.68：任务不再有「轮次上限」和「请求次数上限」。
/// <para>
/// 依据：用户反馈「任务干到一半自己停了」。以前 <c>MaxToolRounds = 6</c> +
/// <c>MaxApiCallsPerTask = 20</c> 会在任务没做完时硬生生截断，
/// 现在只有三条出口：模型不再调工具、用户点停止、异常。
/// </para>
/// <para>
/// 本用例让模型连续调 21 轮工具（= 22 次模型请求，两项上限都翻过去），
/// 断言它一直跑到模型自己给最终回答为止。
/// </para>
/// </summary>
public sealed class AiNoRoundLimitTests : IDisposable
{
    /// <summary>工具轮数：21 轮 &gt; 老上限 6，且总请求 22 次 &gt; 老上限 20。</summary>
    private const int ToolRounds = 21;

    private readonly string _tempDir;
    private readonly string _workspace;

    public AiNoRoundLimitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cm-ai-nolimit-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_tempDir, "ws");
        Directory.CreateDirectory(_workspace);

        File.WriteAllText(
            Path.Combine(_tempDir, "ai-settings.json"),
            "{\"WorkspaceDirectory\":\"" + _workspace.Replace("\\", "\\\\") + "\"}");

        typeof(AppServices)
            .GetField("<AiStore>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, new AiStore(_tempDir));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 忽略
        }
    }

    private sealed class FakeShell : IShell
    {
        public List<string> Toasts { get; } = new();

        public void SetStatus(string message)
        {
        }

        public void SetCurrentModule(string moduleName)
        {
        }

        public void ShowToast(string title, string message, ControlAppearance appearance) =>
            Toasts.Add(title + "|" + message);

        public Task ImportRosterAsync() => Task.CompletedTask;
    }

    /// <summary>前 N 轮一直调工具（list_files），第 N+1 轮才给最终回答。</summary>
    private sealed class LoopingFakeChat : IAiChatService
    {
        private readonly int _toolRounds;

        public LoopingFakeChat(int toolRounds) => _toolRounds = toolRounds;

        public int Calls { get; private set; }

        public string ModelName => "fake-model";

        public string ActiveKeyLabel => "api1";
        public string LastUsedModel => "fake-model";
        public string PrimaryModel => "fake-model";
        public IReadOnlyList<AiModelOption> AvailableModels => Array.Empty<AiModelOption>();
        public string PreferredModel { get; set; } = string.Empty;
        public AiUsageTotals SessionUsage { get; } = new();

        public Task<AiTurnResult> CompleteAsync(
            IReadOnlyList<AiMessage> history,
            IReadOnlyList<AiToolSpec> tools,
            IProgress<AiStreamUpdate>? stream,
            CancellationToken ct)
        {
            Calls++;

            if (Calls <= _toolRounds)
            {
                return Task.FromResult(new AiTurnResult
                {
                    Ok = true,
                    Content = $"第 {Calls} 步：先看一下目录。",
                    ToolCalls = new List<AiToolCall>
                    {
                        new()
                        {
                            Id = "call_" + Calls,
                            Name = "list_files",
                            Arguments = "{\"path\":\"\"}",
                        },
                    },
                    FinishReason = "tool_calls",
                });
            }

            return Task.FromResult(new AiTurnResult
            {
                Ok = true,
                Content = "全部做完了。",
                FinishReason = "stop",
            });
        }
    }

    private static AiOfficeViewModel CreateVm(IAiChatService chat)
    {
        typeof(AppServices)
            .GetField("<Ai>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, chat);

        return new AiOfficeViewModel(new FakeShell());
    }

    [Fact]
    public async Task Task_runs_past_six_tool_rounds_and_twenty_requests_without_stopping()
    {
        var chat = new LoopingFakeChat(ToolRounds);
        var vm = CreateVm(chat);

        vm.InputText = "把这件事一次做完";
        await vm.SendCommand.ExecuteAsync(null);

        // 21 轮工具 + 1 轮最终回答 = 22 次请求：老版本会停在 20 次 / 第 7 轮
        Assert.Equal(ToolRounds + 1, chat.Calls);

        // 没有「已达上限」之类的自作主张收尾
        Assert.DoesNotContain(vm.Messages, m => m.Content.Contains("上限", StringComparison.Ordinal));
        Assert.DoesNotContain(vm.Messages, m => m.Role == "error");

        // 最后一句话是模型的最终回答
        var last = vm.Messages.Last(m => m.Role == "assistant");
        Assert.Contains("全部做完了", last.Content, StringComparison.Ordinal);

        // 状态条只计数，不再有「/20」这种分母
        Assert.Equal("ws · 本轮 22 次请求 · 未使用网页检索", vm.StatusBarText);
    }

    [Fact]
    public void Status_bar_has_no_denominator()
    {
        Assert.Equal(
            "高三(2)班 · 本轮 7 次请求 · 已使用网页检索",
            AiOfficeViewModel.ComposeStatusBarText(true, "高三(2)班", 7));
    }
}
