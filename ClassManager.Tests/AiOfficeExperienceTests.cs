using System.IO;
using System.IO.Compression;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using Wpf.Ui.Controls;
using Xunit;

namespace ClassManager.Tests;

public sealed class AiOfficeExperienceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cm-experience-" + Guid.NewGuid().ToString("N"));
    private readonly AiStore _store;

    public AiOfficeExperienceTests()
    {
        Directory.CreateDirectory(_directory);
        _store = new AiStore(_directory);
        _store.SaveSettings(new AiSettings { WorkspaceDirectory = Path.Combine(_directory, "workspace") });
    }

    private AiOfficeViewModel Create(FakeChat? chat = null) => new(new FakeShell(), chat ?? new FakeChat(), _store);

    [Fact]
    public async Task Draft_and_pending_materials_are_isolated_and_survive_reload()
    {
        var vm = Create();
        var first = vm.SelectedConversation!;
        vm.InputText = "第一份草稿";
        var attachment = new AiAttachment { Name = "成绩.csv", SourcePath = "source", WorkspaceFullPath = "local", IsText = true, TextPreview = "姓名,分数" };
        vm.Attachments.Add(attachment);
        vm.NewConversationCommand.Execute(null);
        var second = vm.SelectedConversation!;
        Assert.NotSame(first, second);
        Assert.Empty(vm.InputText);
        Assert.Empty(vm.Attachments);
        vm.InputText = "另一份草稿";
        vm.SelectedConversation = first;
        Assert.Equal("第一份草稿", vm.InputText);
        Assert.Equal("成绩.csv", Assert.Single(vm.Attachments).Name);
        vm.SaveDraft();
        await _store.FlushAsync();

        var reloaded = Create();
        Assert.Equal(first.Id, reloaded.SelectedConversation!.Id);
        Assert.Equal("第一份草稿", reloaded.InputText);
        Assert.Equal("成绩.csv", Assert.Single(reloaded.Attachments).Name);
        Assert.Equal("另一份草稿", reloaded.Conversations.Single(c => c.Id == second.Id).DraftText);
        await _store.FlushAsync();
    }

    [Fact]
    public async Task Deleting_conversation_keeps_teacher_files()
    {
        var vm = Create();
        var conversation = vm.SelectedConversation!;
        var folder = Path.Combine(vm.WorkspacePath, "_conversations", conversation.StorageKey);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "通知.txt");
        File.WriteAllText(file, "需要保留的成果");
        vm.DeleteConversationCommand.Execute(conversation);
        Assert.DoesNotContain(conversation, vm.Conversations);
        Assert.Equal("需要保留的成果", File.ReadAllText(file));
        await _store.FlushAsync();
    }

    [Fact]
    public async Task Save_queue_always_finishes_with_latest_snapshot()
    {
        for (var i = 0; i < 100; i++)
            _store.QueueConversationsSave(new[] { new AiConversation { Id = "latest", Title = $"版本{i}", DraftText = new string('字', 5000) } });
        await _store.FlushAsync();
        Assert.Equal("版本99", Assert.Single(_store.LoadConversations()).Title);
        Assert.Null(_store.LastSaveError);
        Assert.False(File.Exists(_store.ConversationsPath + ".tmp"));
    }

    [Fact]
    public void Cancelled_tool_round_is_repaired_once_without_overwriting_completed_results()
    {
        var history = new List<AiMessage>
        {
            new() { Role = "assistant", ToolCalls = new() { new() { Id = "a", Name = "read_file" }, new() { Id = "b", Name = "write_file" } } },
            new() { Role = "tool", ToolCallId = "a", Content = "已读取" },
            new() { Role = "user", Content = "继续" },
        };
        AiOfficeViewModel.CompleteInterruptedToolCalls(history);
        AiOfficeViewModel.CompleteInterruptedToolCalls(history);
        Assert.Equal(4, history.Count);
        Assert.Equal("已读取", history[1].Content);
        Assert.Equal("b", history[2].ToolCallId);
        Assert.Contains("没有完成", history[2].Content);
        Assert.Equal("user", history[3].Role);
    }

    [Fact]
    public async Task Regenerate_uses_no_tools_and_replaces_only_latest_answer()
    {
        var chat = new FakeChat();
        var vm = Create(chat);
        vm.InputText = "写一句欢迎语";
        await vm.SendCommand.ExecuteAsync(null);
        Assert.True(vm.CanRegenerate);
        Assert.Equal(2, vm.Messages.Count);
        await vm.RegenerateCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Equal("第二次回答", vm.Messages.Last().Content);
        Assert.Equal(0, chat.LastToolCount);
        Assert.Single(chat.LastHistory);
        await _store.FlushAsync();
        Assert.Equal(2, _store.LoadConversations().Single().Messages.Count);
    }

    [Fact]
    public async Task Regenerate_failure_keeps_original_answer()
    {
        var chat = new FakeChat();
        var vm = Create(chat);
        vm.InputText = "写一句欢迎语";
        await vm.SendCommand.ExecuteAsync(null);
        chat.Fail = true;
        await vm.RegenerateCommand.ExecuteAsync(null);
        Assert.Equal("第一次回答", vm.Messages.Last().Content);
        Assert.False(vm.IsBusy);
        await _store.FlushAsync();
    }

    [Fact]
    public async Task Image_attachment_is_marked_and_sent_with_user_message()
    {
        var chat = new FakeChat();
        var vm = Create(chat);
        var path = Path.Combine(_directory, "views.png");
        File.WriteAllBytes(path, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        await vm.AddAttachmentsAsync([path]);
        var attachment = Assert.Single(vm.Attachments);
        Assert.True(attachment.IsImage);
        Assert.Contains("识图", attachment.KindText);

        vm.InputText = "看看这张图";
        await vm.SendCommand.ExecuteAsync(null);

        var userMessage = chat.LastHistory.Last(m => m.Role == "user");
        Assert.NotNull(userMessage.Images);
        Assert.Equal(attachment.WorkspaceFullPath, Assert.Single(userMessage.Images));

        await _store.FlushAsync();
        var saved = _store.LoadConversations().Single().Messages.Last(m => m.Role == "user");
        Assert.Equal(attachment.WorkspaceFullPath, Assert.Single(saved.Images!));
    }

    [Fact]
    public async Task Pdf_extracted_page_images_are_sent_with_message()
    {
        var chat = new FakeChat();
        var vm = Create(chat);
        var page = Path.Combine(_directory, "pdf-page-001.png");
        File.WriteAllBytes(page, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        vm.Attachments.Add(new AiAttachment
        {
            SourcePath = Path.Combine(_directory, "试卷.pdf"),
            WorkspaceFullPath = Path.Combine(_directory, "试卷.pdf"),
            WorkspaceRelativePath = "试卷.pdf",
            Name = "试卷.pdf",
            Size = 1234,
            IsText = false,
            IsImage = false,
            ExtractedImages = new List<string> { page },
            KindText = "PDF · 扫描页已转图 1 张（多模态模型识别）",
        });

        vm.InputText = "帮我看看这份试卷";
        await vm.SendCommand.ExecuteAsync(null);

        var userMessage = chat.LastHistory.Last(m => m.Role == "user");
        Assert.Equal(new[] { page }, userMessage.Images);
    }

    [Fact]
    public async Task Background_material_import_adds_readable_content_to_current_draft()
    {
        var chat = new FakeChat();
        var vm = Create(chat);
        var path = Path.Combine(_directory, "成绩.csv");
        File.WriteAllText(path, "姓名,成绩\n示例,90");
        await vm.AddAttachmentsAsync(new[] { path, path });
        var attached = Assert.Single(vm.Attachments);
        Assert.True(attached.IsText);
        Assert.Contains("示例", attached.TextPreview);
        Assert.True(File.Exists(attached.WorkspaceFullPath));
        Assert.True(vm.CanSend);
        Assert.False(vm.IsAddingAttachments);
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Contains(attached.WorkspaceFullPath, chat.LastHistory.Single(m => m.Role == "user").Content);
        Assert.False(vm.CanRegenerate); // 附件任务不通过纯文字按钮重放。
        await _store.FlushAsync();
    }

    [Fact]
    public void Artifact_preview_extracts_docx_and_bounds_table_preview()
    {
        var docx = Path.Combine(_directory, "通知.docx");
        using (var zip = ZipFile.Open(docx, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            writer.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>家长会通知</w:t></w:r></w:p></w:body></w:document>");
        var preview = AiArtifactPreview.Read(docx);
        Assert.Contains("家长会通知", preview.Text);
        Assert.Contains("不含原文件排版", preview.Description);
        Assert.False(preview.IsError);
        var xlsx = Path.Combine(_directory, "表格.xlsx");
        MiniExcelLibs.MiniExcel.SaveAs(xlsx, Enumerable.Range(0, 60).Select(i => new { 姓名 = "示例" + i, 分数 = i }));
        var table = AiArtifactPreview.Read(xlsx);
        Assert.Equal(30, table.Table!.Count);
        Assert.Equal(2, table.Table!.Table!.Columns.Count);
        Assert.True(AiArtifactPreview.Read(Path.Combine(_directory, "missing.docx")).IsError);
    }

    public void Dispose()
    {
        _store.FlushAsync().GetAwaiter().GetResult();
        try { Directory.Delete(_directory, true); } catch { }
    }

    private sealed class FakeShell : IShell
    {
        public void SetStatus(string message) { }
        public void SetCurrentModule(string moduleName) { }
        public void ShowToast(string title, string message, ControlAppearance appearance) { }
        public Task ImportRosterAsync() => Task.CompletedTask;
    }

    private sealed class FakeChat : IAiChatService
    {
        private int _calls;
        public bool Fail { get; set; }
        public int LastToolCount { get; private set; }
        public IReadOnlyList<AiMessage> LastHistory { get; private set; } = Array.Empty<AiMessage>();
        public string ModelName => "fake";
        public string ActiveKeyLabel => "fake";
        public string LastUsedModel => "fake";
        public string PrimaryModel => "fake";
        public IReadOnlyList<AiModelOption> AvailableModels => Array.Empty<AiModelOption>();
        public string PreferredModel { get; set; } = "";
        public AiUsageTotals SessionUsage { get; } = new();
        public Task<AiTurnResult> CompleteAsync(IReadOnlyList<AiMessage> history, IReadOnlyList<AiToolSpec> tools, IProgress<AiStreamUpdate>? stream, CancellationToken ct)
        {
            LastToolCount = tools.Count;
            LastHistory = history.ToList();
            _calls++;
            return Task.FromResult(Fail ? new AiTurnResult { Ok = false, Error = "模拟断网" } : new AiTurnResult { Ok = true, Content = _calls == 1 ? "第一次回答" : "第二次回答" });
        }
    }
}
