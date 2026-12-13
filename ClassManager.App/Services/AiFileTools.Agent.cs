using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassManager.App.Models;

namespace ClassManager.App.Services;

public sealed partial class AiFileTools
{
    private static IReadOnlyList<AiToolSpec> ExtendedSpecs => new AiToolSpec[]
    {
        new() { Name = "inspect_environment", Description = "检查当前会话真实工作目录、权限、Python/Node 候选路径及自动准备能力，不安装任何东西。", ParametersJson = """{"type":"object","properties":{}}""" },
        new() { Name = "prepare_python", Description = "自动检查并准备 Python；没有可用环境时先解压内置运行时，失败再自动下载安装。needs_pip=true 时准备可装扩展库的完整环境。可取消。", ParametersJson = """{"type":"object","properties":{"needs_pip":{"type":"boolean"}}}""" },
        new() { Name = "search_files", Description = "递归按文件名包含 query 检索文件，返回最多 100 条相对路径，跳过工具包、链接目录。不搜索文件正文。", ParametersJson = """{"type":"object","properties":{"path":{"type":"string"},"query":{"type":"string"}},"required":["query"]}""" },
        new() { Name = "inspect_file", Description = "检查文件是否存在、大小、修改时间和 SHA256（100MB 内），用于执行后核实产物。", ParametersJson = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""" },
        new() { Name = "read_text", Description = "分段读取 UTF-8 文本/代码/CSV，start_line 从 1 开始，line_count 最多 300，返回行号与下一段位置。Word/Excel/PPT 请用 read_file。", ParametersJson = """{"type":"object","properties":{"path":{"type":"string"},"start_line":{"type":"integer","minimum":1},"line_count":{"type":"integer","minimum":1,"maximum":300}},"required":["path"]}""" },
        new() { Name = "edit_text", Description = "精确修改 UTF-8 文本文件：old_text 必须唯一匹配，否则拒绝；new_text 替换该片段。先读取原文。保留文件其他内容，遵循现有写入确认。", ParametersJson = """{"type":"object","properties":{"path":{"type":"string"},"old_text":{"type":"string"},"new_text":{"type":"string"}},"required":["path","old_text","new_text"]}""" },
    };

    private string InspectEnvironment() => JsonSerializer.Serialize(new
    {
        ok = true, workspace = ResolvePath("", true), permission = _settings.PermissionMode.ToString(),
        python_candidate = ToolInstaller.FindPython(), node = ToolInstaller.FindNode(),
        python_auto_prepare = true, package_directory = CreateInstaller().PythonToolsDirectory,
        note = "候选路径不代表环境通过检查；prepare_python 会实际验证。脚本在当前工作区执行，但不是操作系统级沙箱。"
    });

    private async Task<string> PreparePythonAsync(bool needsPip, CancellationToken ct)
    {
        var python = await _pythonEnvironment.EnsureAsync(needsPip, _progress, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { ok = true, python, pip_ready = needsPip, workspace = ResolvePath("", true) });
    }

    private string SearchFiles(string path, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("query 不能为空。");
        var root = ResolvePath(path, true);
        var matches = new List<string>(); var scanned = 0;
        foreach (var file in AgentWorkspaceFiles.Enumerate(root))
        {
            ct.ThrowIfCancellationRequested();
            if (++scanned > 10000) break;
            if (!Path.GetFileName(file).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add(Path.GetRelativePath(root, file));
            if (matches.Count >= 100) break;
        }
        return JsonSerializer.Serialize(new { ok = true, root, files = matches, scanned, truncated = matches.Count >= 100 || scanned > 10000 });
    }

    private string InspectFile(string path)
    {
        var full = ResolvePath(path); var info = new FileInfo(full);
        if (!info.Exists) return JsonSerializer.Serialize(new { ok = false, error = "文件不存在", path = full });
        string? hash = null;
        if (info.Length <= 100 * 1024 * 1024) { using var stream = File.OpenRead(full); hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
        return JsonSerializer.Serialize(new { ok = true, path = full, size = info.Length, modified_utc = info.LastWriteTimeUtc, sha256 = hash });
    }

    private static void ValidateText(string full)
    {
        if (!File.Exists(full)) throw new FileNotFoundException("文件不存在", full);
        if (new FileInfo(full).Length > 10 * 1024 * 1024) throw new InvalidOperationException("文本超过 10MB，请用 run_python 分块处理。");
        var probe = AiDocumentReader.Read(full);
        if (probe.Kind != AiDocumentReader.Kind.Text || probe.Text.Contains('\0')) throw new InvalidOperationException("仅支持文本文件；Office 文档请用 read_file 或 Python 处理。");
    }

    private string ReadTextRange(string path, int start, int count, CancellationToken ct)
    {
        var full = ResolvePath(path); ValidateText(full);
        if (start < 1 || count is < 1 or > 300) throw new ArgumentException("start_line 从 1 开始；line_count 为 1–300。");
        using var reader = new StreamReader(full, new UTF8Encoding(false, true), true);
        string? line; var index = 0; var text = new StringBuilder(); var taken = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested(); index++;
            if (index < start) continue;
            if (line.Length > 20000) throw new InvalidOperationException("单行过长，请用 run_python 按字符分段读取。");
            if (taken >= count || text.Length + line.Length > 24000) break;
            text.Append(index).Append(": ").AppendLine(line); taken++;
        }
        return JsonSerializer.Serialize(new { ok = true, content = text.ToString(), next_line = line is null ? (int?)null : start + taken });
    }

    private async Task<string> EditTextAsync(string path, string oldText, string newText, CancellationToken ct)
    {
        var full = ResolvePath(path); ValidateText(full);
        if (string.IsNullOrEmpty(oldText)) throw new ArgumentException("old_text 不能为空。");
        var original = await File.ReadAllTextAsync(full, new UTF8Encoding(false, true), ct).ConfigureAwait(false);
        var index = original.IndexOf(oldText, StringComparison.Ordinal);
        if (index < 0) throw new InvalidOperationException("未找到原文，请重新读取文件后修改。");
        if (original.IndexOf(oldText, index + 1, StringComparison.Ordinal) >= 0) throw new InvalidOperationException("原文出现多次，请补充上下文以唯一匹配。");
        var updated = original[..index] + newText + original[(index + oldText.Length)..];
        if (!await ConfirmWriteAsync(full, updated, ct).ConfigureAwait(false)) return "用户拒绝了这次修改。";
        if (await File.ReadAllTextAsync(full, ct).ConfigureAwait(false) != original) throw new InvalidOperationException("文件在确认期间发生变化，请重新读取。");
        await File.WriteAllTextAsync(full, updated, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { ok = true, replacements = 1, artifacts = new[] { full } });
    }

    // 仅映射明确的常用库；不把任意 import 名当 PyPI 包名安装。
    public static string? DistributionForImport(string module) => module switch
    {
        "PIL" => "Pillow", "docx" => "python-docx", "pptx" => "python-pptx", "fitz" => "PyMuPDF",
        "cv2" => "opencv-python-headless", "bs4" => "beautifulsoup4", "sklearn" => "scikit-learn",
        "pandas" or "openpyxl" or "pypdf" or "pdfplumber" or "reportlab" or "matplotlib" or "numpy" or "requests" or "xlsxwriter" => module,
        _ => null
    };

    private async Task<bool> PrepareMissingPackagesAsync(IReadOnlyList<string> modules, CancellationToken ct)
    {
        var packages = modules.Select(DistributionForImport).ToArray();
        if (packages.Any(p => p is null)) return false;
        foreach (var package in packages.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _progress?.Report($"脚本需要 {package}，正在准备扩展库…");
            var result = await InstallToolAsync(package!, "python", ct).ConfigureAwait(false);
            if (!result.StartsWith("已安装", StringComparison.Ordinal))
                throw new InvalidOperationException(result);
        }
        return true;
    }
}
