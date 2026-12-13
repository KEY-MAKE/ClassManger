using System.IO;
using System.Windows;
using System.Windows.Media;
using ClassManager.App.Controls;
using ClassManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClassManager.App.ViewModels;

public sealed partial class Exam2PptViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompletedResult))]
    private string _completedOutputPath = string.Empty;
    public bool HasCompletedResult => !string.IsNullOrWhiteSpace(CompletedOutputPath);
    public string OutputName => string.IsNullOrWhiteSpace(OutputPath) ? "选择试卷后自动命名" : Path.GetFileName(OutputPath);
    [RelayCommand] private void OpenCompleted() => FilePathMenu.Open(CompletedOutputPath);
    [RelayCommand] private void OpenExam() => FilePathMenu.Open(ExamPath);
    [RelayCommand] private void OpenAnswer() => FilePathMenu.Open(AnswerPath);
    [RelayCommand] private void CopyLog()
    { try { if (!string.IsNullOrEmpty(LogText)) Clipboard.SetText(LogText); } catch { _shell.SetStatus("剪贴板忙，请稍后重试"); } }
}

public sealed partial class PdfToWordViewModel
{
    public string CompletedFileName => Path.GetFileName(OutputFileText);
    public string ProcessingDescription => UseAiCleanup
        ? "基础转换在本机完成；AI 整理会将提取的文字发送到内置 AI 服务。"
        : "基础转换在本机完成，不上传文档内容。";
    [RelayCommand] private void OpenPdf() => FilePathMenu.Open(PdfPath);
    [RelayCommand] private void CopyLog()
    { try { if (Logs.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, Logs)); } catch { StatusText = "剪贴板忙，请稍后重试"; } }
}

public sealed partial class IdPhotoViewModel
{
    [ObservableProperty] private ImageSource? _resultPreviewImage;
    [ObservableProperty] private string _resultPreviewDescription = "选择生成结果查看预览";
    private int _previewRequest;
    public async Task RefreshResultPreviewAsync()
    {
        var version = ++_previewRequest;
        ResultPreviewImage = null;
        ResultPreviewDescription = "正在读取图片…";
        var result = await Task.Run(() => PhotoResultPreview.Read(SelectedResult));
        if (version != _previewRequest) return;
        ResultPreviewImage = result.Image;
        ResultPreviewDescription = result.Description;
    }
    [RelayCommand] private void CopyLog()
    { try { if (Logs.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, Logs)); } catch { StatusText = "剪贴板忙，请稍后重试"; } }
}
