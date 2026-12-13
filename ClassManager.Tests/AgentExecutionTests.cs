using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Xunit;

namespace ClassManager.Tests;

public sealed class AgentExecutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cm-agent69-" + Guid.NewGuid().ToString("N"));
    private static string Python => ToolInstaller.FindPython() ?? throw new InvalidOperationException("集成测试需要 Python；CI 使用 setup-python 准备。");
    private sealed class Runtime(string path) : IAgentPythonEnvironment
    {
        public Task<string> EnsureAsync(bool needsPip, IProgress<string>? progress, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(path); }
    }
    public AgentExecutionTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    private AiFileTools Tools() => new(new AiSettings { WorkspaceDirectory = _root }, _ => Task.FromResult(true), new Runtime(Python));
    private Task<string> Call(string tool, object args) => Tools().ExecuteAsync(tool, JsonSerializer.Serialize(args), CancellationToken.None);

    [Fact]
    public async Task Missing_runtime_and_failed_embedded_preparation_reach_bootstrap()
    {
        var bootstrapped = false;
        var environment = new AgentPythonEnvironment(() => Array.Empty<string?>(),
            (_, _) => throw new IOException("模拟内置解压失败"),
            (_, _) => { bootstrapped = true; return Task.FromResult(new PythonBootstrap.InstallResult(true, "测试运行时", Python, true)); });
        Assert.Equal(Python, await environment.EnsureAsync(false, null, CancellationToken.None));
        Assert.True(bootstrapped);
    }

    [Fact]
    public async Task Preparing_pip_without_existing_python_reaches_bootstrap()
    {
        var bootstrapped = false;
        var environment = new AgentPythonEnvironment(() => Array.Empty<string?>(),
            (_, _) => throw new InvalidOperationException("pip 不应走嵌入式准备"),
            (_, _) => { bootstrapped = true; return Task.FromResult(new PythonBootstrap.InstallResult(true, "测试运行时", Python, true)); });
        Assert.Equal(Python, await environment.EnsureAsync(true, null, CancellationToken.None));
        Assert.True(bootstrapped);
    }

    [Fact]
    public async Task Missing_module_preflight_does_not_execute_any_user_code()
    {
        var result = await new AgentPythonRunner(_root, new Runtime(Python)).RunAsync(
            "open('should-not-exist.txt','w').write('oops')\nimport cm_nonexistent_69_module", CancellationToken.None);
        Assert.False(result.Ok); Assert.Contains("cm_nonexistent_69_module", result.MissingModules);
        Assert.False(File.Exists(Path.Combine(_root, "should-not-exist.txt")));
    }

    [Fact]
    public async Task Dependency_repair_happens_before_script_and_executes_it_only_once()
    {
        var calls = 0;
        var runner = new AgentPythonRunner(_root, new Runtime(Python), preparePackages: async (missing, ct) =>
        {
            calls++; Assert.Contains("cm_fixture69", missing);
            Assert.False(File.Exists(Path.Combine(_root, "成果.txt")));
            var folder = Path.Combine(_root, "_tools", "python"); Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "cm_fixture69.py"), "value='老师你好'", ct);
            return true;
        });
        var result = await runner.RunAsync("import cm_fixture69\nwith open('成果.txt','a',encoding='utf-8') as f: f.write(cm_fixture69.value)\nprint('完成')", CancellationToken.None);
        Assert.True(result.Ok, result.Error); Assert.Equal(1, calls); Assert.Contains("完成", result.Output);
        Assert.Equal("老师你好", File.ReadAllText(Path.Combine(_root, "成果.txt")));
        Assert.Single(result.Artifacts); Assert.DoesNotContain(result.Artifacts, path => path.Contains("_tools"));
    }

    [Fact]
    public async Task Workspace_package_path_is_explicitly_available()
    {
        var dir = Path.Combine(_root, "_tools", "python"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "cm_target69.py"), "value=69");
        var result = await new AgentPythonRunner(_root, new Runtime(Python)).RunAsync("import cm_target69\nprint(cm_target69.value)", CancellationToken.None);
        Assert.True(result.Ok, result.Error); Assert.Contains("69", result.Output);
    }

    [Fact]
    public async Task Failed_script_is_failed_in_ui_and_does_not_get_artifact_cards()
    {
        var output = await Call("run_python", new { code = "raise ValueError('实际错误')" });
        Assert.Equal(ToolCallEntry.StatusFailed, AiOfficeViewModel.ClassifyToolOutput(output).Status);
        Assert.Contains("ValueError", JsonDocument.Parse(output).RootElement.GetProperty("error").GetString());
        Assert.Empty(ChatItem.CreateArtifactsFromToolResult("run_python", output, _root));
        Assert.Equal(ToolCallEntry.StatusFailed, AiOfficeViewModel.ClassifyToolOutput("退出码 2\nerror").Status);
    }

    [Fact]
    public async Task Script_outputs_become_real_artifacts_and_can_be_verified()
    {
        var output = await Call("run_python", new { code = "from pathlib import Path\nPath('成绩.csv').write_text('姓名,分数\\n测试,95',encoding='utf-8')" });
        var card = Assert.Single(ChatItem.CreateArtifactsFromToolResult("run_python", output, _root));
        Assert.True(card.ArtifactVerified); Assert.Equal("成绩.csv", card.ArtifactName);
        var inspect = JsonDocument.Parse(await Call("inspect_file", new { path = "成绩.csv" })).RootElement;
        Assert.True(inspect.GetProperty("ok").GetBoolean()); Assert.Equal(64, inspect.GetProperty("sha256").GetString()!.Length);
    }

    [Fact]
    public async Task Cancellation_terminates_python_before_late_side_effect()
    {
        using var cts = new CancellationTokenSource();
        var task = new AgentPythonRunner(_root, new Runtime(Python)).RunAsync("import time\nopen('started','w').close()\ntime.sleep(20)\nopen('late','w').close()", cts.Token);
        var timer = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(_root, "started")) && timer.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(30);
        Assert.True(File.Exists(Path.Combine(_root, "started")));
        cts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(File.Exists(Path.Combine(_root, "late")));
    }

    [Fact]
    public async Task Excessive_logs_are_bounded_without_blocking_process()
    {
        var result = await new AgentPythonRunner(_root, new Runtime(Python)).RunAsync("import sys\nprint('a'*100000)\nsys.stderr.write('b'*50000)", CancellationToken.None);
        Assert.True(result.Ok); Assert.InRange(result.Output.Length, 24000, 24200); Assert.InRange(result.Error.Length, 12000, 12200);
    }

    [Fact]
    public async Task Search_prunes_tool_directories_and_text_pagination_reaches_end()
    {
        Directory.CreateDirectory(Path.Combine(_root, "_tools"));
        File.WriteAllText(Path.Combine(_root, "_tools", "名单-hidden.txt"), "hidden");
        File.WriteAllLines(Path.Combine(_root, "名单.txt"), Enumerable.Range(1, 750).Select(i => $"line{i}"));
        var search = JsonDocument.Parse(await Call("search_files", new { query = "名单" })).RootElement;
        Assert.Single(search.GetProperty("files").EnumerateArray());
        var page = JsonDocument.Parse(await Call("read_text", new { path = "名单.txt", start_line = 701, line_count = 100 })).RootElement;
        Assert.Contains("750: line750", page.GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_line").ValueKind);
    }

    [Fact]
    public async Task Exact_edit_refuses_ambiguity_and_preserves_unrelated_text()
    {
        var path = Path.Combine(_root, "教学计划.md"); File.WriteAllText(path, "开头\r\n目标：复习\r\n结尾\r\n");
        var result = JsonDocument.Parse(await Call("edit_text", new { path, old_text = "目标：复习", new_text = "目标：练习" })).RootElement;
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal("开头\r\n目标：练习\r\n结尾\r\n", File.ReadAllText(path));
        File.WriteAllText(path, "重复 重复");
        Assert.Contains("出现多次", await Call("edit_text", new { path, old_text = "重复", new_text = "替换" }));
        Assert.Equal("重复 重复", File.ReadAllText(path));
    }

    [Fact]
    public async Task Bad_arguments_and_workspace_escape_are_reported_as_errors()
    {
        Assert.Contains("工具执行失败", await Tools().ExecuteAsync("inspect_file", "{\"path\":42}", CancellationToken.None));
        Assert.Contains("路径越界", await Call("inspect_file", new { path = "../outside.txt" }));
        Assert.Null(AiFileTools.DistributionForImport("unknown_module")); Assert.Equal("Pillow", AiFileTools.DistributionForImport("PIL"));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Tools().ExecuteAsync("list_files", "{}", cts.Token));
    }
}
