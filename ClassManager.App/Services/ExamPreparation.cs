using System.IO;

namespace ClassManager.App.Services;

/// <summary>同一次备课中共享转换和标注结果。老师修改整理后的 Word 后直接使用，不再次发给 AI。</summary>
public sealed class ExamPreparation(Func<IAiChatService> chat, Func<ExamLessonReview>? review = null)
{
    private sealed record Source(string Path, long Size, DateTime LastWrite)
    {
        internal static Source Read(string path)
        {
            if (string.IsNullOrEmpty(path)) return new("", 0, default);
            var info = new FileInfo(path);
            return new(info.FullName, info.Length, info.LastWriteTimeUtc);
        }
    }

    private sealed class Document(string label, Source source)
    {
        public string Label { get; } = label;
        public Source Input { get; } = source;
        public string? Word { get; set; }
        public Dictionary<(Source, string), string> Marked { get; } = new();
        public string? Warning { get; set; }
        public string? ReviewDirectory { get; set; }
        public IReadOnlyList<ExamImportIssue> QualityIssues { get; set; } = [];
    }

    private Document? _paper, _key;
    private string? _parent;
    public string Folder { get; private set; } = "";
    public string? ExamReviewDirectory => _paper?.ReviewDirectory;
    public int AttentionCount => (_paper?.QualityIssues.Count ?? 0) + (_key?.QualityIssues.Count ?? 0);

    public async Task<(string Exam, string Answer)> PrepareAsync(string exam, string answer, string output,
        string subject, bool useAi, IProgress<string>? progress, CancellationToken ct)
        => await PrepareAsync(exam, answer, output, subject, useAi, false, progress, ct).ConfigureAwait(false);

    public async Task<(string Exam, string Answer)> PrepareAsync(string exam, string answer, string output,
        string subject, bool useAi, bool useReview, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string parent = Path.GetDirectoryName(Path.GetFullPath(output))!;
        var paper = Source.Read(exam);
        var key = Source.Read(answer);
        if (_parent != parent || !Directory.Exists(Folder) ||
            (_paper != null && !string.Equals(_paper.Input.Path, paper.Path, StringComparison.OrdinalIgnoreCase)))
        {
            _paper = _key = null;
            _parent = parent;
            var stem = Path.Combine(parent, Path.GetFileNameWithoutExtension(output) + ".备课资料");
            Folder = stem;
            for (var i = 2; Directory.Exists(Folder) || File.Exists(Folder); i++) Folder = $"{stem} ({i})";
            Directory.CreateDirectory(Folder);
        }
        if (_paper?.Input != paper) _paper = new("原卷", paper);
        if (_key?.Input != key) _key = new("答案", key);
        progress?.Report($"备课资料保存在 {Folder}");
        // 两卷先在本机读完；若某一卷无法识别，不要浪费另一卷的 API 额度。
        await ReadAsync(_paper, progress, ct).ConfigureAwait(false);
        await ReadAsync(_key, progress, ct).ConfigureAwait(false);
        var warning = _paper.Warning ?? _key.Warning;
        if (warning is not null)
            throw new InvalidDataException(warning + "。请打开备课资料，对照原页修正 Word 后将它重新拖入对应栏。");

        async Task<string> PrepareOneAsync(Document doc, bool isAnswer)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(doc.Word)) return "";
            string word = useReview
                ? await (review?.Invoke() ?? throw new InvalidOperationException("请先配置个人核对接口。"))
                    .PrepareAsync(doc.Word, subject, isAnswer, doc.ReviewDirectory, Folder, progress, ct).ConfigureAwait(false)
                : doc.Word;
            if (!useAi) return word;
            var cacheKey = (Source.Read(word), subject);
            if (doc.Marked.TryGetValue(cacheKey, out string? previous) && File.Exists(previous))
            {
                progress?.Report($"沿用已整理的{doc.Label} Word，保留手工修改，未重复请求 AI。");
                return previous;
            }
            var marked = UniqueName($"{doc.Label}（{subject}整理）");
            progress?.Report($"正在按{subject}规范标注{doc.Label}…");
            try
            {
                await new ExamWordNormalizer(chat()).NormalizeAsync(word, marked, subject, isAnswer, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"{doc.Label}整理失败。可关闭 AI 后继续本地排版。{ex.Message}", ex);
            }
            doc.Marked[cacheKey] = marked;
            return marked;
        }
        var left = await PrepareOneAsync(_paper, false).ConfigureAwait(false);
        var right = await PrepareOneAsync(_key, true).ConfigureAwait(false);
        return (left, right);
    }

    private async Task ReadAsync(Document doc, IProgress<string>? progress, CancellationToken ct)
    {
        if (doc.Input.Path.Length == 0 || File.Exists(doc.Word)) return;
        if (doc.Input.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report($"正在本地转换{doc.Label} PDF…");
            var result = await new ExamPdfImporter().ImportAsync(doc.Input.Path, UniqueName($"{doc.Label}（PDF 转 Word）"),
                progress, ct).ConfigureAwait(false);
            doc.Word = result.DocxPath;
            doc.ReviewDirectory = result.ReviewDirectory;
            doc.QualityIssues = result.QualityIssues;
            doc.Warning = result.UnreadablePages.Count == 0 ? null :
                $"{doc.Label}第 {string.Join("、", result.UnreadablePages)} 页无法识别文字";
        }
        else
        {
            // 留一份可直接校对的 Word，不修改老师的原件。
            var target = UniqueName(doc.Label);
            await using var source = new FileStream(doc.Input.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var temp = Path.Combine(Folder, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    await source.CopyToAsync(file, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, target);
            }
            finally { File.Delete(temp); }
            doc.Word = target;
        }
    }

    private string UniqueName(string name)
    {
        var candidate = Path.Combine(Folder, name + ".docx");
        for (int i = 2; File.Exists(candidate); i++) candidate = Path.Combine(Folder, $"{name} ({i}).docx");
        return candidate;
    }
}
