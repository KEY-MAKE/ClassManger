using System.Data;
using System.IO;
using MiniExcelLibs;

namespace ClassManager.App.Services;

/// <summary>只读本地成果摘要。Office 文件提取文字/单元格，不声称保真渲染。</summary>
public sealed record AiArtifactPreview(string Text, string Description, DataView? Table = null, bool IsError = false)
{
    public static AiArtifactPreview Read(string path)
    {
        if (!File.Exists(path)) return new("文件已被移动或删除。可打开原文件夹查看。", "文件不可用", IsError: true);
        try
        {
            if (Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm") return ReadTable(path);
            var result = AiDocumentReader.Read(path);
            return new(result.Text, result.Ok ? "文字摘要 · 不含原文件排版" : "此格式请使用本机应用打开", IsError: !result.Ok);
        }
        catch (Exception ex) { return new(AiErrorPhrases.Humanize(ex.Message, brief: true), "暂时无法预览，请打开原文件", IsError: true); }
    }

    private static AiArtifactPreview ReadTable(string path)
    {
        var sheet = MiniExcel.GetSheetNames(path).FirstOrDefault();
        if (sheet is null) return new("表格中没有工作表。", "空表格");
        var table = new DataTable();
        var count = 0;
        foreach (var row in MiniExcel.Query(path, useHeaderRow: false, sheetName: sheet))
        {
            if (row is not IDictionary<string, object> cells) continue;
            if (table.Columns.Count == 0)
                foreach (var key in cells.Keys.Take(12)) table.Columns.Add(key, typeof(string));
            table.Rows.Add(table.Columns.Cast<DataColumn>().Select(c =>
                cells.TryGetValue(c.ColumnName, out var value) ? Convert.ToString(value) ?? string.Empty : string.Empty).ToArray<object>());
            if (++count >= 30) break;
        }
        return new(string.Empty, $"{sheet} · 最多显示前 30 行、12 列（含表头）", table.DefaultView);
    }
}
