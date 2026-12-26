using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClassManager.App.Services;

public sealed record ReadingPaper(string Title, string Subject, List<ReadingGroup> Groups)
{
    public string? ReviewDirectory { get; init; }
}

public sealed record ReadingGroup(string Title, List<string> Material, List<string> Images, List<ReadingQuestion> Questions)
{
    /// <summary>与 Images 一一对应，值为图前面的材料段数。0 表示在首段之前。</summary>
    public List<int> ImageAfter { get; init; } = [];
    public string Kind { get; init; } = "";
    public string Section { get; init; } = "";
    public LessonNotes? Notes { get; init; }
}

public sealed record ReadingQuestion(string Number, string Stem, List<string> Options, List<string> Images,
    string Answer, string Analysis, string Guide)
{
    /// <summary>答案和解析的插图不能出现在题干里。</summary>
    public List<string> AnswerImages { get; init; } = [];
}

/// <summary>用内置的 Word 解析引擎提取阅读材料和题目。图片随调用方的工作目录一起清理。</summary>
public sealed class ExamReadingParser(IExam2PptService engine)
{
    public async Task<ReadingPaper> ParseAsync(string examPath, string answerPath, string workDirectory,
        IProgress<string>? progress, CancellationToken ct, bool classic = false)
    {
        ct.ThrowIfCancellationRequested();
        var exam = SourcePath(examPath, "原卷");
        var answers = string.IsNullOrWhiteSpace(answerPath) ? "" : SourcePath(answerPath, "答案");
        if (!await engine.EnsureEngineAsync(progress, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(engine.LastEngineError ?? "课件引擎未就绪。");
        }

        progress?.Report("正在提取阅读材料、题目和插图…");
        var folder = Path.Combine(Path.GetFullPath(workDirectory), $"reading-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        if (classic)
        {
            var prepared = ExamClassicInput.Prepare(exam, answers, folder, ct);
            exam = prepared.Exam;
            answers = prepared.Answer;
        }
        var script = Path.Combine(folder, "exam_reading.py");
        var result = Path.Combine(folder, "paper.json");
        var assembly = typeof(ExamReadingParser).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("exam_reading.py", StringComparison.Ordinal));
        await using (var source = assembly.GetManifestResourceStream(resource)!)
        await using (var destination = File.Create(script))
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);

        var start = new ProcessStartInfo(Path.Combine(engine.EngineRoot, "runtime", "python.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = engine.EngineRoot,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-B", "-X", "utf8", script, exam, answers, result, classic ? "classic" : "reading" }
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动阅读解析引擎。");
        var diagnostics = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* 进程已退出。 */ }
            await child.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        var message = (await diagnostics.ConfigureAwait(false)).Trim();
        if (child.ExitCode != 0 || !File.Exists(result))
            throw new InvalidDataException(message.Length == 0 ? "未能读取试卷，请检查 Word 文件。" : message);
        if (message.Length > 0)
            progress?.Report(message);

        await using var json = File.OpenRead(result);
        var paper = await JsonSerializer.DeserializeAsync<ReadingPaper>(json, cancellationToken: ct).ConfigureAwait(false);
        if (paper is null || paper.Groups.Count == 0)
            throw new InvalidDataException("未识别到题号。请先规范原卷，或将题号设为单独一段开头的“1. ”等文字。");
        progress?.Report($"已识别 {paper.Groups.Count} 组材料，共 {paper.Groups.Sum(g => g.Questions.Count)} 道题。");
        return paper;
    }

    private static string SourcePath(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"找不到{label}文件，请重新选择。", path);
        if (!string.Equals(Path.GetExtension(path), ".docx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"请先将{label}转换为 Word (.docx) 文件。");
        return Path.GetFullPath(path);
    }
}
