using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Xunit;

namespace ClassManager.Tests;

/// <summary>
/// 「AI 办公」第一批交互改造验收：
/// ① 产物卡（写入类工具成功后能在对话里生成可点的卡片）
/// ② 错误话术人话化（<see cref="AiErrorPhrases"/>）
/// ③ 显示脱敏（<see cref="AiTextSanitizer.Redact"/>）
/// </summary>
public class AiDisplayPolishTests : IDisposable
{
    private readonly string _workspace;

    public AiDisplayPolishTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), $"cm_polish_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspace);
        AppServices.Initialize();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_workspace))
            {
                Directory.Delete(_workspace, recursive: true);
            }
        }
        catch
        {
            // 临时目录清不掉不影响结果
        }
    }

    private static string EngineRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClassManager", "engine", "exam2ppt-1.0.0");

    private static AiFileTools CreateTools() => new(
        new AiSettings { PermissionMode = AiPermissionMode.FullDisk },
        _ => Task.FromResult(true));

    // ================= ① 产物卡 =================

    [Fact]
    public async Task Write_xlsx_result_turns_into_artifact_card()
    {
        var tools = CreateTools();
        var path = Path.Combine(_workspace, "第三单元成绩.xlsx");

        var args = new System.Text.Json.Nodes.JsonObject
        {
            ["path"] = path,
            ["sheets"] = new System.Text.Json.Nodes.JsonObject
            {
                ["成绩"] = new System.Text.Json.Nodes.JsonArray
                {
                    new System.Text.Json.Nodes.JsonObject { ["姓名"] = "张三", ["分数"] = 90 },
                },
            },
        };

        var output = await tools.ExecuteAsync("write_xlsx", args.ToJsonString(), CancellationToken.None);

        Assert.Contains("已生成 Excel", output);

        var card = ChatItem.CreateArtifactFromToolResult("write_xlsx", output, _workspace);

        Assert.True(card is not null, output);
        Assert.Equal("artifact", card!.Role);
        Assert.True(card.IsArtifact);
        Assert.Equal("第三单元成绩.xlsx", card.ArtifactName);
        Assert.Equal(new FileInfo(path).Length, card.ArtifactSize);
        Assert.True(card.ArtifactVerified);
        Assert.True(card.ArtifactExists);
        Assert.Equal("工作区根目录", card.ArtifactLocationText);
        Assert.Matches(@"^\d+(\.\d+)? (B|KB|MB)$", card.ArtifactSizeText);
        Assert.Equal("产物", card.RoleLabel);
    }

    [Fact]
    public async Task Write_docx_result_turns_into_artifact_card()
    {
        if (!File.Exists(Path.Combine(EngineRoot, "runtime", "python.exe")))
        {
            return; // 引擎未解压则跳过（与 AiAgentToolsTests 一致）
        }

        var tools = CreateTools();
        var path = Path.Combine(_workspace, "sub", "第三单元_整理版.docx");
        var markdown = "# 第三单元 整理版\n\n- 知识点一\n- 知识点二\n";

        var args = new System.Text.Json.Nodes.JsonObject
        {
            ["path"] = path,
            ["content"] = markdown,
        };

        var output = await tools.ExecuteAsync("write_docx", args.ToJsonString(), CancellationToken.None);

        var card = ChatItem.CreateArtifactFromToolResult("write_docx", output, _workspace);

        Assert.NotNull(card);
        Assert.Equal("artifact", card!.Role);
        Assert.True(card.IsArtifact);
        Assert.Equal("第三单元_整理版.docx", card.ArtifactName);
        Assert.Equal(new FileInfo(path).Length, card.ArtifactSize);
        Assert.True(card.ArtifactSize > 0);
        Assert.True(card.ArtifactVerified);
        Assert.Equal("工作区 / sub", card.ArtifactLocationText);
    }

    [Fact]
    public void Failed_write_result_does_not_create_artifact_card()
    {
        Assert.Null(ChatItem.CreateArtifactFromToolResult(
            "write_docx",
            "生成 docx 失败（退出码 1）：ModuleNotFoundError: No module named 'docx'",
            _workspace));

        Assert.Null(ChatItem.CreateArtifactFromToolResult("write_docx", "用户拒绝了这次写入，文件未修改。", _workspace));

        // 非写入类工具（列目录）不产生产物卡
        Assert.Null(ChatItem.CreateArtifactFromToolResult("create_directory", $"已创建目录：{_workspace}", _workspace));
    }

    [Fact]
    public async Task Concurrent_office_generations_share_only_a_complete_script()
    {
        if (!File.Exists(Path.Combine(EngineRoot, "runtime", "python.exe"))) return;
        var paths = Enumerable.Range(0, 4).Select(i => Path.Combine(_workspace, $"并行通知{i}.docx")).ToArray();
        var outputs = await Task.WhenAll(paths.Select(path => OfficeWriter.WriteDocxAsync(EngineRoot, "# 通知\n\n并行生成内容。", path, CancellationToken.None)));
        for (var i = 0; i < paths.Length; i++)
        {
            Assert.True(File.Exists(paths[i]), outputs[i]);
            Assert.Contains("并行生成内容", AiDocumentReader.Read(paths[i]).Text);
        }
    }

    [Fact]
    public void Artifact_size_text_uses_mb_kb_b()
    {
        Assert.Equal("512 B", new ChatItem { ArtifactPath = "x", ArtifactSize = 512 }.ArtifactSizeText);
        Assert.Equal("28 KB", new ChatItem { ArtifactPath = "x", ArtifactSize = 28 * 1024 }.ArtifactSizeText);
        Assert.Equal("1.2 MB", new ChatItem { ArtifactPath = "x", ArtifactSize = (long)(1.2 * 1024 * 1024) }.ArtifactSizeText);
    }

    [Fact]
    public void Deleted_artifact_reports_missing_and_unverified()
    {
        var path = Path.Combine(_workspace, "临时.txt");
        File.WriteAllText(path, "内容");

        var output = $"已创建文件：{path}（2 字节）";
        var card = ChatItem.CreateArtifactFromToolResult("write_file", output, _workspace);

        Assert.NotNull(card);
        Assert.True(card!.ArtifactExists);

        File.Delete(path);
        card.RefreshArtifactState();

        Assert.False(card.ArtifactExists);
        Assert.Equal("文件已不存在", card.ArtifactMissingText);
    }

    [Fact]
    public void Empty_file_is_not_verified()
    {
        var path = Path.Combine(_workspace, "空.md");
        File.WriteAllText(path, string.Empty);

        var card = ChatItem.CreateArtifactFromToolResult("write_file", $"已创建文件：{path}（0 字节）", _workspace);

        Assert.NotNull(card);
        Assert.False(card!.ArtifactVerified);
        Assert.Contains("未校验", card.ArtifactVerifyText);
    }

    // ================= ② 错误话术 =================

    [Theory]
    [InlineData("ModuleNotFoundError: No module named 'docx'", "转换组件没装好")]
    [InlineData("PermissionError: [WinError 5] Access is denied: 'C:\\\\Windows\\\\x.docx'", "没有权限写入这个位置")]
    [InlineData("FileNotFoundError: [WinError 2] No such file or directory: 'a.pdf'", "找不到这个文件")]
    [InlineData("TimeoutError: timed out after 120s", "操作超时了")]
    [InlineData("MemoryError", "文件太大，内存不够")]
    [InlineData("ConnectionError: Max retries exceeded with url", "网络连不上")]
    [InlineData("UnicodeDecodeError: 'utf-8' codec can't decode byte 0xd0", "文件编码不是 UTF-8")]
    public void Humanize_maps_known_errors(string raw, string expected)
    {
        var human = AiErrorPhrases.Humanize(raw, "write_docx");

        Assert.Contains(expected, human);
        Assert.StartsWith("生成 Word 没成功：", human);
    }

    [Fact]
    public void Humanize_keeps_unknown_error_text_truncated()
    {
        var raw = new string('e', 500);
        var human = AiErrorPhrases.Humanize(raw);

        Assert.StartsWith(new string('e', 200), human);
        Assert.EndsWith("（后面省略）", human);
        Assert.True(human.Length < 250);
    }

    [Fact]
    public void Humanize_brief_returns_first_sentence()
    {
        var human = AiErrorPhrases.Humanize("ModuleNotFoundError: No module named 'docx'", "write_docx", brief: true);

        Assert.StartsWith("生成 Word 没成功：", human);
        Assert.True(human.Length < 70);
    }

    // ================= ③ 脱敏 =================

    [Fact]
    public void Traceback_block_is_replaced()
    {
        var traceback = string.Join("\n", new[]
        {
            "Traceback (most recent call last):",
            "  File \"C:\\app\\scripts\\make_docx.py\", line 42, in <module>",
            "    import docx",
            "ModuleNotFoundError: No module named 'docx'",
        });

        var redacted = AiTextSanitizer.Redact(traceback);

        Assert.Contains(AiTextSanitizer.TracebackPlaceholder, redacted);
        Assert.DoesNotContain("make_docx.py", redacted);
        Assert.DoesNotContain("ModuleNotFoundError", redacted);
    }

    [Fact]
    public void Traceback_keeps_surrounding_text()
    {
        var text = "开始生成…\nTraceback (most recent call last):\n  File \"x.py\", line 1, in <module>\n"
                   + "ValueError: bad\n后面的说明要保留。";

        var redacted = AiTextSanitizer.Redact(text);

        Assert.StartsWith("开始生成…", redacted);
        Assert.Contains("后面的说明要保留。", redacted);
        Assert.DoesNotContain("x.py", redacted);
    }

    [Fact]
    public void Detailed_mode_keeps_traceback()
    {
        var traceback = "Traceback (most recent call last):\n  File \"x.py\", line 1\nValueError: bad";

        var detailed = AiTextSanitizer.Redact(traceback, detailed: true);

        Assert.Contains("Traceback (most recent call last):", detailed);
        Assert.Contains("ValueError", detailed);
    }

    [Fact]
    public void Long_base64_run_is_collapsed()
    {
        var payload = new string('A', 300);
        var text = $"内容：{payload}（完）";

        var redacted = AiTextSanitizer.Redact(text);

        Assert.Contains("[已省略 300 字符的数据]", redacted);
        Assert.DoesNotContain(payload, redacted);
        Assert.EndsWith("（完）", redacted);
    }

    [Fact]
    public void Short_token_is_not_treated_as_base64()
    {
        const string text = "sha=abcdef1234567890abcdef1234567890";

        Assert.Equal(text, AiTextSanitizer.Redact(text));
    }

    [Fact]
    public void Very_long_line_is_truncated()
    {
        var line = new string('字', 800);

        var redacted = AiTextSanitizer.Redact(line);

        Assert.Contains("…（已截断）", redacted);
        Assert.DoesNotContain(new string('字', 501), redacted);
        Assert.Equal(800, line.Length);
    }

    [Fact]
    public void Code_fence_long_line_is_not_truncated()
    {
        var code = new string('x', 800);
        var text = "```csharp\n" + code + "\n```";

        var redacted = AiTextSanitizer.Redact(text);

        Assert.DoesNotContain("…（已截断）", redacted);
        Assert.Contains(code, redacted);
    }

    [Fact]
    public void Table_row_is_not_truncated()
    {
        var row = "|" + string.Join("|", Enumerable.Repeat("张三", 200)) + "|";

        var redacted = AiTextSanitizer.Redact(row);

        Assert.DoesNotContain("…（已截断）", redacted);
    }

    [Fact]
    public void Redact_still_cleans_lone_surrogates()
    {
        var dirty = "abc" + '\uD800' + "def";

        Assert.Equal("abcdef", AiTextSanitizer.Redact(dirty));
    }

    [Fact]
    public void Ordinary_reply_is_untouched()
    {
        const string text = "已生成《第三单元_整理版.docx》，共 12 页，放在工作区，点消息里的卡片就能打开。";

        Assert.Equal(text, AiTextSanitizer.Redact(text));
    }
}
