using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClassManager.App.Services;

/// <summary>
/// PDF → Word 转换。
/// <para>
/// <b>算法部分</b>：用 <c>pdf2docx</c>（基于 PyMuPDF），能还原段落、表格、图片位置，
/// 纯离线、不上传文件 —— 试卷这种敏感内容不能往外发。
/// </para>
/// <para>
/// <b>AI 部分</b>：转换完可以让模型读一遍 docx，修掉 pdf2docx 常见的毛病
/// （段落被拆碎、表格错位、页眉页脚混进正文）。这一步是可选的，
/// 由调用方决定要不要做。
/// </para>
/// </summary>
public sealed class PdfToWordService
{
    /// <summary>pdf2docx 依赖的包不少（PyMuPDF / opencv 等），首次装约 50MB。</summary>
    private const string RequiredModule = "pdf2docx";

    /// <summary>OCR 引擎：PaddleOCR 的 ONNX 版，纯 pip 安装、自带模型、纯离线。</summary>
    private const string OcrModule = "rapidocr_onnxruntime";

    /// <summary>写 docx 用（python-docx，import 名是 docx）。</summary>
    private const string DocxModule = "docx";

    /// <summary>PyMuPDF 用来渲染页面；import 名是 pymupdf，老版本只有 fitz。</summary>
    private const string PymupdfModule = "pymupdf";

    /// <summary>一页提取到的文字少于这个数，就当这一页没有文字层。</summary>
    private const int MinTextCharsPerPage = 10;

    /// <summary>转换结果。</summary>
    public sealed record ConvertResult(
        bool Ok,
        string Message,
        string? OutputPath,
        bool EngineInstalledNow);

    /// <summary>
    /// 文字层检测结果。
    /// <para>
    /// 判断依据：逐页 <c>get_text()</c>，少于 <see cref="MinTextCharsPerPage"/> 个字的页面算「空页」。
    /// 过半页是空页 → 判定为扫描件（只有图像、没有文字层）。
    /// </para>
    /// </summary>
    public sealed record TextLayerInfo(bool Ok, int Pages, int EmptyPages, int TextChars, string Message)
    {
        /// <summary>多数页没有文字层 → 扫描件。1 页的 PDF 只要没文字也算。</summary>
        public bool IsScanned => Ok && Pages > 0 && EmptyPages * 2 > Pages;
    }

    /// <summary>OCR 转换结果。</summary>
    public sealed record OcrResult(
        bool Ok,
        string Message,
        string? OutputPath,
        int Pages,
        int Chars,
        double Seconds,
        double Confidence);

    /// <summary>
    /// 把 PDF 转成 docx。
    /// </summary>
    /// <param name="pdfPath">源 PDF 的绝对路径。</param>
    /// <param name="outputPath">输出 docx 绝对路径；传 null 则同名 .docx。</param>
    public async Task<ConvertResult> ConvertAsync(
        string pdfPath,
        string? outputPath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pdfPath))
        {
            return new ConvertResult(false, $"文件不存在：{pdfPath}", null, false);
        }

        if (!string.Equals(Path.GetExtension(pdfPath), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return new ConvertResult(false, "只能转换 .pdf 文件。", null, false);
        }

        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.ChangeExtension(pdfPath, ".docx")
            : outputPath;

        // 1) 需要带 pip 的完整 Python
        progress?.Report("正在准备 Python 环境…");

        var python = await PythonBootstrap.EnsureAsync(
            new Progress<string>(s => progress?.Report(s)), ct).ConfigureAwait(false);

        if (!python.Ok || python.PythonPath is null)
        {
            return new ConvertResult(
                false,
                "PDF 转换需要 Python 环境，自动安装失败：" + python.Message,
                null,
                python.InstalledNow);
        }

        var interpreter = python.PythonPath;

        // 2) 确保 pdf2docx 已安装
        var installedNow = false;

        if (!await HasModuleAsync(interpreter, RequiredModule, ct).ConfigureAwait(false))
        {
            progress?.Report($"正在安装转换引擎 {RequiredModule}（约 50MB，仅首次）…");

            var install = await PipInstallAsync(interpreter, RequiredModule, ct).ConfigureAwait(false);

            if (!install.Ok)
            {
                return new ConvertResult(
                    false,
                    "安装转换引擎失败：" + install.Message + "\n（可以稍后重试，或检查网络）",
                    null,
                    python.InstalledNow);
            }

            installedNow = true;
        }

        // 3) 执行转换
        progress?.Report("正在转换，请稍候…");

        var script =
            "import sys\n" +
            "from pdf2docx import Converter\n" +
            $"cv = Converter({ToPyLiteral(pdfPath)})\n" +
            "try:\n" +
            $"    cv.convert({ToPyLiteral(target)})\n" +
            "finally:\n" +
            "    cv.close()\n" +
            "print('CONVERT_OK')\n";

        var run = await RunPythonAsync(interpreter, script, TimeSpan.FromMinutes(10), ct)
            .ConfigureAwait(false);

        if (!run.Ok || !run.Output.Contains("CONVERT_OK", StringComparison.Ordinal))
        {
            var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error;

            if (detail.Length > 600)
            {
                detail = detail[^600..];
            }

            return new ConvertResult(
                false,
                "转换失败：" + detail.Trim(),
                null,
                python.InstalledNow || installedNow);
        }

        if (!File.Exists(target))
        {
            return new ConvertResult(false, "转换完成但没生成文件，请检查输出目录权限。", null, installedNow);
        }

        var size = new FileInfo(target).Length;

        return new ConvertResult(
            true,
            $"转换完成：{Path.GetFileName(target)}（{size / 1024} KB）",
            target,
            python.InstalledNow || installedNow);
    }

    /// <summary>
    /// 检测 PDF 有没有文字层（判断是不是扫描件）。
    /// <para>
    /// 只做逐页 <c>get_text()</c>，不渲染、不 OCR —— 几百页也是秒级，不影响有文字层 PDF 的老流程速度。
    /// </para>
    /// </summary>
    public async Task<TextLayerInfo> DetectTextLayerAsync(
        string pdfPath,
        string python,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var script = DetectScript.Replace("__PDF__", ToPyLiteral(pdfPath));

        var run = await RunPythonAsync(python, script, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

        // 第一次跑失败最常见的原因是 PyMuPDF 还没装（全新机器第一次转换）。
        // 它本来就是 pdf2docx 的依赖，装上不亏；装完重试一次。
        if ((!run.Ok || !run.Output.Contains("DETECT_OK", StringComparison.Ordinal))
            && !await HasModuleAsync(python, PymupdfModule, "fitz", ct).ConfigureAwait(false))
        {
            progress?.Report("正在安装 PDF 渲染组件（约 20MB，仅首次）…");

            var install = await PipInstallAsync(python, PymupdfModule, ct).ConfigureAwait(false);

            if (install.Ok)
            {
                run = await RunPythonAsync(python, script, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
        }

        if (!run.Ok || !run.Output.Contains("DETECT_OK", StringComparison.Ordinal))
        {
            var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error;
            return new TextLayerInfo(false, 0, 0, 0, Summarize(detail));
        }

        return new TextLayerInfo(
            true,
            ReadNumber(run.Output, "PAGES|"),
            ReadNumber(run.Output, "EMPTY|"),
            ReadNumber(run.Output, "CHARS|"),
            string.Empty);
    }

    /// <summary>
    /// 扫描件专用：渲染每页 → OCR → 版面重排 → 生成可编辑文字的 docx。
    /// <para>
    /// 依赖只在走这条路时才检查/安装（<c>pymupdf</c> / <c>rapidocr_onnxruntime</c> / <c>docx</c>），
    /// 有文字层的 PDF 不会被 OCR 依赖卡住。
    /// </para>
    /// </summary>
    /// <param name="pdfPath">源 PDF。</param>
    /// <param name="outputPath">输出 docx；null 则同名 .docx。</param>
    /// <param name="python">带 pip 的 Python 解释器（由调用方用 PythonBootstrap 准备好）。</param>
    public async Task<OcrResult> ConvertScannedAsync(
        string pdfPath,
        string? outputPath,
        string python,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pdfPath))
        {
            return Fail("文件不存在：" + pdfPath);
        }

        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.ChangeExtension(pdfPath, ".docx")
            : outputPath;

        var installed = false;

        // 1) 渲染用 PyMuPDF
        var fitz = await EnsureModuleAsync(
            python, PymupdfModule, "fitz", "PDF 渲染组件", "约 20MB", progress, ct).ConfigureAwait(false);

        if (!fitz.Ok)
        {
            return Fail("OCR 需要 PDF 渲染组件（PyMuPDF），安装失败：" + fitz.Message);
        }

        installed |= fitz.InstalledNow;

        // 2) OCR 引擎（约 15MB 模型 + onnxruntime）
        var ocr = await EnsureModuleAsync(
            python, OcrModule, null, "OCR 识别引擎", "约 60MB", progress, ct).ConfigureAwait(false);

        if (!ocr.Ok)
        {
            return Fail("OCR 引擎安装失败：" + ocr.Message + "\n（可以稍后重试，或检查网络）");
        }

        installed |= ocr.InstalledNow;

        // 3) 写 docx
        var docx = await EnsureModuleAsync(
            python, DocxModule, null, "Word 生成组件", "约 5MB", progress, ct).ConfigureAwait(false);

        if (!docx.Ok)
        {
            return Fail("Word 生成组件（python-docx）安装失败：" + docx.Message);
        }

        installed |= docx.InstalledNow;

        // 4) 逐页渲染 + 识别 + 写文档
        progress?.Report("正在识别扫描件文字（每页约 2~5 秒）…");

        var script = OcrScript
            .Replace("__PDF__", ToPyLiteral(pdfPath))
            .Replace("__OUT__", ToPyLiteral(target));

        var run = await RunPythonStreamingAsync(python, script, TimeSpan.FromMinutes(60), progress, ct)
            .ConfigureAwait(false);

        if (!run.Ok || !run.Output.Contains("OCR_OK", StringComparison.Ordinal))
        {
            var detail = ExtractFailLine(run.Output);

            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = Summarize(string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error);
            }

            return Fail("扫描件 OCR 失败：" + detail);
        }

        if (!File.Exists(target))
        {
            return Fail("OCR 完成但没生成文件，请检查输出目录权限。");
        }

        var pages = ReadNumber(run.Output, "OCR_STATS|");
        var chars = ReadNumber(run.Output, "OCR_STATS|", 2);
        var seconds = ReadDouble(run.Output, "OCR_STATS|", 3);
        var conf = ReadDouble(run.Output, "OCR_STATS|", 4);

        return new OcrResult(
            true,
            $"OCR 转换完成：{Path.GetFileName(target)}（{pages} 页 · {chars} 字 · 用时 {seconds:F0} 秒 · 平均置信度 {conf * 100:F0}%）"
            + (installed ? "（这次顺带装了 OCR 组件，下次会快很多）" : string.Empty),
            target,
            pages,
            chars,
            seconds,
            conf);

        OcrResult Fail(string message) => new(false, message, null, 0, 0, 0, 0);
    }

    /// <summary>
    /// 提取 PDF 的文字层。返回空字符串表示提取失败，原因见 <see cref="LastExtractError"/>。
    /// </summary>
    public async Task<string> ExtractPdfTextAsync(
        string pdfPath,
        string pythonExe,
        CancellationToken ct = default)
    {
        // 模块名必须兼容：新版叫 pymupdf，老版只有 fitz。
        // 原来这里只写 import pymupdf，在装着老版 PyMuPDF 的机器上会 ImportError，
        // 上层拿到空字符串就误判成「扫描件没有文本层」。
        // 而检测方法因为写了 fallback 是好的 —— 于是出现
        // 「检测到 3387 字，提取却说没有文字层」这种自相矛盾的日志。
        var script = ExtractScript.Replace("__PDF__", ToPyLiteral(pdfPath));

        var run = await RunPythonAsync(pythonExe, script, TimeSpan.FromMinutes(5), ct)
            .ConfigureAwait(false);

        if (!run.Ok || !run.Output.Contains("EXTRACT_OK", StringComparison.Ordinal))
        {
            // 不吞错误：上层能拿到真实原因，而不是笼统的「没有文本层」
            var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error;
            LastExtractError = Summarize(detail);
            return string.Empty;
        }

        LastExtractError = null;
        return run.Output;
    }

    /// <summary>最近一次 PDF 文本提取失败的原因（成功为 null）。</summary>
    public string? LastExtractError { get; private set; }

    private const string ExtractScript = """
import sys
sys.stdout.reconfigure(encoding='utf-8', errors='replace')
try:
    import pymupdf
except ImportError:
    import fitz as pymupdf

doc = pymupdf.open(__PDF__)
try:
    for i, page in enumerate(doc, 1):
        print('=== 第 %d 页 ===' % i)
        print(page.get_text('text'))
finally:
    doc.close()

print('EXTRACT_OK')
""";

    /// <summary>
    /// 检查模块是否已安装；没装就装。
    /// <para><paramref name="fallbackModule"/> 用于 import 名不统一的包（PyMuPDF 老版本只认 fitz）。</para>
    /// </summary>
    private static async Task<(bool Ok, bool InstalledNow, string Message)> EnsureModuleAsync(
        string python,
        string module,
        string? fallbackModule,
        string label,
        string sizeHint,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (await HasModuleAsync(python, module, fallbackModule, ct).ConfigureAwait(false))
        {
            return (true, false, string.Empty);
        }

        progress?.Report($"正在安装{label}（{sizeHint}，仅首次）…");

        var install = await PipInstallAsync(python, module, ct).ConfigureAwait(false);

        return install.Ok ? (true, true, string.Empty) : (false, false, install.Message);
    }

    /// <summary>检查某个 Python 模块能不能用（只查安装位置，不做 import，快且不受运行时错误影响）。</summary>
    private static async Task<bool> HasModuleAsync(
        string python,
        string module,
        string? fallbackModule,
        CancellationToken ct)
    {
        var names = fallbackModule is null
            ? $"['{module}']"
            : $"['{module}', '{fallbackModule}']";

        var script =
            "import importlib.util as u\n" +
            $"ok = any(u.find_spec(n) is not None for n in {names})\n" +
            "print('HAS_MODULE' if ok else 'NO_MODULE')\n";

        var run = await RunPythonAsync(python, script, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

        return run.Ok && run.Output.Contains("HAS_MODULE", StringComparison.Ordinal);
    }

    /// <summary>检查某个 Python 模块能不能 import。</summary>
    private static async Task<bool> HasModuleAsync(string python, string module, CancellationToken ct)
    {
        var run = await RunPythonAsync(
            python,
            $"import {module}\nprint('HAS_MODULE')\n",
            TimeSpan.FromSeconds(60),
            ct).ConfigureAwait(false);

        return run.Ok && run.Output.Contains("HAS_MODULE", StringComparison.Ordinal);
    }

    /// <summary>用国内镜像装包。</summary>
    private static async Task<(bool Ok, string Message)> PipInstallAsync(
        string python,
        string package,
        CancellationToken ct)
    {
        var startInfo = NewPythonStartInfo(python);

        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add("pip");
        startInfo.ArgumentList.Add("install");
        startInfo.ArgumentList.Add("--disable-pip-version-check");
        startInfo.ArgumentList.Add("--no-input");
        startInfo.ArgumentList.Add("--index-url");
        startInfo.ArgumentList.Add("https://pypi.tuna.tsinghua.edu.cn/simple");
        startInfo.ArgumentList.Add("--trusted-host");
        startInfo.ArgumentList.Add("pypi.tuna.tsinghua.edu.cn");
        startInfo.ArgumentList.Add(package);

        var run = await RunProcessAsync(startInfo, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);

        if (run.Ok)
        {
            return (true, "ok");
        }

        var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error;

        if (detail.Length > 500)
        {
            detail = detail[^500..];
        }

        return (false, detail.Trim());
    }

    private static ProcessStartInfo NewPythonStartInfo(string python) => new(python)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    private static async Task<(bool Ok, string Output, string Error)> RunPythonAsync(
        string python,
        string code,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var startInfo = NewPythonStartInfo(python);

        // 关键：Python 的 stdout 默认跟随系统编码（中文 Windows 是 GBK）。
        // PDF 里常有 GBK 编不了的字符（数学符号 ∁ U+2201、生僻字等），
        // print() 一遇到就抛 UnicodeEncodeError，整段提取直接失败。
        // 这里强制 UTF-8，和 StandardOutputEncoding 对上。
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";

        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(code);

        return await RunProcessAsync(startInfo, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 跑 Python 脚本，同时把带 <c>STEP|</c> 前缀的行实时转成进度。
    /// <para>逐页 OCR 可能要几分钟，不实时回显用户会以为卡死。</para>
    /// </summary>
    private static async Task<(bool Ok, string Output, string Error)> RunPythonStreamingAsync(
        string python,
        string code,
        TimeSpan timeout,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var startInfo = NewPythonStartInfo(python);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(code);

        // 中文进度行必须按 UTF-8 出来（默认跟随系统 locale，中文系统会是 GBK）
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";

        using var process = Process.Start(startInfo);

        if (process is null)
        {
            return (false, string.Empty, "无法启动进程。");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var output = new StringBuilder();

        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(cts.Token);

            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                output.AppendLine(line);

                if (progress is not null && line.StartsWith("STEP|", StringComparison.Ordinal))
                {
                    progress.Report(line[5..]);
                }
            }

            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);

            return (process.ExitCode == 0, output.ToString(), await errorTask.ConfigureAwait(false));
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

            return (false, output.ToString(), "执行超时。");
        }
    }

    private static async Task<(bool Ok, string Output, string Error)> RunProcessAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var process = Process.Start(startInfo);

        if (process is null)
        {
            return (false, string.Empty, "无法启动进程。");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(cts.Token);

            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);

            return (process.ExitCode == 0, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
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

            return (false, string.Empty, "执行超时。");
        }
    }

    /// <summary>从脚本输出里取 <c>KEY|值|值…</c> 的第 <paramref name="index"/> 个数值。</summary>
    private static double ReadDouble(string output, string key, int index = 1)
    {
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith(key, StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line[key.Length..].Trim().Split('|');

            if (parts.Length >= index
                && double.TryParse(parts[index - 1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return 0;
    }

    private static int ReadNumber(string output, string key, int index = 1) =>
        (int)Math.Round(ReadDouble(output, key, index));

    /// <summary>取脚本自己报的失败原因（<c>OCR_FAIL|…</c> 行）。</summary>
    private static string ExtractFailLine(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("OCR_FAIL|", StringComparison.Ordinal))
            {
                return line[9..].Trim();
            }
        }

        return string.Empty;
    }

    /// <summary>把长错误信息压成一句，避免弹一屏 traceback。</summary>
    private static string Summarize(string detail)
    {
        detail = detail.Trim();

        return detail.Length > 600 ? detail[^600..].Trim() : detail;
    }

    /// <summary>把路径变成 Python 的原始字符串字面量（避免反斜杠转义问题）。</summary>
    private static string ToPyLiteral(string path) => "r\"" + path.Replace("\"", "\\\"") + "\"";

    /// <summary>文字层检测脚本：逐页 get_text()，只数不渲染。</summary>
    private const string DetectScript = """
import sys
try:
    import pymupdf
except ImportError:
    import fitz as pymupdf

PDF = __PDF__
MIN_CHARS = 10

doc = pymupdf.open(PDF)
try:
    pages = 0
    empty = 0
    chars = 0
    for page in doc:
        pages += 1
        text = page.get_text('text').strip()
        chars += len(text)
        if len(text) < MIN_CHARS:
            empty += 1
finally:
    doc.close()

print('PAGES|%d' % pages)
print('EMPTY|%d' % empty)
print('CHARS|%d' % chars)
print('DETECT_OK')
""";

    /// <summary>
    /// 扫描件 OCR 脚本：300 DPI 渲染 → rapidocr 识别 → 按坐标重排段落 → 写 docx。
    /// <para>
    /// 输出约定：<c>STEP|…</c> 是实时进度；<c>OCR_STATS|页数|字数|秒|置信度</c> 是汇总；
    /// 失败时打印 <c>OCR_FAIL|原因</c>；成功最后一行是 <c>OCR_OK</c>。
    /// </para>
    /// </summary>
    private const string OcrScript = """
import sys, os, time, warnings
warnings.filterwarnings('ignore')
try:
    import pymupdf
except ImportError:
    import fitz as pymupdf
import numpy as np
import cv2
from rapidocr_onnxruntime import RapidOCR
from docx import Document
from docx.shared import Pt
from docx.oxml.ns import qn

PDF = __PDF__
OUT = __OUT__
MAX_SIDE = 2000
END_PUNCT = '\u3002\uff01\uff1f\uff1b\uff1a.!?;:'

def emit(msg):
    print('STEP|' + msg, flush=True)

def build_lines(result):
    items = []
    for box, text, score in result or []:
        t = (text or '').strip()
        if not t:
            continue
        xs = [p[0] for p in box]
        ys = [p[1] for p in box]
        items.append([min(xs), min(ys), max(xs), max(ys), t, float(score)])
    items.sort(key=lambda it: (it[1], it[0]))
    lines = []
    for it in items:
        y0, y1 = it[1], it[3]
        hit = None
        for ln in lines:
            overlap = min(y1, ln['y1']) - max(y0, ln['y0'])
            if overlap > 0.5 * min(y1 - y0, ln['y1'] - ln['y0']):
                hit = ln
                break
        if hit is None:
            lines.append({'y0': y0, 'y1': y1, 'parts': [it]})
        else:
            hit['parts'].append(it)
            hit['y0'] = min(hit['y0'], y0)
            hit['y1'] = max(hit['y1'], y1)
    out = []
    for ln in lines:
        parts = sorted(ln['parts'], key=lambda it: it[0])
        h = max(1.0, ln['y1'] - ln['y0'])
        text = parts[0][4]
        for prev, cur in zip(parts, parts[1:]):
            if cur[0] - prev[2] > 0.9 * h:
                text += ' '
            text += cur[4]
        out.append({'y': (ln['y0'] + ln['y1']) / 2, 'h': h,
                    'x0': parts[0][0], 'x1': parts[-1][2],
                    'text': ' '.join(text.split()),
                    'score': sum(p[5] for p in parts) / len(parts)})
    out.sort(key=lambda l: l['y'])
    return out

def split_paragraphs(lines):
    ui = [l for l in lines if l['text']]
    if not ui:
        return []
    hs = sorted(l['h'] for l in ui)
    med = hs[len(hs) // 2]
    left = min(l['x0'] for l in ui)
    right = max(l['x1'] for l in ui)
    paras = []
    cur = [ui[0]['text']]
    for prev, nxt in zip(ui, ui[1:]):
        brk = (nxt['y'] - prev['y']) > 1.8 * med
        if not brk:
            prev_short = (prev['x1'] - prev['x0']) < 0.85 * (right - left)
            indent = (nxt['x0'] - left) > 1.2 * med
            ends = prev['text'][-1] in END_PUNCT
            brk = (indent and prev_short) or (prev_short and ends)
        if brk:
            paras.append(''.join(cur))
            cur = [nxt['text']]
        else:
            cur.append(nxt['text'])
    paras.append(''.join(cur))
    return [p for p in paras if p.strip()]

def main():
    t_model = time.time()
    emit('正在加载 OCR 模型…')
    engine = RapidOCR()
    emit('OCR 模型就绪（%.1f 秒）' % (time.time() - t_model))

    doc = pymupdf.open(PDF)
    paras = []
    stats = []
    try:
        total = len(doc)
        for i, page in enumerate(doc, 1):
            emit('正在识别第 %d/%d 页（300 DPI 渲染）…' % (i, total))
            t0 = time.time()
            pix = page.get_pixmap(dpi=300)
            raw = np.frombuffer(pix.samples, dtype=np.uint8)
            if pix.n >= 3:
                img = np.ascontiguousarray(raw.reshape(pix.height, pix.width, pix.n)[:, :, 2::-1])
            else:
                img = cv2.cvtColor(np.ascontiguousarray(raw.reshape(pix.height, pix.width)),
                                   cv2.COLOR_GRAY2BGR)
            h, w = img.shape[:2]
            if max(h, w) > MAX_SIDE:
                s = MAX_SIDE / float(max(h, w))
                img = cv2.resize(img, (int(w * s), int(h * s)), interpolation=cv2.INTER_AREA)
            try:
                result, _ = engine(img)
            except Exception as ex:
                emit('第 %d 页识别出错，已跳过：%s' % (i, ex))
                continue
            lines = build_lines(result)
            chars = sum(len(l['text']) for l in lines)
            if chars == 0:
                emit('第 %d 页没有识别到文字（可能是空白页或图片太模糊）' % i)
                continue
            conf = sum(l['score'] * len(l['text']) for l in lines) / float(chars)
            dt = time.time() - t0
            stats.append((i, chars, dt, conf))
            emit('第 %d/%d 页识别完成：%d 字，%.1f 秒' % (i, total, chars, dt))
            paras.extend(split_paragraphs(lines))
    finally:
        doc.close()

    if not stats:
        print('OCR_FAIL|整份 PDF 没有识别到任何文字（可能是空白页或图片太糊）')
        return 2

    emit('正在生成 Word 文档…')
    docx = Document()
    style = docx.styles['Normal']
    style.font.name = '\u5b8b\u4f53'
    style.font.size = Pt(12)
    style.element.rPr.rFonts.set(qn('w:eastAsia'), '\u5b8b\u4f53')
    style.paragraph_format.line_spacing = 1.5
    style.paragraph_format.first_line_indent = Pt(24)
    for p in paras:
        docx.add_paragraph(p)
    docx.save(OUT)

    total_chars = sum(len(p) for p in paras)
    avg = sum(s[3] * s[1] for s in stats) / float(total_chars)
    print('OCR_STATS|%d|%d|%.1f|%.3f' % (len(stats), total_chars, sum(s[2] for s in stats), avg))
    for row in stats:
        print('PAGE|%d|%d|%.1f|%.2f' % row)
    print('OCR_OK')

try:
    sys.exit(main() or 0)
except Exception as ex:
    print('OCR_FAIL|' + str(ex))
    sys.exit(2)
""";
}
