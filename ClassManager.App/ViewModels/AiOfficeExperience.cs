using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using ClassManager.App.Models;
using ClassManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace ClassManager.App.ViewModels;

/// <summary>AI 页的会话、草稿与成果交互。模型调用和内置 API 保持在原服务中。</summary>
public sealed partial class AiOfficeViewModel
{
    private ICollectionView? _conversationView;
    public ICollectionView ConversationView => _conversationView ??= CreateConversationView();
    public ObservableCollection<ChatItem> Artifacts { get; } = new();
    public bool IsEmpty => Messages.Count == 0;
    public bool HasArtifacts => Artifacts.Count > 0;
    public string ArtifactCountText => Artifacts.Count == 0 ? "成果" : $"成果 · {Artifacts.Count}";
    public bool HasPreviewTable => PreviewTable is not null;
    public bool HasPreviewSelection => SelectedArtifact is not null;
    public bool CanRegenerate => !IsBusy && !IsAddingAttachments && _history.LastOrDefault()?.Role == "assistant"
        && _history.LastOrDefault()?.ToolCalls is not { Count: > 0 }
        && _history.TakeLast(2).FirstOrDefault()?.Role == "user"
        && (_history.TakeLast(2).FirstOrDefault()?.DisplayContent is null
            || _history.TakeLast(2).FirstOrDefault()?.DisplayContent == _history.TakeLast(2).FirstOrDefault()?.Content);

    [ObservableProperty] private string _conversationSearch = string.Empty;
    [ObservableProperty] private bool _isSidebarOpen = true;
    [ObservableProperty] private bool _isArtifactPaneOpen;
    [ObservableProperty] private ChatItem? _selectedArtifact;
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private string _previewDescription = string.Empty;
    [ObservableProperty] private DataView? _previewTable;
    [ObservableProperty] private bool _isPreviewLoading;
    [ObservableProperty] private bool _isAddingAttachments;

    private DispatcherTimer? _draftTimer;
    private bool _restoringDraft;
    private bool _draftDirty;
    private int _previewVersion;

    private ICollectionView CreateConversationView()
    {
        var view = CollectionViewSource.GetDefaultView(Conversations);
        view.Filter = item => item is AiConversation c &&
            (string.IsNullOrWhiteSpace(ConversationSearch) || c.Title.Contains(ConversationSearch.Trim(), StringComparison.OrdinalIgnoreCase));
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AiConversation.DateGroup)));
        view.SortDescriptions.Add(new SortDescription(nameof(AiConversation.UpdatedAt), ListSortDirection.Descending));
        if (view is ICollectionViewLiveShaping live)
        {
            if (live.CanChangeLiveSorting) live.IsLiveSorting = true;
            if (live.CanChangeLiveGrouping) live.IsLiveGrouping = true;
        }
        return view;
    }

    private void InitializeExperience()
    {
        Messages.CollectionChanged += (_, _) =>
        {
            var latest = Messages.LastOrDefault(m => m.IsAssistant || m.IsError);
            foreach (var item in Messages) item.IsLatestReply = ReferenceEquals(item, latest);
            var artifacts = Messages.Where(m => m.IsArtifact).ToList();
            if (!Artifacts.SequenceEqual(artifacts)) { Artifacts.Clear(); foreach (var artifact in artifacts) Artifacts.Add(artifact); }
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasArtifacts));
            OnPropertyChanged(nameof(ArtifactCountText));
            OnPropertyChanged(nameof(CanRegenerate));
        };
        Attachments.CollectionChanged += (_, _) =>
        {
            if (!_restoringDraft && SelectedConversation is not null)
            {
                SelectedConversation.DraftAttachments = Attachments.ToList();
                _draftDirty = true;
                ScheduleDraftSave();
            }
            OnPropertyChanged(nameof(CanSend));
        };
    }

    partial void OnConversationSearchChanged(string value) => _conversationView?.Refresh();
    partial void OnPreviewTableChanged(DataView? value) => OnPropertyChanged(nameof(HasPreviewTable));
    partial void OnIsAddingAttachmentsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanOptimize));
        OnPropertyChanged(nameof(CanSwitchConversation));
        OnPropertyChanged(nameof(CanRegenerate));
    }

    private void RememberDraft()
    {
        if (SelectedConversation is null || _restoringDraft) return;
        SelectedConversation.DraftText = InputText;
        SelectedConversation.DraftAttachments = Attachments.ToList();
    }

    private void RestoreDraft(AiConversation? conversation)
    {
        _restoringDraft = true;
        InputText = conversation?.DraftText ?? string.Empty;
        Attachments.Clear();
        foreach (var attachment in conversation?.DraftAttachments ?? new List<AiAttachment>()) Attachments.Add(attachment);
        _restoringDraft = false;
        SelectedArtifact = null;
        IsArtifactPaneOpen = false;
    }

    private void ScheduleDraftSave()
    {
        if (_restoringDraft || Application.Current is null) return;
        _draftTimer ??= CreateDraftTimer();
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private DispatcherTimer CreateDraftTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
        timer.Tick += (_, _) => { timer.Stop(); Persist(); };
        return timer;
    }

    public void SaveDraft()
    {
        _draftTimer?.Stop();
        RememberDraft();
        Persist();
    }

    partial void OnSelectedConversationChanging(AiConversation? value)
    {
        RememberDraft();
        // 在切换前保存独立快照；草稿不能等到下一次模型调用才落盘。
        if (SelectedConversation is not null && _draftDirty) _store.QueueConversationsSave(Conversations.Select(CloneForSave).ToList());
        _draftDirty = false;
    }

    partial void OnSelectedArtifactChanged(ChatItem? value)
    {
        OnPropertyChanged(nameof(HasPreviewSelection));
        _ = LoadPreviewAsync(value, ++_previewVersion);
    }

    private async Task LoadPreviewAsync(ChatItem? item, int version)
    {
        PreviewText = string.Empty;
        PreviewTable = null;
        PreviewDescription = string.Empty;
        if (item?.ArtifactPath is not { Length: > 0 } path) { IsPreviewLoading = false; return; }
        IsPreviewLoading = true;
        var result = await Task.Run(() => AiArtifactPreview.Read(path));
        if (version != _previewVersion) return;
        PreviewText = result.Text;
        PreviewDescription = result.Description;
        PreviewTable = result.Table;
        IsPreviewLoading = false;
    }

    [RelayCommand] private void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;
    [RelayCommand] private void ToggleArtifacts()
    {
        IsArtifactPaneOpen = !IsArtifactPaneOpen;
        if (IsArtifactPaneOpen && SelectedArtifact is null) SelectedArtifact = Artifacts.LastOrDefault();
    }
    [RelayCommand] private void CloseArtifacts() => IsArtifactPaneOpen = false;
    [RelayCommand] private void PreviewArtifact(ChatItem? item)
    {
        if (item is null) return;
        item.RefreshArtifactState();
        IsArtifactPaneOpen = true;
        if (ReferenceEquals(SelectedArtifact, item)) _ = LoadPreviewAsync(item, ++_previewVersion);
        else SelectedArtifact = item;
    }

    [RelayCommand] private void UseSuggestion(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) InputText = text;
    }

    [RelayCommand] private void CopyMessage(ChatItem? item)
    {
        if (string.IsNullOrWhiteSpace(item?.Content)) return;
        try { Clipboard.SetText(item.Content); _shell.ShowToast("已复制", "回答已复制到剪贴板。", ControlAppearance.Success); }
        catch { _shell.ShowToast("暂时无法复制", "剪贴板正在被其他程序使用，请稍后重试。", ControlAppearance.Caution); }
    }

    /// <summary>只重写最近的纯文字回答，不提供工具，不重放文件操作。</summary>
    [RelayCommand] private async Task RegenerateAsync()
    {
        if (!CanRegenerate) return;
        var original = Messages.LastOrDefault(m => m.IsAssistant || m.IsError);
        if (original is null) return;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var candidate = new ChatItem { IsStreaming = true };
        Messages.Add(candidate);
        StatusText = "正在重新组织回答…";
        try
        {
            var request = _history.Take(_history.Count - 1).ToList();
            var progress = new Progress<AiStreamUpdate>(update =>
            {
                candidate.Content += update.ContentDelta ?? string.Empty;
                candidate.Reasoning += update.ReasoningDelta ?? string.Empty;
            });
            var result = await _chat.CompleteAsync(request, Array.Empty<AiToolSpec>(), progress, _cts.Token);
            if (!result.Ok || string.IsNullOrWhiteSpace(result.Content) || result.ToolCalls.Count > 0 || result.MarkerLoop || result.DsmlLeak || result.ReasoningOnly)
                throw new InvalidOperationException(result.Error ?? "暂时未能生成新的文字回答，请稍后重试。");
            candidate.Content = AiTextSanitizer.Redact(result.Content);
            candidate.Reasoning = AiTextSanitizer.Clean(result.Reasoning);
            _history[^1] = new AiMessage { Role = "assistant", Content = AiTextSanitizer.Clean(result.Content), DisplayContent = candidate.Content, Reasoning = candidate.Reasoning };
            Messages.Remove(original);
            candidate.IsStreaming = false;
            StatusText = "已重新生成";
            RefreshModelBadge();
            Persist();
        }
        catch (OperationCanceledException) { Messages.Remove(candidate); StatusText = "已停止，保留原回答"; }
        catch (Exception ex) { Messages.Remove(candidate); StatusText = "未能重新生成，已保留原回答"; _shell.ShowToast("重新生成失败", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Caution); }
        finally { candidate.IsStreaming = false; IsBusy = false; _cts.Dispose(); _cts = null; }
    }

    [RelayCommand] private void SaveArtifactAs(ChatItem? item)
    {
        if (item?.ArtifactPath is not { Length: > 0 } path || !File.Exists(path))
        { _shell.ShowToast("文件已不存在", "请检查原文件夹。", ControlAppearance.Caution); return; }
        var dialog = new SaveFileDialog { FileName = Path.GetFileName(path), DefaultExt = Path.GetExtension(path), Filter = "原格式文件|*" + Path.GetExtension(path) + "|所有文件|*.*" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase)) File.Copy(path, dialog.FileName, overwrite: true);
            _shell.ShowToast("已另存为", Path.GetFileName(dialog.FileName), ControlAppearance.Success);
        }
        catch (Exception ex) { _shell.ShowToast("保存失败", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Danger); }
    }

    [RelayCommand] private async Task AddFilesAsync()
    {
        if (IsBusy || IsAddingAttachments) return;
        var dialog = new OpenFileDialog { Title = "添加办公材料", Multiselect = true, Filter = "办公文件/图片|*.docx;*.xlsx;*.xls;*.xlsm;*.pptx;*.txt;*.md;*.csv;*.pdf;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|所有文件|*.*" };
        if (dialog.ShowDialog() == true) await AddAttachmentsAsync(dialog.FileNames);
    }

    /// <summary>文件 IO 与解析在后台进行，切换会话暂时锁定，解析结果只加入原会话。</summary>
    public async Task AddAttachmentsAsync(IReadOnlyList<string> paths)
    {
        if (IsBusy || IsAddingAttachments || paths.Count == 0) return;
        IsAddingAttachments = true;
        StatusText = "正在读取材料…";
        try
        {
            var root = EnsureWorkspace();
            var folder = ConversationFolder();
            var known = Attachments.Select(a => a.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var readProgress = new Progress<string>(message => { try { StatusText = message; } catch { } });
            foreach (var path in paths)
            {
                if (known.Contains(path)) continue;
                try
                {
                    var attachment = await ImportAttachmentAsync(path, root, folder, readProgress, CancellationToken.None);
                    if (attachment is not null) { Attachments.Add(attachment); known.Add(path); }
                }
                catch (Exception ex) { _shell.ShowToast("材料读取失败", $"{Path.GetFileName(path)}：{AiErrorPhrases.Humanize(ex.Message, brief: true)}", ControlAppearance.Caution); }
            }
            StatusText = $"已添加 {Attachments.Count} 份材料";
            SaveDraft();
        }
        catch (Exception ex) { _shell.ShowToast("无法添加材料", AiErrorPhrases.Humanize(ex.Message, brief: true), ControlAppearance.Caution); }
        finally { IsAddingAttachments = false; }
    }

    private static string CopyIntoConversation(string path, string folder)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("文件已不存在。", path);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, info.Name);
        var index = 1;
        while (File.Exists(target) && !string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(info.Name)} ({index++}){info.Extension}");
        if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) File.Copy(path, target);
        return target;
    }

    private static AiAttachment? ImportAttachment(string path, string root, string folder)
    {
        if (Directory.Exists(path)) return null;
        var target = CopyIntoConversation(path, folder);
        var outcome = AiDocumentReader.Read(target);
        return new AiAttachment
        {
            SourcePath = path, WorkspaceFullPath = target, WorkspaceRelativePath = Path.GetRelativePath(root, target).Replace('\\', '/'),
            Name = Path.GetFileName(target), Size = new FileInfo(target).Length, IsText = outcome.Ok, TextPreview = outcome.Ok ? outcome.Text : null,
            IsImage = outcome.Kind == AiDocumentReader.Kind.Image,
            KindText = outcome.Kind switch { AiDocumentReader.Kind.Spreadsheet => "表格 · 已就绪", AiDocumentReader.Kind.Document => "文档 · 已就绪", AiDocumentReader.Kind.Text => "文本 · 已就绪", AiDocumentReader.Kind.Image => "图片 · 可识图（多模态模型）", _ => "无法提取文字，可移除后更换格式" },
        };
    }

    /// <summary>
    /// 读取附件。PDF 单独走：文字层直接抽文本；扫描页转成 PNG，随后随消息发给多模态模型识别。
    /// </summary>
    private static async Task<AiAttachment?> ImportAttachmentAsync(
        string path, string root, string folder, IProgress<string>? progress, CancellationToken ct)
    {
        if (Directory.Exists(path)) return null;

        if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() => ImportAttachment(path, root, folder), ct).ConfigureAwait(false);
        }

        var target = CopyIntoConversation(path, folder);
        var pageDir = Path.Combine(folder, "pdf-pages", Path.GetFileNameWithoutExtension(target));
        var result = await new AiPdfReader().ReadAsync(target, pageDir, progress, ct).ConfigureAwait(false);

        var textPreview = string.IsNullOrWhiteSpace(result.Text) ? null : result.Text;
        var kind = result.ImagePages > 0
            ? result.TextPages > 0
                ? $"PDF · 文本 {result.TextPages} 页 + 扫描转图 {result.ImagePages} 张"
                : $"PDF · 扫描页已转图 {result.ImagePages} 张（多模态模型识别）"
            : $"PDF · 文本 {result.TextPages} 页";
        if (result.Truncated) kind += $"（共 {result.TotalPages} 页，仅处理前 {result.TextPages + result.ImagePages} 页）";

        return new AiAttachment
        {
            SourcePath = path, WorkspaceFullPath = target, WorkspaceRelativePath = Path.GetRelativePath(root, target).Replace('\\', '/'),
            Name = Path.GetFileName(target), Size = new FileInfo(target).Length,
            IsText = textPreview is not null, TextPreview = textPreview,
            IsImage = false,
            ExtractedImages = result.ImagePaths.Count > 0 ? result.ImagePaths.ToList() : null,
            KindText = kind,
        };
    }

    /// <summary>中断后补齐工具协议配对；下一轮不能携带没有结果的 tool_call。</summary>
    public static void CompleteInterruptedToolCalls(IList<AiMessage> history)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var message = history[i];
            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 }) continue;
            var end = i + 1;
            var answered = new HashSet<string>(StringComparer.Ordinal);
            while (end < history.Count && history[end].Role == "tool")
            { if (history[end].ToolCallId is { } id) answered.Add(id); end++; }
            foreach (var call in message.ToolCalls)
            {
                if (!answered.Add(call.Id)) continue;
                history.Insert(end++, new AiMessage { Role = "tool", ToolCallId = call.Id, ToolName = call.Name, Content = "本次任务已中断，此工具没有完成。请先检查现有文件状态，不要假设操作成功。" });
            }
        }
    }
}
