using System.IO;
using System.IO.Compression;
using System.Text.Json;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;

// 默认仅验证真实 Python/扩展库链路。--live 才使用内置 API 做一次虚构数据任务，会产生少量用量。
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.tmp-agent-smoke", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
Directory.CreateDirectory(root);
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
var progress = new Progress<string>(message => Console.WriteLine(message));
IAgentPythonEnvironment environment = new SmokeEnvironment(ToolInstaller.FindBundledPython());
var tools = new AiFileTools(new AiSettings { WorkspaceDirectory = root }, _ => Task.FromResult(true), environment, progress);
var evidence = new List<object>();
try
{
    // 强制首轮使用内置 ._pth 运行时，证明没有系统 Python 的标准库任务也能执行。
    var bundled = ToolInstaller.FindBundledPython();
    if (bundled is not null)
    {
        var packages = Path.Combine(root, "_tools", "python"); Directory.CreateDirectory(packages);
        await File.WriteAllTextAsync(Path.Combine(packages, "cm_embedded_probe.py"), "value='内置环境可用'", cts.Token);
        var embedded = new AgentPythonEnvironment(() => new[] { bundled });
        var check = await new AgentPythonRunner(root, embedded, progress).RunAsync("import cm_embedded_probe\nprint(cm_embedded_probe.value)", cts.Token);
        if (!check.Ok || !check.Output.Contains("内置环境可用")) throw new InvalidOperationException("内置隔离运行时导入工作区扩展失败。");
        evidence.Add(new { step = "embedded_pth_import", ok = true });
        Console.WriteLine("PASS embedded ._pth + workspace import");
    }
    var local = await tools.ExecuteAsync("run_python", JsonSerializer.Serialize(new { code = "import xlsxwriter\nbook=xlsxwriter.Workbook('本地验收.xlsx')\nsheet=book.add_worksheet('虚构成绩')\nsheet.write_row(0,0,['代号','分数'])\nsheet.write_row(1,0,['样本A',95])\nbook.close()\nprint('完成')" }), cts.Token);
    if (AiOfficeViewModel.ClassifyToolOutput(local).Status != ToolCallEntry.StatusSuccess) throw new InvalidOperationException(local);
    var cards = ChatItem.CreateArtifactsFromToolResult("run_python", local, root);
    if (cards.Count != 1 || !cards[0].ArtifactVerified) throw new InvalidOperationException("产物卡未校验通过。");
    using (var zip = ZipFile.OpenRead(Path.Combine(root, "本地验收.xlsx")))
        if (zip.GetEntry("xl/workbook.xml") is null) throw new InvalidOperationException("Excel 结构无效。");
    evidence.Add(new { step = "auto_dependency_excel", ok = true, artifacts = cards.Select(c => c.ArtifactName) });
    Console.WriteLine("PASS dependency preparation + Python + valid Excel + artifact");

    if (args.Contains("--live"))
    {
        var chat = new AiChatService();
        var history = new List<AiMessage> { new() { Role = "user", Content = "这是发布验收，只用虚构数据：请先 inspect_environment，然后必须用 run_python 和 xlsxwriter 生成名为 AI验收.xlsx 的表格，包含代号样本A/样本B，分数95/82。最后 inspect_file 核实，告诉我完成即可。不要搜索网页。" } };
        var done = false; var calls = new List<string>();
        // 仅验收脚本的预算保护；产品没有轮次上限。
        for (var turn = 0; turn < 12 && !done; turn++)
        {
            var response = await chat.CompleteAsync(history, AiFileTools.Specs, null, cts.Token);
            if (!response.Ok) throw new InvalidOperationException("真实模型请求失败：" + response.Error);
            history.Add(new AiMessage { Role = "assistant", Content = response.Content, ToolCalls = response.ToolCalls.ToList() });
            foreach (var call in response.ToolCalls)
            {
                var result = await tools.ExecuteAsync(call.Name, call.Arguments, cts.Token);
                var status = AiOfficeViewModel.ClassifyToolOutput(result).Status;
                Console.WriteLine($"{call.Name}: {status}"); calls.Add(call.Name);
                history.Add(new AiMessage { Role = "tool", ToolCallId = call.Id, ToolName = call.Name, Content = result });
            }
            done = response.ToolCalls.Count == 0;
        }
        if (!done || !File.Exists(Path.Combine(root, "AI验收.xlsx")) || !calls.Contains("run_python") || !calls.Contains("inspect_file"))
            throw new InvalidOperationException("真实模型未完成生成与核实链路。");
        var read = AiDocumentReader.Read(Path.Combine(root, "AI验收.xlsx"));
        if (!read.Ok || !read.Text.Contains("95") || !read.Text.Contains("82")) throw new InvalidOperationException("真实模型产物内容不符合要求。");
        evidence.Add(new { step = "live_model", ok = true, tools = calls, model = chat.LastUsedModel });
        Console.WriteLine("PASS live model tool chain and workbook readback");
    }
    await File.WriteAllTextAsync(Path.Combine(root, "result.json"), JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }), cts.Token);
    Console.WriteLine("Evidence: " + root);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1;
}

// 模拟首先只有内置运行时，安装扩展时再切换完整 Python；不卸载开发机现有环境。
sealed class SmokeEnvironment(string? bundled) : IAgentPythonEnvironment
{
    private bool _pipReady;
    public async Task<string> EnsureAsync(bool needsPip, IProgress<string>? progress, CancellationToken ct)
    {
        if (needsPip || _pipReady || bundled is null)
        {
            var result = await new AgentPythonEnvironment().EnsureAsync(needsPip, progress, ct);
            _pipReady |= needsPip;
            return result;
        }
        return await new AgentPythonEnvironment(() => new[] { bundled }).EnsureAsync(false, progress, ct);
    }
}
