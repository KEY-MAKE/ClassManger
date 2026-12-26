using ClassManager.App.Models;
using ClassManager.App.Services;
using Xunit;

namespace ClassManager.Tests;

/// <summary>成绩单导入服务单元测试。</summary>
public class ImportServiceTests
{
    private static List<IDictionary<string, object?>> Rows(params (string Name, object? Score)[] data)
    {
        var rows = new List<IDictionary<string, object?>>();
        foreach (var (name, score) in data)
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["姓名"] = name,
                ["成绩"] = score,
            });
        }

        return rows;
    }

    [Fact]
    public void ImportFromRows_RecognizesStandardColumns()
    {
        var service = new ImportService();

        var result = service.ImportFromRows(Rows(("张三", 88), ("李四", 95)), "高二3班", true);

        Assert.Equal("姓名", result.NameColumn);
        Assert.Equal("成绩", result.ScoreColumn);
        Assert.False(result.UsedFallbackNameColumn);
        Assert.False(result.GeneratedDemoScores);
        Assert.Equal(2, result.Students.Count);
        Assert.Equal("高二3班", result.ClassName);
    }

    [Fact]
    public void ImportFromRows_SortsDescendingByScore()
    {
        var service = new ImportService();

        var result = service.ImportFromRows(Rows(("张三", 72), ("李四", 95), ("王五", 88)), "班", false);

        Assert.Equal(new[] { "李四", "王五", "张三" }, result.Students.Select(s => s.Name).ToArray());
    }

    [Fact]
    public void ImportFromRows_MissingScoreColumn_GeneratesDemoScores()
    {
        var service = new ImportService();
        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["姓名"] = "张三" },
            new Dictionary<string, object?> { ["姓名"] = "李四" },
        };

        var result = service.ImportFromRows(rows, "班", true);

        Assert.True(result.GeneratedDemoScores);
        Assert.All(result.Students, s => Assert.InRange(s.Score, 60, 100));
    }

    [Fact]
    public void ImportFromRows_MissingScoreColumn_NoDemo_FillsZero()
    {
        var service = new ImportService();
        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["姓名"] = "张三" },
        };

        var result = service.ImportFromRows(rows, "班", false);

        Assert.False(result.GeneratedDemoScores);
        Assert.Equal(0d, result.Students[0].Score);
    }

    [Fact]
    public void ImportFromRows_NonStandardNameColumn_FallsBackToFirstColumn()
    {
        var service = new ImportService();
        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["学生"] = "张三", ["成绩"] = 80 },
        };

        var result = service.ImportFromRows(rows, "班", false);

        Assert.True(result.UsedFallbackNameColumn);
        Assert.Equal("学生", result.NameColumn);
        Assert.NotNull(result.NameColumnNotice);
        Assert.Contains("第一列", result.NameColumnNotice!);
    }

    [Fact]
    public void ImportFromRows_CleanseBlankNames()
    {
        var service = new ImportService();
        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["姓名"] = "  ", ["成绩"] = 10 },
            new Dictionary<string, object?> { ["姓名"] = "张三", ["成绩"] = 80 },
            new Dictionary<string, object?> { ["姓名"] = null, ["成绩"] = 50 },
        };

        var result = service.ImportFromRows(rows, "班", false);

        Assert.Single(result.Students);
        Assert.Equal("张三", result.Students[0].Name);
    }

    [Fact]
    public void ImportFromRows_EmptyRows_Throws()
    {
        var service = new ImportService();

        Assert.Throws<ImportException>(() =>
            service.ImportFromRows(new List<IDictionary<string, object?>>(), "班", true));
    }

    [Fact]
    public void IsLegacyXls_DetectsDotXls()
    {
        var service = new ImportService();

        Assert.True(service.IsLegacyXls("C:/data/old.xls"));
        Assert.True(service.IsLegacyXls("C:/data/OLD.XLS"));
        Assert.False(service.IsLegacyXls("C:/data/new.xlsx"));
        Assert.False(service.IsLegacyXls("C:/data/new.csv"));
    }

    [Fact]
    public void Import_LegacyXls_ThrowsWithClearMessage()
    {
        var service = new ImportService();

        var ex = Assert.Throws<ImportException>(() => service.Import("C:/data/old.xls", true));
        Assert.Contains(".xls", ex.Message);
    }

    [Fact]
    public void SupportedExtensions_ContainsCsvAndXlsx()
    {
        var service = new ImportService();

        Assert.Contains(".csv", service.SupportedExtensions);
        Assert.Contains(".xlsx", service.SupportedExtensions);
        Assert.DoesNotContain(".xls", service.SupportedExtensions);
    }

    private static List<IDictionary<string, object?>> TaggedRows(
        params (string Name, object? Score, object? Tag)[] data)
    {
        var rows = new List<IDictionary<string, object?>>();
        foreach (var (name, score, tag) in data)
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["姓名"] = name,
                ["成绩"] = score,
                ["tag"] = tag,
            });
        }

        return rows;
    }

    [Fact]
    public void ImportFromRows_TagColumn_ZeroIsMarked_OthersDefaultOne()
    {
        var service = new ImportService();
        var result = service.ImportFromRows(
            TaggedRows(
                ("张三", 95, 1),
                ("李四", 88, 0),
                ("王五", 80, null),
                ("赵六", 70, "0"),
                ("钱七", 60, "abc")),
            "高二3班",
            false);

        Assert.Equal("tag", result.TagColumn);

        var byName = result.Students.ToDictionary(s => s.Name);
        Assert.Equal(1, byName["张三"].Tag);
        Assert.Equal(0, byName["李四"].Tag);
        Assert.Equal(1, byName["王五"].Tag);
        Assert.Equal(0, byName["赵六"].Tag);
        Assert.Equal(1, byName["钱七"].Tag);
    }

    [Fact]
    public void ImportFromRows_NoTagColumn_AllDefaultOne()
    {
        var service = new ImportService();
        var result = service.ImportFromRows(Rows(("张三", 88), ("李四", 95)), "高二3班", true);

        Assert.Null(result.TagColumn);
        Assert.All(result.Students, s => Assert.Equal(1, s.Tag));
    }

    [Fact]
    public void ImportFromRows_TagColumnName_IsCaseInsensitive()
    {
        var service = new ImportService();
        var rows = new List<IDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["姓名"] = "张三", ["成绩"] = 90, ["Tag"] = 0 },
        };

        var result = service.ImportFromRows(rows, "高二3班", false);

        Assert.Equal("Tag", result.TagColumn);
        Assert.Equal(0, result.Students.Single().Tag);
    }


    [Fact]
    public void Import_CsvWithTagColumn_ParsesTagEndToEnd()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cm-tag-{System.Guid.NewGuid():N}.csv");
        try
        {
            System.IO.File.WriteAllText(
                path,
                "姓名,成绩,tag\r\n张三,90,1\r\n李四,85,0\r\n",
                new System.Text.UTF8Encoding(true));

            var result = new ImportService().Import(path, false);

            Assert.Equal("tag", result.TagColumn);
            Assert.Equal(1, result.Students.Single(s => s.Name == "张三").Tag);
            Assert.Equal(0, result.Students.Single(s => s.Name == "李四").Tag);
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { }
        }
    }

}
