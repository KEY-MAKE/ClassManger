using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClassManager.App.Converters;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using ClassManager.App.Views;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Markup;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;

namespace AiOfficePreview;

/// <summary>离线界面验收宿主：测试数据独立存放，模型为模拟服务，不使用教师数据或 API 额度。</summary>
internal static partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.tmp-ai-preview"));
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "error.txt"), string.Empty);
        try { if (args.Contains("--classic")) RunClassic(args, output); else Run(args, output); }
        catch (Exception ex) { File.WriteAllText(Path.Combine(output, "error.txt"), ex.ToString()); Environment.ExitCode = 1; }
    }

    private static void SetService(string property, object value) => typeof(AppServices).GetProperty(property)!.SetValue(null, value);

    private static void Run(string[] args, string output)
    {
        var dark = args.Contains("--dark");
        var small = args.Contains("--small");
        var empty = args.Contains("--empty");
        var longHistory = args.Contains("--long");
        var profile = Path.Combine(output, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => { File.AppendAllText(Path.Combine(output, "error.txt"), e.Exception.ToString()); e.Handled = true; app.Shutdown(1); };
        app.Resources.MergedDictionaries.Add(new ThemesDictionary { Theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light });
        app.Resources.MergedDictionaries.Add(new ControlsDictionary());
        foreach (var file in new[] { "Palette", "Typography", "Controls", "AiOffice" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/ClassManager.App;component/Themes/{file}.xaml") });
        app.Resources["BoolToVisibilityConverter"] = new BoolToVisibilityConverter();
        app.Resources["InverseBooleanConverter"] = new InverseBooleanConverter();
        app.Resources["CountToVisibilityConverter"] = new CountToVisibilityConverter();
        app.Resources["BoolToSeatedBrushConverter"] = new BoolToSeatedBrushConverter();
        app.Resources["EnumToBooleanConverter"] = new EnumToBooleanConverter();
        app.Resources["HostHeightConverter"] = new HostHeightConverter();

        // 只装配界面需要的服务，避免启动安装器、凭据刷新与更新检查。
        SetService("Settings", new PreviewSettings(dark));
        SetService("Theme", new ThemeService());
        SetService("RollCall", new RollCallService());
        SetService("Import", new ImportService());
        SetService("Ai", new PreviewChat());
        SetService("PageProvider", new NavigationPageProvider());
        var store = new AiStore(profile);
        SetService("AiStore", store);
        Seed(store, profile, empty, longHistory);
        AppServices.Theme.Apply(dark ? ThemePreference.Dark : ThemePreference.Light);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ClassManager.App;component/Themes/AiOffice.xaml") });

        Trace.AutoFlush = true;
        PresentationTraceSources.DataBindingSource.Listeners.Add(new TextWriterTraceListener(Path.Combine(output, "bindings.log")) { TraceOutputOptions = TraceOptions.None });
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        var shell = new MainWindowViewModel();
        AppServices.PageProvider.Shell = shell;
        var window = new MainWindow(shell) { Width = small ? 1024 : 1400, Height = small ? 640 : 850, AllowRealClose = true, Title = "AI 办公 · 离线验收" };
        window.Loaded += async (_, _) =>
        {
            // 等主窗口 Loaded 完成初始点名导航后再进入 AI 页，避免两次导航互相覆盖。
            await Task.Delay(200);
            var navigated = ((NavigationView)window.FindName("RootNavigation")).Navigate(typeof(AiOfficePage));
            File.WriteAllText(Path.Combine(output, "navigation.txt"), $"Navigated={navigated}");
        };
        if (args.Contains("--capture"))
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                var pages = Descendants(window).OfType<AiOfficePage>().ToList();
                if (pages.Count == 0) throw new InvalidOperationException("AI page not visible: " + string.Join(",", Descendants(window).OfType<FrameworkElement>().Select(e => e.GetType().Name).Distinct()));
                var page = pages[0];
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Task.Delay(300);
                if (args.Contains("--exercise"))
                {
                    await ExerciseAsync(page, window, store, output);
                    page = Descendants(window).OfType<AiOfficePage>().First();
                }
                if (args.Contains("--pane") && page.DataContext is AiOfficeViewModel vm)
                {
                    vm.ToggleArtifactsCommand.Execute(null);
                    if (args.Contains("--docx")) vm.SelectedArtifact = vm.Artifacts.FirstOrDefault();
                    for (var attempt = 0; attempt < 100 && vm.IsPreviewLoading; attempt++) await Task.Delay(100);
                    if (vm.IsPreviewLoading) throw new TimeoutException("成果预览未在 10 秒内完成。");
                }
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var name = $"{(dark ? "dark" : "light")}-{(small ? "small" : "wide")}-{(empty ? "empty" : longHistory ? "long" : "chat")}{(args.Contains("--pane") ? "-pane" : "")}";
                using (var stream = File.Create(Path.Combine(output, name + ".png"))) encoder.Save(stream);
                var input = (FrameworkElement)page.FindName("InputBox");
                var list = (ListBox)page.FindName("MessageList");
                var scroll = Descendants(list).OfType<ScrollViewer>().FirstOrDefault();
                var bounds = input.TransformToAncestor(window).TransformBounds(new Rect(input.RenderSize));
                File.WriteAllText(Path.Combine(output, name + ".json"), JsonSerializer.Serialize(new
                {
                    window.ActualWidth, window.ActualHeight, InputBottom = bounds.Bottom, InputVisible = bounds.Bottom < window.ActualHeight,
                    MessageViewport = scroll?.ViewportHeight, MessageExtent = scroll?.ExtentHeight,
                    MessageOffset = scroll?.VerticalOffset, MessageScrollable = scroll?.ScrollableHeight,
                    MaterializedMessages = Descendants(list).OfType<ListBoxItem>().Count(),
                    Messages = (page.DataContext as AiOfficeViewModel)?.Messages.Count,
                }, new JsonSerializerOptions { WriteIndented = true }));
                Trace.Flush();
                await store.FlushAsync();
                window.Close();
            };
            timer.Start();
        }
        app.Run(window);
    }

    private static async Task ExerciseAsync(AiOfficePage page, MainWindow window, AiStore store, string output)
    {
        var checks = new Dictionary<string, bool>();
        var vm = (AiOfficeViewModel)page.DataContext;
        var input = (TextBox)page.FindName("InputBox");
        var list = (ListBox)page.FindName("MessageList");
        var scroll = Descendants(list).OfType<ScrollViewer>().First();
        vm.InputText = "短草稿";
        window.UpdateLayout();
        var shortHeight = input.ActualHeight;
        vm.InputText = string.Join(Environment.NewLine, Enumerable.Repeat("这是一行用于检查高度的输入内容。", 16));
        window.UpdateLayout();
        checks["ComposerGrows"] = input.ActualHeight > shortHeight && input.ActualHeight <= 170;
        vm.InputText = "请给我一个包含表格和代码的例子。";
        await vm.SendCommand.ExecuteAsync(null);
        await Task.Delay(350);
        window.UpdateLayout();
        checks["FollowsLatest"] = scroll.ScrollableHeight - scroll.VerticalOffset < 3;
        var documentViews = Descendants(list).OfType<ClassManager.App.Controls.MarkdownMessageView>().ToList();
        checks["MarkdownRendered"] = documentViews.Any(v => v.Document.Blocks.OfType<System.Windows.Documents.BlockUIContainer>().Any());
        // 用实际列表的预览键事件模拟用户返回上文；随后新内容不应把阅读位置拉走。
        list.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(list), 0, System.Windows.Input.Key.PageUp) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        scroll.ScrollToTop();
        await Task.Delay(100);
        var before = scroll.VerticalOffset;
        vm.Messages.Last(m => m.IsAssistant).Content += "\n\n" + new string('续', 500);
        await Task.Delay(250);
        checks["ReadingPositionPreserved"] = Math.Abs(scroll.VerticalOffset - before) < 3;
        ((Button)page.FindName("JumpToLatest")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(500);
        checks["JumpToLatest"] = scroll.ScrollableHeight - scroll.VerticalOffset < 3;
        File.WriteAllText(Path.Combine(output, "scroll-check.txt"), $"Offset={scroll.VerticalOffset};Scrollable={scroll.ScrollableHeight};FollowingButton={page.FindName("JumpToLatest")}");
        var first = vm.SelectedConversation;
        vm.InputText = "独立保存的草稿";
        vm.NewConversationCommand.Execute(null);
        checks["NewConversationEmpty"] = vm.IsEmpty && vm.InputText.Length == 0;
        vm.SelectedConversation = first;
        checks["RestoresDraft"] = vm.InputText == "独立保存的草稿";
        vm.SaveDraft();
        await store.FlushAsync();
        vm.InputText = "";
        var nav = (NavigationView)window.FindName("RootNavigation");
        checks["CompactNavigation"] = nav.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftMinimal;
        nav.Navigate(typeof(RollCallPage));
        await Task.Delay(150);
        checks["NavigationRestored"] = nav.PaneDisplayMode == NavigationViewPaneDisplayMode.Left;
        nav.Navigate(typeof(AiOfficePage));
        await Task.Delay(150);
        File.WriteAllText(Path.Combine(output, "interaction-checks.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        if (checks.Any(c => !c.Value)) throw new InvalidOperationException("WPF interaction checks failed: " + string.Join(", ", checks.Where(c => !c.Value).Select(c => c.Key)));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        { var child = VisualTreeHelper.GetChild(parent, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }

    private static void Seed(AiStore store, string workspace, bool empty, bool longHistory)
    {
        var first = new AiConversation { Title = empty ? "新对话" : "家长会通知与安排", UpdatedAt = DateTime.Now };
        if (!empty)
        {
            var path = Path.Combine(workspace, "家长会通知.docx");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open());
                writer.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>家长会通知</w:t></w:r></w:p><w:p><w:r><w:t>尊敬的各位家长：为加强家校沟通，学校拟召开本学期家长会。会议时间、地点请以班级正式通知为准。</w:t></w:r></w:p></w:body></w:document>");
            }
            if (longHistory)
                for (var i = 0; i < 100; i++)
                {
                    first.Messages.Add(new AiMessage { Role = "user", Content = $"第 {i + 1} 项教学安排" });
                    first.Messages.Add(new AiMessage { Role = "assistant", Content = "## 教学安排\n\n" + string.Join("\n\n", Enumerable.Repeat("围绕教学目标组织活动，记录学生反馈，及时调整下一阶段教学计划。", 5)) });
                }
            first.Messages.Add(new AiMessage { Role = "user", Content = "帮我写一份简洁、正式的家长会通知，生成 Word。" });
            first.Messages.Add(new AiMessage { Role = "assistant", Content = "## 家长会通知已整理好\n\n已将会议安排整理为可直接发送的正式通知，重点包括：\n\n- **会议时间与地点**\n- 交流议程与到会要求\n- 班主任联系方式\n\n> 会议时间暂留待确认，方便你核对后发布。\n\n你也可以继续让我调整语气或补充内容。" });
            first.Messages.Add(new AiMessage { Role = "artifact", ArtifactPath = path, ArtifactName = Path.GetFileName(path), ArtifactSize = new FileInfo(path).Length, ArtifactVerified = true });
            var sheet = Path.Combine(workspace, "会议安排.xlsx");
            MiniExcelLibs.MiniExcel.SaveAs(sheet, new[] { new { 环节 = "家校交流", 时间 = "待确认", 地点 = "教室" }, new { 环节 = "教学反馈", 时间 = "待确认", 地点 = "教室" } });
            first.Messages.Add(new AiMessage { Role = "artifact", ArtifactPath = sheet, ArtifactName = Path.GetFileName(sheet), ArtifactSize = new FileInfo(sheet).Length, ArtifactVerified = true });
        }
        store.SaveSettings(new AiSettings { WorkspaceDirectory = workspace, LastConversationId = first.Id });
        store.SaveConversations(new[] { first, new AiConversation { Title = "期中成绩分析", UpdatedAt = DateTime.Now.AddDays(-2) }, new AiConversation { Title = "下周班会课件", UpdatedAt = DateTime.Now.AddDays(-4) } });
    }

    private sealed class PreviewSettings(bool dark) : ISettingsService
    {
        public string SettingsFilePath => string.Empty;
        public AppSettings Current { get; } = new() { Theme = dark ? ThemePreference.Dark : ThemePreference.Light };
        public void Load() { }
        public void Save() { }
    }

    private sealed class PreviewChat : IAiChatService
    {
        public string ModelName => "教师办公模型";
        public string ActiveKeyLabel => "preview";
        public string LastUsedModel => "";
        public string PrimaryModel => "preview";
        public IReadOnlyList<AiModelOption> AvailableModels => new[] { new AiModelOption { Id = "preview", Label = "教师办公模型" } };
        public string PreferredModel { get; set; } = "";
        public AiUsageTotals SessionUsage { get; } = new();
        public async Task<AiTurnResult> CompleteAsync(IReadOnlyList<AiMessage> history, IReadOnlyList<AiToolSpec> tools, IProgress<AiStreamUpdate>? stream, CancellationToken ct)
        {
            var text = "## 办公任务\n\n收到你的要求。我们可以先确认以下内容：\n\n1. 目标与使用场景\n2. 已有材料与输出格式\n3. 需要保留的细节\n\n| 项目 | 状态 |\n| --- | --- |\n| 材料整理 | 等待确认 |\n| 文件生成 | 等待确认 |\n\n```text\n示例内容\n```\n\n这是一条离线验收回复。";
            foreach (var chunk in text.Chunk(5)) { await Task.Delay(65, ct); stream?.Report(new AiStreamUpdate(new string(chunk), null)); }
            return new AiTurnResult { Ok = true, Content = text };
        }
    }
}
