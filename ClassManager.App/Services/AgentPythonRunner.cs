using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClassManager.App.Services;

public sealed record AgentScriptResult(bool Ok, int ExitCode, string Output, string Error, IReadOnlyList<string> MissingModules, IReadOnlyList<string> Artifacts);

/// <summary>解析并检查 import 后才执行用户脚本；不因失败自动重放可能有副作用的代码。</summary>
public sealed class AgentPythonRunner(string workspace, IAgentPythonEnvironment environment, IProgress<string>? progress = null,
    Func<IReadOnlyList<string>, CancellationToken, Task<bool>>? preparePackages = null)
{
    public async Task<AgentScriptResult> RunAsync(string code, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace);
        var python = await environment.EnsureAsync(false, progress, ct).ConfigureAwait(false);
        var script = Path.Combine(Path.GetTempPath(), "cm_agent_" + Guid.NewGuid().ToString("N") + ".py");
        await File.WriteAllTextAsync(script, code, new UTF8Encoding(false), ct).ConfigureAwait(false);
        var packages = Path.Combine(workspace, "_tools", "python");
        // 显式插入 sys.path；嵌入式 Python 的 ._pth 隔离模式不会读取 PYTHONPATH。
        var setup = "import sys;sys.path.insert(0," + JsonSerializer.Serialize(packages) + ");";
        try
        {
            progress?.Report("正在检查脚本语法和所需扩展库…");
            var probe = Create(python, setup + "import ast,importlib.util,json;tree=ast.parse(open(sys.argv[1],encoding='utf-8-sig').read());names=set();" + "\nfor n in tree.body:\n if isinstance(n,ast.Import):names.update(a.name.split('.')[0] for a in n.names)\n elif isinstance(n,ast.ImportFrom) and n.module and n.level==0:names.add(n.module.split('.')[0])\nprint(json.dumps(sorted(n for n in names if importlib.util.find_spec(n) is None)))", script);
            var check = await AgentProcess.RunAsync(probe, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (check.ExitCode != 0) return new(false, check.ExitCode, check.Output, check.Error, Array.Empty<string>(), Array.Empty<string>());
            var missing = JsonSerializer.Deserialize<string[]>(check.Output.Trim()) ?? Array.Empty<string>();
            if (missing.Length > 0 && preparePackages is not null && await preparePackages(missing, ct).ConfigureAwait(false))
            {
                // 安装可能切换到完整 Python。只重做预检；用户脚本至此尚未执行。
                return await new AgentPythonRunner(workspace, environment, progress).RunAsync(code, ct).ConfigureAwait(false);
            }
            if (missing.Length > 0)
                return new(false, -3, "", "脚本尚未执行。缺少模块：" + string.Join(", ", missing) + "。请调用 install_tool 安装后重新提交脚本；不要让老师手动安装 Python。", missing, Array.Empty<string>());
            var before = Inventory();
            progress?.Report("正在执行 Python 脚本…");
            var info = Create(python, setup + "import runpy;runpy.run_path(sys.argv[1],run_name='__main__')", script);
            var run = await AgentProcess.RunAsync(info, ct).ConfigureAwait(false);
            var after = Inventory();
            var files = after.Where(p => !before.TryGetValue(p.Key, out var old) || old != p.Value).Select(p => p.Key).Take(30).ToArray();
            return new(run.ExitCode == 0, run.ExitCode, run.Output, run.Error, Array.Empty<string>(), files);
        }
        finally { try { File.Delete(script); } catch { } }
    }

    private ProcessStartInfo Create(string python, string code, string script)
    {
        var info = new ProcessStartInfo(python) { WorkingDirectory = workspace };
        info.ArgumentList.Add("-u"); info.ArgumentList.Add("-c"); info.ArgumentList.Add(code); info.ArgumentList.Add(script);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        return info;
    }

    private Dictionary<string, (long Size, long Time)> Inventory()
    {
        var files = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in AgentWorkspaceFiles.Enumerate(workspace).Take(5000))
        {
            var relative = Path.GetRelativePath(workspace, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "_tools" or "__pycache__" or ".git")) continue;
            try { var info = new FileInfo(file); files[file] = (info.Length, info.LastWriteTimeUtc.Ticks); } catch { }
        }
        return files;
    }
}
