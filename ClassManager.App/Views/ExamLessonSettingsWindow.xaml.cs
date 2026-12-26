using System.Windows;
using ClassManager.App.Services;

namespace ClassManager.App.Views;

public partial class ExamLessonSettingsWindow : Window
{
    public ExamLessonProfile? Profile { get; private set; }
    public ExamLessonSettingsWindow(ExamLessonProfile? profile)
    {
        InitializeComponent();
        Profile = profile;
        Url.Text = (profile ?? new ExamLessonProfile()).Url;
        Model.Text = profile?.Model ?? "";
        VisionModel.Text = profile?.VisionModel ?? "";
        VisionUrl.Text = profile?.VisionUrl ?? "";
        ReviewOutput.Text = (profile?.ReviewMaxOutputTokens ?? 16384).ToString();
        ReviewRequests.Text = (profile?.ReviewMaxRequests ?? 24).ToString();
        ReduceThinking.IsChecked = profile?.ReviewReduceThinking ?? false;
        KeyHint.Text = profile?.Key.Length > 0
            ? "已加密保存。留空沿用原密钥，更换地址时请重新输入。"
            : "密钥使用当前 Windows 账户加密保存。本机接口可留空。";
    }

    private void Forget(object sender, RoutedEventArgs args)
    {
        Profile = null;
        DialogResult = true;
    }

    private void ClearReviewCache(object sender, RoutedEventArgs args)
    {
        try
        {
            ExamLessonReview.ClearSavedResults();
            ErrorText.Text = "已清除核对缓存。下次运行会重新请求并计费，原稿和课件保留。";
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        { ErrorText.Text = "未能清除全部核对缓存，请稍后重试。"; }
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        try
        {
            string url = Url.Text.Trim().TrimEnd('/');
            var current = new ExamLessonProfile { Url = url, Model = Model.Text.Trim(), Key = KeyBox.Password.Trim() };
            if (current.Key.Length == 0 && Profile != null && Profile.Url == url) current.Key = Profile.Key;
            current.VisionModel = VisionModel.Text.Trim();
            current.VisionUrl = VisionUrl.Text.Trim().TrimEnd('/');
            current.VisionKey = VisionKeyBox.Password.Trim();
            if (current.VisionKey.Length == 0 && Profile?.VisionUrl == current.VisionUrl)
                current.VisionKey = Profile.VisionKey;
            current.Endpoint();
            if (!int.TryParse(ReviewOutput.Text, out int output) || output is < 1024 or > 16384)
                throw new ArgumentException("单次输出预算请填写 1024 到 16384。");
            if (!int.TryParse(ReviewRequests.Text, out int requests) || requests is < 1 or > 100)
                throw new ArgumentException("本次请求预算请填写 1 到 100。");
            current.ReviewMaxOutputTokens = output;
            current.ReviewMaxRequests = requests;
            current.ReviewReduceThinking = ReduceThinking.IsChecked == true;
            if (current.VisionModel.Length > 0) current.VisionProfile().Endpoint();
            Profile = current;
            DialogResult = true;
        }
        catch (ArgumentException ex) { ErrorText.Text = ex.Message; }
    }
}
