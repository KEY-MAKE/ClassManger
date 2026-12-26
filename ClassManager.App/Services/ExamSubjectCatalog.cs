using System.IO;

namespace ClassManager.App.Services;

/// <summary>课件整理只选取当前卷别与学科的规范。AI 办公的通用参考文档单独保留。</summary>
public static class ExamSubjectCatalog
{
    private static readonly Dictionary<string, string> Subjects = new()
    {
        ["通用"] = "general",
        ["语文"] = "chinese",
        ["英语"] = "english",
        ["历史"] = "history",
        ["地理"] = "geography",
        ["政治"] = "politics",
        ["数学"] = "math",
        ["物理"] = "physics",
        ["化学"] = "chemistry",
        ["生物"] = "biology",
        ["信息技术"] = "computing",
    };

    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(Subjects.Keys.ToArray());

    public static string ReadSpec(string subject, bool isAnswer)
    {
        var slug = Subjects.GetValueOrDefault(subject?.Trim() ?? "") ?? Subjects["通用"];
        var common = Read(isAnswer ? "answers" : "paper");
        var rules = Read(slug);
        var separator = rules.IndexOf("## 答案", StringComparison.Ordinal);
        if (separator < 0)
        {
            throw new InvalidDataException($"学科规范 {slug} 缺少答案说明。");
        }

        var selected = isAnswer ? rules[separator..] : rules[..separator];
        return common + "\n\n" + selected.Trim();
    }

    private static string Read(string name)
    {
        using var stream = typeof(ExamSubjectCatalog).Assembly
            .GetManifestResourceStream($"ClassManager.App.Assets.ai.subjects.{name}.md")
            ?? throw new InvalidDataException($"找不到内置试卷规范 {name}。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
