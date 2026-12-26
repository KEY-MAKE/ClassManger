using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace ClassManager.App.Services;

/// <summary>仅局部题图计入 Figures。原页用于本地复核，启用个人识图核对时也用于对照 OCR。</summary>
public sealed record ExamPdfImportResult(
    string DocxPath, int Pages, int OcrPages, int Figures, IReadOnlyList<int> ReviewPages,
    IReadOnlyList<int> UnreadablePages, string? ReviewDirectory)
{
    public IReadOnlyList<ExamImportIssue> QualityIssues { get; init; } = [];
}
public sealed record ExamImportIssue(int Page, string Code, string Message);

/// <summary>按页读取文字层或 OCR，将图形按阅读顺序嵌入可编辑 Word。原始 PDF 和已有同名文件不变。</summary>
public sealed class ExamPdfImporter
{
    private readonly IAgentPythonEnvironment _environment;
    private static readonly SemaphoreSlim InstallLock = new(1, 1);

    public ExamPdfImporter(IAgentPythonEnvironment? environment = null)
        => _environment = environment ?? new AgentPythonEnvironment();

    public async Task<ExamPdfImportResult> ImportAsync(
        string pdfPath, string outputDocx, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(pdfPath)) throw new FileNotFoundException("找不到试卷 PDF。", pdfPath);
        if (!string.Equals(Path.GetExtension(pdfPath), ".pdf", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(outputDocx), ".docx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请指定 PDF 源文件和 .docx 输出文件。");

        var source = Path.GetFullPath(pdfPath);
        var target = Path.GetFullPath(outputDocx);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        progress?.Report("正在准备本机 PDF 识别组件…");
        var python = await _environment.EnsureAsync(true, progress, ct).ConfigureAwait(false);
        // 中间文件与最终 Word 同卷。成功前不发布中间结果，取消时一并清理。
        var staging = Directory.CreateDirectory(Path.Combine(directory, ".cm-pdf-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var script = Path.Combine(staging, "exam_pdf_import.py");
            await using (var resource = typeof(ExamPdfImporter).Assembly.GetManifestResourceStream(
                             "ClassManager.App.Assets.engine.exam_pdf_import.py")
                         ?? throw new InvalidOperationException("课件引擎缺少 PDF 导入组件，请检查软件版本。"))
            await using (var file = File.Create(script))
                await resource.CopyToAsync(file, ct).ConfigureAwait(false);

            foreach (var asset in new[] { "eng.traineddata", "words.tsv.gz" })
            {
                await using var resource = typeof(ExamPdfImporter).Assembly.GetManifestResourceStream(
                    "ClassManager.App.Assets.engine." + asset) ?? throw new InvalidDataException("缺少英文识别组件。");
                await using var targetFile = File.Create(Path.Combine(staging, asset));
                await resource.CopyToAsync(targetFile, ct).ConfigureAwait(false);
            }
            var packageRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassManager", "engine", "exam-pdf");
            var installed = new HashSet<string>();
            for (;;)
            {
                var run = await RunAsync(python, script, source, packageRoot, progress, ct).ConfigureAwait(false);
                if (run.ExitCode == 0) break;
                // 由导入脚本实际探测哪些模块缺失，只在需要 OCR 的页面上准备模型。
                if (run.ExitCode != 12 || run.PythonTag is null || run.Missing.Length == 0)
                    throw new InvalidOperationException("PDF 导入失败。" + run.Error);
                if (run.Missing.Any(name => !installed.Add(name)))
                    throw new InvalidOperationException("安装后仍无法加载 PDF 组件 " + string.Join("、", run.Missing)
                        + "。请检查 Python 版本和组件兼容性。");
                await InstallLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var packages = Path.Combine(packageRoot, run.PythonTag);
                    Directory.CreateDirectory(packages);
                    progress?.Report("首次使用，正在安装本机组件 " + string.Join("、", run.Missing) + "…");
                    var args = new[] { "--target", packages }.Concat(run.Missing).ToArray();
                    var install = await PackageMirrors.InstallWithFallbackAsync(
                        python, args, progress, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!install.Ok) throw new InvalidOperationException("安装 PDF 识别组件失败。" + install.Detail);
                }
                finally { InstallLock.Release(); }
            }

            var report = JsonSerializer.Deserialize<Report>(await File.ReadAllTextAsync(
                Path.Combine(staging, "report.json"), ct).ConfigureAwait(false));
            var document = Path.Combine(staging, "result.docx");
            using (var zip = ZipFile.OpenRead(document))
                if (report is null || report.Pages < 1 || zip.GetEntry("word/document.xml") is not { Length: > 0 })
                    throw new InvalidDataException("未生成有效的 Word 文档。");
            var stem = Path.GetFileNameWithoutExtension(target);
            var review = Path.ChangeExtension(target, "原页复核");
            for (var suffix = 2; Path.Exists(target) || Path.Exists(review) ||
                 Path.Exists(Path.ChangeExtension(target, ".导入检查.json")); suffix++)
            {
                target = Path.Combine(directory, $"{stem} ({suffix}).docx");
                review = Path.ChangeExtension(target, "原页复核");
            }
            ct.ThrowIfCancellationRequested();
            if (report.ReviewPages.Length > 0)
                Directory.Move(Path.Combine(staging, "review"), review);
            File.Move(document, target);
            File.Copy(Path.Combine(staging, "report.json"), Path.ChangeExtension(target, ".导入检查.json"));
            progress?.Report($"已生成可编辑 Word，共 {report.Pages} 页原稿，识别 {report.OcrPages} 页扫描件，保留 {report.Figures} 张题图。");
            if (report.ReviewPages.Length > 0)
                progress?.Report($"请核对《{Path.GetFileName(source)}》第 {string.Join("、", report.ReviewPages)} 页的文字和图示。原页保存在 {review}");
            return new(target, report.Pages, report.OcrPages, report.Figures, report.ReviewPages,
                report.UnreadablePages, report.ReviewPages.Length > 0 ? review : null)
                { QualityIssues = report.QualityIssues ?? [] };
        }
        finally
        {
            try { Directory.Delete(staging, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed record Report(int Pages, int OcrPages, int Figures, int[] ReviewPages, int[] UnreadablePages,
        ExamImportIssue[]? QualityIssues);
    private sealed record Run(int ExitCode, string? PythonTag, string[] Missing, string Error);

    private static async Task<Run> RunAsync(string python, string script, string source,
        string packageRoot, IProgress<string>? progress, CancellationToken ct)
    {
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["OMP_THREAD_LIMIT"] = "2";
        foreach (var arg in new[] { "-X", "utf8", "-u", script, source, packageRoot })
            start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 PDF 识别组件。");
        using var cancel = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        string? pythonTag = null;
        string[] missing = [];
        string? error = null;
        var stderr = process.StandardError.ReadToEndAsync();
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("STEP|", StringComparison.Ordinal)) progress?.Report(line[5..]);
            else if (line.StartsWith("ERROR|", StringComparison.Ordinal)) error = line[6..];
            else if (line.StartsWith("INSTALL|", StringComparison.Ordinal))
            {
                var fields = line.Split('|');
                if (fields.Length < 3 || !fields[1].All(char.IsAsciiDigit) || fields[1].Length is < 3 or > 6) continue;
                pythonTag = fields[1];
                missing = fields.Skip(2).Where(s => s is "PyMuPDF" or "python-docx" or "rapidocr-onnxruntime").ToArray();
            }
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        var detail = (await stderr.ConfigureAwait(false)).Trim();
        ct.ThrowIfCancellationRequested();
        return new(process.ExitCode, pythonTag, missing, error ??
            (detail.Length == 0 ? $"组件退出码 {process.ExitCode}" : detail[^Math.Min(500, detail.Length)..]));
    }
}
