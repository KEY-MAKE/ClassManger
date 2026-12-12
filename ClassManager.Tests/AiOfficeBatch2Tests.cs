using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Xunit;

namespace ClassManager.Tests;

/// <summary>
/// 「AI 办公」第二批交互改造验收：
/// ① 工具活动条（分组摘要 + 每行中英并列 + 耗时）
/// ② 计划进度条（从回复文本解析、按「第 N 步完成」推进）
/// ③ 状态条（本地/联网、工作区名、本轮计数）
/// ④ 产物卡持久化（artifact 消息落盘/还原，旧文件兼容）
/// </summary>
public class AiOfficeBatch2Tests : IDisposable
{
    private readonly string _dir;

    public AiOfficeBatch2Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"cm_batch2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
            // 清不掉不影响结果
        }
    }

    // ================= ① 工具活动条 =================

    private static ToolCallEntry Entry(string tool, string target, string status, long ms, string? digest = null) => new()
    {
        Tool = tool,
        ToolLabel = AiErrorPhrases.Label(tool),
        Target = target,
        Status = status,
        DurationMs = ms,
        ErrorOrDigest = digest,
    };

    [Fact]
    public void Tool_group_summary_counts_steps()
    {
        var item = new ChatItem { Role = "tool" };
        item.ToolCalls = new ObservableCollection<ToolCallEntry>
        {
            Entry("read_file", "规范.md", ToolCallEntry.StatusSuccess, 120),
            Entry("write_docx", "第三单元.docx", ToolCallEntry.StatusSuccess, 1100),
        };

        Assert.True(item.IsToolGroup);
        Assert.Equal("✓ 已完成 2 步", item.ToolGroupSummary);
    }

    [Fact]
    public void Tool_group_summary_shows_running_and_failed()
    {
        var running = new ChatItem { Role = "tool" };
        running.ToolCalls = new ObservableCollection<ToolCallEntry>
        {
            Entry("read_file", "a.md", ToolCallEntry.StatusSuccess, 100),
            Entry("web_search", "2026 教材", ToolCallEntry.StatusRunning, 0),
        };

        Assert.Equal("⋯ 正在执行 1/2 步", running.ToolGroupSummary);

        var failed = new ChatItem { Role = "tool" };
        failed.ToolCalls = new ObservableCollection<ToolCallEntry>
        {
            Entry("read_file", "a.md", ToolCallEntry.StatusSuccess, 100),
            Entry("web_search", "2026 教材", ToolCallEntry.StatusFailed, 1400, "必应无结果"),
        };

        Assert.Equal("⚠ 已完成 1 步，1 步失败", failed.ToolGroupSummary);

        var skipped = new ChatItem { Role = "tool" };
        skipped.ToolCalls = new ObservableCollection<ToolCallEntry>
        {
            Entry("write_docx", "x.docx", ToolCallEntry.StatusSkipped, 30, "你拒绝了这一步"),
        };

        Assert.Equal("✓ 已完成 0 步（1 步已跳过）", skipped.ToolGroupSummary);
    }

    [Fact]
    public void Tool_entry_line_puts_chinese_first_and_raw_name_in_parentheses()
    {
        var entry = Entry("write_docx", "第三单元_整理版.docx", ToolCallEntry.StatusSuccess, 1100);

        Assert.Equal("✓ 生成 Word（write_docx）  第三单元_整理版.docx  1.1s", entry.DisplayText);
    }

    [Fact]
    public void Failed_tool_entry_shows_reason_instead_of_target()
    {
        var entry = Entry("web_search", "2026 教材", ToolCallEntry.StatusFailed, 1400, "必应无结果（已跳过）");

        Assert.Equal("✗ 联网搜索（web_search）  必应无结果（已跳过）  1.4s", entry.DisplayText);
        Assert.True(entry.IsFailed);
    }

    [Fact]
    public void Running_and_sub_second_entries_format_correctly()
    {
        var running = Entry("run_python", "脚本", ToolCallEntry.StatusRunning, 0);

        Assert.Equal("⋯ 执行 Python（run_python）  脚本", running.DisplayText);

        var fast = Entry("list_files", "工作区", ToolCallEntry.StatusSuccess, 820);

        Assert.Equal("✓ 列目录（list_files）  工作区  820ms", fast.DisplayText);
    }

    [Fact]
    public void Every_known_tool_has_a_chinese_label()
    {
        var tools = new[]
        {
            "list_files", "read_file", "write_file", "write_xlsx", "write_docx", "write_pptx",
            "search_tool", "install_tool", "pdf_to_word", "run_python", "run_node",
            "web_search", "web_fetch", "create_directory",
        };

        foreach (var tool in tools)
        {
            Assert.NotEqual(tool, AiErrorPhrases.Label(tool));
        }
    }

    [Fact]
    public void Tool_target_describes_file_name_query_and_package()
    {
        Assert.Equal("第三单元.docx", AiOfficeViewModel.DescribeToolTarget(
            "write_docx", """{"path":"D:\\ws\\第三单元.docx","content":"x"}"""));

        Assert.Equal("一元二次方程", AiOfficeViewModel.DescribeToolTarget(
            "web_search", """{"query":"一元二次方程"}"""));

        Assert.Equal("pdfplumber", AiOfficeViewModel.DescribeToolTarget(
            "install_tool", """{"package":"pdfplumber","kind":"python"}"""));

        // 非法 JSON 不炸，退回截断原文
        Assert.False(string.IsNullOrEmpty(AiOfficeViewModel.DescribeToolTarget("write_file", "not json")));
    }

    [Fact]
    public void Tool_output_is_classified_by_real_text()
    {
        Assert.Equal(ToolCallEntry.StatusSuccess,
            AiOfficeViewModel.ClassifyToolOutput($"已生成 Excel：C:\\x.xlsx（1 个工作表，8,192 字节）").Status);

        Assert.Equal(ToolCallEntry.StatusSkipped,
            AiOfficeViewModel.ClassifyToolOutput("用户拒绝了这次写入，文件未修改。").Status);

        var failed = AiOfficeViewModel.ClassifyToolOutput(
            "生成 docx 失败（退出码 1）：ModuleNotFoundError: No module named 'docx'");

        Assert.Equal(ToolCallEntry.StatusFailed, failed.Status);
        Assert.Contains("转换组件没装好", failed.Digest!);
    }

    // ================= ② 计划进度条 =================

    [Fact]
    public void Plan_is_parsed_from_blockquote_list()
    {
        var reply = string.Join("\n", new[]
        {
            "我打算这么做：",
            "> 1. 读取《试卷格式规范.md》",
            "> 2. 提取试卷结构",
            "> 3. 生成课件",
            "",
            "先看一下规范。",
        });

        var steps = AiOfficeViewModel.ParsePlanSteps(reply);

        Assert.Equal(3, steps.Count);
        Assert.Equal(new[] { 1, 2, 3 }, steps.Select(s => s.Index));
        Assert.Equal("读取《试卷格式规范.md》", steps[0].Title);
        Assert.All(steps, s => Assert.Equal(PlanStep.StatePending, s.State));
    }

    [Fact]
    public void Ordinary_numbered_list_is_not_a_plan()
    {
        var reply = "1. 先备份\n2. 再删除\n3. 最后重启";

        Assert.Empty(AiOfficeViewModel.ParsePlanSteps(reply));

        // 只有一行引用也不认
        Assert.Empty(AiOfficeViewModel.ParsePlanSteps("> 1. 只有一步"));
    }

    [Fact]
    public void Plan_without_header_needs_two_lines()
    {
        var steps = AiOfficeViewModel.ParsePlanSteps("> 1. 读取\n> 2. 转换");

        Assert.Equal(2, steps.Count);
    }

    [Fact]
    public void Progress_marks_done_and_promotes_next_step()
    {
        var steps = AiOfficeViewModel.ParsePlanSteps("我打算这么做：\n> 1. 读取\n> 2. 提取\n> 3. 生成");

        // 解析后第一步是「进行中」
        AiOfficeViewModel.ApplyPlanProgress(steps, null);
        Assert.Equal(PlanStep.StateRunning, steps[0].State);

        // 「第 2 步完成」：前面的步骤一并算完成，下一步接上
        AiOfficeViewModel.ApplyPlanProgress(steps, "第 2 步完成：已提取 45 个文件");

        Assert.Equal(PlanStep.StateDone, steps[0].State);
        Assert.Equal(PlanStep.StateDone, steps[1].State);
        Assert.Equal(PlanStep.StateRunning, steps[2].State);
        Assert.Equal("2/3", $"{steps.Count(s => s.IsDone)}/{steps.Count}");

        // 匹配不到的序号不动
        AiOfficeViewModel.ApplyPlanProgress(steps, "第 9 步完成");
        Assert.Equal(PlanStep.StateRunning, steps[2].State);
    }

    [Fact]
    public void Progress_marks_failed_step()
    {
        var steps = AiOfficeViewModel.ParsePlanSteps("我打算这么做：\n> 1. 转换\n> 2. 生成");

        AiOfficeViewModel.ApplyPlanProgress(steps, "第 1 步失败");
        Assert.Equal(PlanStep.StateFailed, steps[0].State);
        Assert.Equal("✗", steps[0].Glyph);
        Assert.Equal("✗ 1. 转换", steps[0].DisplayText);
    }

    // ================= ③ 状态条（纯逻辑部分） =================

    [Fact]
    public void Status_bar_shows_local_then_networked_and_call_counter()
    {
        // 0.68：请求次数只计数，不再有「/20」这种分母（上限已删除）。
        Assert.Equal(
            "高三(2)班 · 本轮 0 次请求 · 未使用网页检索",
            AiOfficeViewModel.ComposeStatusBarText(false, "高三(2)班", 0));

        Assert.Equal(
            "高三(2)班 · 本轮 3 次请求 · 已使用网页检索",
            AiOfficeViewModel.ComposeStatusBarText(true, "高三(2)班", 3));
    }

    [Fact]
    public void Plan_bar_renders_outside_the_message_scrollviewer()
    {
        // 「吸顶常驻」是布局约束：计划条必须在 ScrollViewer 之外，滚动消息才带不走它。
        var xaml = File.ReadAllText(LocatePageXaml());

        var scrollEnd = xaml.IndexOf("</ListBox>", xaml.IndexOf("x:Name=\"MessageList\"", StringComparison.Ordinal), StringComparison.Ordinal);
        var planBar = xaml.IndexOf("{Binding PlanSteps}", StringComparison.Ordinal);

        Assert.True(scrollEnd > 0, "页面里找不到消息列表");
        Assert.True(planBar > scrollEnd, "计划条必须在 ScrollViewer 之外，否则会跟着消息滚走");

        // 完整步骤可展开滚动，不再直接裁掉后面的计划项。
        Assert.Contains("MaxHeight=\"130\"", xaml, StringComparison.Ordinal);
    }

    private static string LocatePageXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "ClassManager.App", "Views", "AiOfficePage.xaml");

            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("找不到 AiOfficePage.xaml");
    }

    [Fact]
    public void Plan_step_glyphs_match_state()
    {
        Assert.Equal("○", new PlanStep { State = PlanStep.StatePending }.Glyph);
        Assert.Equal("⋯", new PlanStep { State = PlanStep.StateRunning }.Glyph);
        Assert.Equal("✓", new PlanStep { State = PlanStep.StateDone }.Glyph);
        Assert.Equal("✗", new PlanStep { State = PlanStep.StateFailed }.Glyph);
    }

    // ================= ④ 产物卡持久化 =================

    [Fact]
    public void Artifact_message_round_trips_through_store()
    {
        var store = new AiStore(_dir);
        var docx = Path.Combine(_dir, "第三单元.docx");
        File.WriteAllText(docx, "fake docx body");

        var conversation = new AiConversation { Title = "整理第三单元" };
        conversation.Messages.Add(new AiMessage { Role = "user", Content = "整理第三单元" });
        conversation.Messages.Add(new AiMessage { Role = "assistant", Content = "已生成文件" });
        conversation.Messages.Add(new AiMessage
        {
            Role = "artifact",
            Content = "第三单元.docx",
            ArtifactPath = docx,
            ArtifactName = "第三单元.docx",
            ArtifactSize = 14,
            ArtifactVerified = true,
        });

        store.SaveConversations(new[] { conversation });

        var loaded = new AiStore(_dir).LoadConversations().Single();
        var restored = loaded.Messages.Single(m => m.Role == "artifact");

        Assert.Equal(docx, restored.ArtifactPath);
        Assert.Equal("第三单元.docx", restored.ArtifactName);
        Assert.Equal(14, restored.ArtifactSize);
        Assert.True(restored.ArtifactVerified);
        Assert.Equal(3, loaded.Messages.Count);

        // 还原成卡片：IsArtifact 为真，文件在
        var card = ChatItem.FromArtifactMessage(restored, _dir);
        Assert.True(card.IsArtifact);
        Assert.True(card.ArtifactExists);
        Assert.Equal("第三单元.docx", card.ArtifactName);
        Assert.Equal("工作区根目录", card.ArtifactLocationText);
        Assert.Equal(14, card.ArtifactSize);
    }

    [Fact]
    public void Deleted_artifact_still_restores_and_shows_missing()
    {
        var docx = Path.Combine(_dir, "已删除.docx");
        File.WriteAllText(docx, "x");
        File.Delete(docx);

        var card = ChatItem.FromArtifactMessage(new AiMessage
        {
            Role = "artifact",
            Content = "已删除.docx",
            ArtifactPath = docx,
            ArtifactName = "已删除.docx",
            ArtifactSize = 1,
            ArtifactVerified = true,
        }, _dir);

        Assert.True(card.IsArtifact);
        Assert.False(card.ArtifactExists);
        Assert.Equal("文件已不存在", card.ArtifactMissingText);
        Assert.Equal(1, card.ArtifactSize); // 大小沿用存档值，不因文件没了而丢消息
    }

    [Fact]
    public void Old_conversation_file_without_artifact_fields_loads()
    {
        var legacy = """
        [
          {
            "Id": "abc12345",
            "Title": "旧会话",
            "UpdatedAt": "2026-01-01T10:00:00",
            "StorageKey": "20260101-100000_abc1",
            "Messages": [
              { "Role": "user", "Content": "你好", "Time": "2026-01-01T10:00:00" },
              { "Role": "assistant", "Content": "你好，我是本地助手", "Time": "2026-01-01T10:00:05" }
            ]
          }
        ]
        """;

        var store = new AiStore(_dir);
        File.WriteAllText(store.ConversationsPath, legacy);

        var loaded = store.LoadConversations();

        var conversation = Assert.Single(loaded);
        Assert.Equal("旧会话", conversation.Title);
        Assert.Equal(2, conversation.Messages.Count);
        Assert.Null(conversation.Messages[0].ArtifactPath);
        Assert.Null(conversation.Messages[0].ArtifactSize);
        Assert.Null(conversation.Messages[0].ArtifactVerified);
    }

    [Fact]
    public void Non_artifact_messages_are_not_cards()
    {
        var card = ChatItem.FromArtifactMessage(new AiMessage { Role = "assistant", Content = "普通回答" }, _dir);

        Assert.False(card.IsArtifact);
        Assert.False(card.ArtifactExists);
    }
}
