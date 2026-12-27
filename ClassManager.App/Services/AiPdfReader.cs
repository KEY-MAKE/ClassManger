using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClassManager.App.Services;

/// <summary>PDF 附件的读取结果：文字页拼成文本，扫描页转成图片交给多模态模型。</summary>
public sealed record AiPdfReadResult(
    string Text,
    IReadOnlyList<string> ImagePaths,
    int TextPages,
    int ImagePages,
    int TotalPages,
    bool Truncated);

/// <summary>
/// AI 办公的 PDF 读取：
/// 有文字层的页面直接抽文本；几乎没文字的扫描页用 PyMuPDF 渲染成 PNG，随消息交给多模态模型看图。
/// 使用系统 Python（沿用 PythonBootstrap，没有会自动安装）并自动补装 PyMuPDF。
/// </summary>
public sealed class AiPdfReader
{
    private const int MaxPages = 30;
    private const int MaxImagePages = 16;
    private const int MinTextChars = 80;
    public const int MaxChars = 20000;

    private const string ExtractScript = """
import sys, json, os
import pymupdf

pdf_path, out_dir, threshold, max_pages, max_images = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5])
doc = pymupdf.open(pdf_path)
pages = []
rendered = 0
for index, page in enumerate(doc):
    if index >= max_pages:
        break
    try:
        text = (page.get_text("text") or "").strip()
    except Exception:
        text = ""
    item = {"page": index + 1, "text": text}
    if len(text) < threshold and rendered < max_images:
        try:
            os.makedirs(out_dir, exist_ok=True)
            pix = page.get_pixmap(matrix=pymupdf.Matrix(1.3, 1.3), alpha=False)
            target = os.path.join(out_dir, "page-%03d.png" % (index + 1))
            pix.save(target)
            item["image"] = target
            rendered += 1
        except Exception:
            pass
    pages.append(item)
print("---CM_PDF_JSON---")
print(json.dumps({"total": len(doc), "pages": pages}, ensure_ascii=False))
""";

    /// <summary>读取 PDF：返回文本（文本页）+ 图片路径（扫描页）。</summary>
    public async Task<AiPdfReadResult> ReadAsync(
        string pdfPath,
        string imageDirectory,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(pdfPath))
        {
            throw new FileNotFoundException("PDF 文件不存在。", pdfPath);
        }

        progress?.Report("正在准备 PDF 识别组件（首次会自动安装 PyMuPDF）…");

        var bootstrap = await PythonBootstrap.EnsureAsync(progress, ct).ConfigureAwait(false);

        if (!bootstrap.Ok || bootstrap.PythonPath is null)
        {
            throw new InvalidOperationException("读取 PDF 需要 Python 环境：" + bootstrap.Message);
        }

        var python = bootstrap.PythonPath;

        if (!await HasPymupdfAsync(python, ct).ConfigureAwait(false))
        {
            progress?.Report("正在安装 PDF 识别组件 PyMuPDF（约 20MB，仅首次）…");

            var install = await PackageMirrors
                .InstallWithFallbackAsync(python, new[] { "pymupdf" }, progress, ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (!install.Ok)
            {
                throw new InvalidOperationException("自动安装 PDF 识别组件（PyMuPDF）失败：" + install.Detail);
            }
        }

        Directory.CreateDirectory(imageDirectory);
        var scriptPath = Path.Combine(imageDirectory, "cm-pdf-extract-" + Guid.NewGuid().ToString("N") + ".py");

        try
        {
            await File.WriteAllTextAsync(scriptPath, ExtractScript, new UTF8Encoding(false), ct).ConfigureAwait(false);

            var info = new ProcessStartInfo(python);
            info.ArgumentList.Add("-X");
            info.ArgumentList.Add("utf8");
            info.ArgumentList.Add(scriptPath);
            info.ArgumentList.Add(pdfPath);
            info.ArgumentList.Add(imageDirectory);
            info.ArgumentList.Add(MinTextChars.ToString());
            info.ArgumentList.Add(MaxPages.ToString());
            info.ArgumentList.Add(MaxImagePages.ToString());

            var run = await AgentProcess.RunAsync(info, ct, TimeSpan.FromMinutes(3)).ConfigureAwait(false);

            if (run.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error;
                throw new InvalidOperationException("读取 PDF 失败：" + Summarize(detail));
            }

            return ParseOutput(run.Output);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { }
        }
    }

    private static async Task<bool> HasPymupdfAsync(string python, CancellationToken ct)
    {
        try
        {
            var info = new ProcessStartInfo(python);
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import pymupdf; print('CM_PYMUPDF_OK')");

            var run = await AgentProcess.RunAsync(info, ct, TimeSpan.FromSeconds(60)).ConfigureAwait(false);

            return run.ExitCode == 0 && run.Output.Contains("CM_PYMUPDF_OK", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private static AiPdfReadResult ParseOutput(string output)
    {
        const string marker = "---CM_PDF_JSON---";
        var at = output.LastIndexOf(marker, StringComparison.Ordinal);
        var json = at >= 0 ? output[(at + marker.Length)..].Trim() : output.Trim();

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var total = root.TryGetProperty("total", out var totalNode) && totalNode.TryGetInt32(out var totalValue)
            ? totalValue
            : 0;

        var builder = new StringBuilder();
        var images = new List<string>();
        var textPages = 0;
        var imagePages = 0;

        if (root.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            foreach (var page in pages.EnumerateArray())
            {
                var pageNo = page.TryGetProperty("page", out var pn) && pn.TryGetInt32(out var pv) ? pv : 0;
                var pageText = page.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String
                    ? pt.GetString() ?? string.Empty
                    : string.Empty;
                var image = page.TryGetProperty("image", out var im) && im.ValueKind == JsonValueKind.String
                    ? im.GetString()
                    : null;

                if (!string.IsNullOrEmpty(image) && File.Exists(image))
                {
                    images.Add(image);
                    imagePages++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(pageText))
                {
                    builder.AppendLine($"【第 {pageNo} 页】");
                    builder.AppendLine(pageText.Trim());
                    textPages++;
                }
            }
        }

        if (total == 0 && textPages == 0 && imagePages == 0)
        {
            throw new InvalidOperationException("PDF 里没有可读取的页面。");
        }

        var text = builder.ToString();
        var truncated = total > MaxPages || text.Length > MaxChars;

        if (text.Length > MaxChars)
        {
            text = text[..MaxChars] + "\n…（PDF 文字过长，已截断）";
        }

        return new AiPdfReadResult(text, images, textPages, imagePages, total, truncated);
    }

    private static string Summarize(string text)
    {
        text = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length > 300 ? text[^300..] : text;
    }
}
