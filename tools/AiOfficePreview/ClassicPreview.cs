using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
using Button = System.Windows.Controls.Button;
using Page = System.Windows.Controls.Page;
using DataGrid = System.Windows.Controls.DataGrid;

namespace AiOfficePreview;

internal static partial class Program
{
    private static void RunClassic(string[] args, string output)
    {
        var module = args.FirstOrDefault(a => a.StartsWith("--module="))?.Split('=')[1] ?? "roll";
        var types = new Dictionary<string, Type> { ["roll"] = typeof(RollCallPage), ["seat"] = typeof(SeatPage), ["exam"] = typeof(Exam2PptPage), ["pdf"] = typeof(PdfToWordPage), ["photo"] = typeof(IdPhotoPage) };
        var dark = args.Contains("--dark"); var small = args.Contains("--small");
        output = Path.Combine(output, "classic"); Directory.CreateDirectory(output);
        var name = $"{module}-{(dark ? "dark" : "light")}-{(small ? "small" : "wide")}";
        File.WriteAllText(Path.Combine(output, name + "-error.txt"), string.Empty);
        var profile = Path.Combine(output, "sample-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(profile);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => { File.WriteAllText(Path.Combine(output, name + "-error.txt"), e.Exception.ToString()); e.Handled = true; app.Shutdown(1); };
        app.Resources.MergedDictionaries.Add(new ThemesDictionary { Theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light });
        app.Resources.MergedDictionaries.Add(new ControlsDictionary());
        foreach (var resource in new[] { "Palette", "Typography", "Controls", "AiOffice" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/ClassManager.App;component/Themes/{resource}.xaml") });
        app.Resources["BoolToVisibilityConverter"] = new BoolToVisibilityConverter();
        app.Resources["InverseBooleanConverter"] = new InverseBooleanConverter();
        app.Resources["CountToVisibilityConverter"] = new CountToVisibilityConverter();
        app.Resources["BoolToSeatedBrushConverter"] = new BoolToSeatedBrushConverter();
        app.Resources["EnumToBooleanConverter"] = new EnumToBooleanConverter();
        app.Resources["HostHeightConverter"] = new HostHeightConverter();
        var settings = new PreviewSettings(dark);
        SetService("Settings", settings); SetService("Theme", new ThemeService()); SetService("Import", new ImportService());
        SetService("RollCall", new RollCallService()); SetService("Seating", new SeatingService()); SetService("Export", new ExportService());
        SetService("PageProvider", new NavigationPageProvider()); SetService("Exam2Ppt", new ClassicExamEngine());
        SetService("IdPhoto", new ClassicPhotoEngine());
        var roster = (args.Contains("--empty") ? Array.Empty<string>() : new[] { "张三", "李四", "王五", "周子涵", "陈晓宁", "刘思远", "赵景行", "宋知夏", "林悦", "许安然", "欧阳明月", "阿卜杜拉·艾合买提" }).Select((n, i) => new Student(n, 98 - i * 3)).ToArray();
        AppServices.RollCall.LoadRoster(roster); AppServices.Seating.LoadRoster(roster);
        AppServices.Seating.UpdateLayout(4, 4);
        for (var i = 0; i < Math.Min(10, roster.Length); i++) AppServices.Seating.Layout.Set(i / 4, i % 4, roster[i].Name);
        if (roster.Length > 10) AppServices.Seating.Layout.Set(-1, 0, roster[10].Name);
        AppServices.Theme.Apply(dark ? ThemePreference.Dark : ThemePreference.Light);
        var trace = new TextWriterTraceListener(Path.Combine(output, name + "-bindings.log"));
        Trace.AutoFlush = true; PresentationTraceSources.DataBindingSource.Listeners.Add(trace); PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        var shell = new MainWindowViewModel { ClassName = "示例班级 · 12 人" }; AppServices.PageProvider.Shell = shell;
        var window = new MainWindow(shell) { Width = small ? 1024 : 1400, Height = small ? 640 : 800, AllowRealClose = true };
        var ready = new TaskCompletionSource<Page>();
        window.Loaded += async (_, _) =>
        {
            await Task.Delay(200);
            var navigation = (NavigationView)window.FindName("RootNavigation");
            Page? page = null;
            for (var attempt = 0; attempt < 50 && page is null; attempt++)
            {
                if (attempt % 10 == 0) navigation.Navigate(types[module]);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Task.Delay(100);
                page = Descendants(window).OfType<Page>().FirstOrDefault(p => p.GetType() == types[module]);
            }
            if (page is null) throw new InvalidOperationException("页面导航未完成：" + module);
            var image = Path.Combine(profile, "示例_一寸_蓝底.png"); WritePreviewImage(image);
            var material = Path.Combine(profile, "第三单元练习.docx");
            using (var zip = ZipFile.Open(material, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open())) writer.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>示例材料</w:t></w:r></w:p></w:body></w:document>");
            if (page.DataContext is RollCallViewModel roll)
            { roll.EffectMode = RollEffectMode.None; await roll.RollCommand.ExecuteAsync(null); roll.EffectMode = RollEffectMode.Light; }
            if (page is Exam2PptPage)
            {
                if (args.Contains("--reading")) SetService("Exam2Ppt", new Exam2PptService());
                page.DataContext = new Exam2PptViewModel(shell, new Exam2PptSettingsStore(profile));
            }
            if (!args.Contains("--empty") && page.DataContext is Exam2PptViewModel exam)
            { exam.ExamPath = material; exam.AnswerPath = material; exam.OutputPath = Path.Combine(profile, "第三单元讲评.pptx"); exam.UseAiNormalize = false; exam.OpenAfterDone = false; }
            if (args.Contains("--reading") && page.DataContext is Exam2PptViewModel reading)
            {
                reading.Subject = "语文";
                reading.AnswerPath = "";
                using var zip = ZipFile.Open(material, ZipArchiveMode.Update);
                using (var typesPart = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open()))
                    typesPart.Write("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>""");
                using (var links = new StreamWriter(zip.CreateEntry("_rels/.rels").Open()))
                    links.Write("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml" Id="rId1"/></Relationships>""");
                using var document = zip.GetEntry("word/document.xml")!.Open();
                document.SetLength(0);
                using var text = new StreamWriter(document);
                text.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>阅读下面的文字。</w:t></w:r></w:p><w:p><w:r><w:t>1. 示例题目</w:t></w:r></w:p></w:body></w:document>""");
            }
            if (!args.Contains("--empty") && page.DataContext is PdfToWordViewModel pdf)
            { pdf.PdfPath = Path.Combine(profile, "示例.pdf"); pdf.OutputDirectory = profile; pdf.StatusText = "示例转换完成"; pdf.OutputFileText = material; pdf.Logs.Add("[离线验收] 已完成，未运行真实转换或 AI 请求。"); }
            if (!args.Contains("--empty") && page.DataContext is IdPhotoViewModel photo)
            { photo.SetSource(image); photo.OutputDirectory = profile; photo.Results.Add(image); photo.SelectedResult = image; await photo.RefreshResultPreviewAsync(); }
            await Task.Delay(250);
            ready.SetResult(page);
        };
        if (args.Contains("--capture"))
        {
            window.ContentRendered += async (_, _) =>
            {
                var page = await ready.Task;
                if (args.Contains("--exercise")) await ExerciseClassicAsync(page, window, output, name);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Task.Delay(250); window.UpdateLayout();
                CaptureClassicWindow(window, Path.Combine(output, name + ".png"));
                if (module == "exam" && args.Contains("--lesson-api"))
                {
                    var apiWindow = new ExamLessonSettingsWindow(new ExamLessonProfile
                    {
                        Url = "https://teacher.invalid/v1", Model = "text-example", Key = "dummy-preview-only",
                        VisionModel = "vision-example", VisionUrl = "https://vision.invalid/v1"
                    }) { Owner = window, Height = small ? 570 : 740 };
                    apiWindow.Show();
                    foreach(var expander in Descendants(apiWindow).OfType<Expander>()) expander.IsExpanded = true;
                    await Task.Delay(250);
                    apiWindow.UpdateLayout();
                    CaptureClassicWindow(apiWindow, Path.Combine(output, name + "-lesson-api.png"));
                    Descendants(apiWindow).OfType<ScrollViewer>().First().ScrollToEnd();
                    await Task.Delay(150);
                    CaptureClassicWindow(apiWindow, Path.Combine(output, name + "-lesson-budget.png"));
                    apiWindow.Close();
                }
                var buttons = Descendants(page).OfType<Wpf.Ui.Controls.Button>().Where(b => b.IsVisible && b.Content is string text && text is "开始生成" or "开始转换" or "生成证件照" or "随机点名").Select(b => new { Title = b.Content, Bounds = b.TransformToAncestor(window).TransformBounds(new Rect(b.RenderSize)).ToString(), Visible = b.TransformToAncestor(window).TransformBounds(new Rect(b.RenderSize)).Bottom < window.ActualHeight }).ToArray();
                File.WriteAllText(Path.Combine(output, name + ".json"), JsonSerializer.Serialize(new { window.ActualWidth, window.ActualHeight, Dpi = VisualTreeHelper.GetDpi(window).PixelsPerDip, PrimaryButtons = buttons }, new JsonSerializerOptions { WriteIndented = true }));
                foreach (var palette in app.Windows.OfType<StudentPaletteWindow>().ToArray()) CaptureClassicWindow(palette, Path.Combine(output, name + "-palette.png"));
                trace.Flush(); window.Close();
            };
        }
        app.Run(window);
    }

    private static async Task ExerciseClassicAsync(Page page, MainWindow window, string output, string name)
    {
        var checks = new Dictionary<string, bool>();
        if (page.DataContext is RollCallViewModel roll)
        {
            var before = AppServices.RollCall.History.Count;
            await roll.RollCommand.ExecuteAsync(null);
            checks["SingleRollAfterAnimation"] = AppServices.RollCall.History.Count == before + 1;
            checks["ListFollowsResult"] = ReferenceEquals(((DataGrid)page.FindName("StudentList")).SelectedItem, roll.CurrentStudent);
            var resultPanel = (FrameworkElement)page.FindName("ResultPanel");
            checks["ResultVisible"] = resultPanel.TransformToAncestor(window).TransformBounds(new Rect(resultPanel.RenderSize)).Bottom < window.ActualHeight;
            var enlarge = Descendants(page).OfType<Wpf.Ui.Controls.Button>().Single(b => b.Content as string == "放大结果");
            enlarge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var enlarged = Application.Current.Windows.OfType<RollResultWindow>().Single();
            checks["EnlargedSharesCommand"] = ReferenceEquals(enlarged.InputBindings.OfType<KeyBinding>().Single().Command, roll.RollCommand);
            enlarged.Close();
        }
        if (page.DataContext is SeatViewModel seat)
        {
            var palette = Application.Current.Windows.OfType<StudentPaletteWindow>().Single();
            var filter = (System.Windows.Controls.CheckBox)palette.FindName("UnseatedOnly"); filter.IsChecked = true;
            var items = (ItemsControl)palette.FindName("ChipList");
            checks["OnlyUnseatedInitially"] = items.Items.Count == 1;
            var map = (ClassManager.App.Controls.SeatMapControl)page.FindName("SeatMap");
            var layout = AppServices.Seating.Layout;
            var xs = SeatMapGeometry.ColumnOffsets(layout, layout.ShowHeaders);
            var ys = SeatMapGeometry.RowOffsets(layout, layout.ShowHeaders);
            checks["InvalidDropRejected"] = !map.DropStudentAt("阿卜杜拉·艾合买提", new Point(-10, -10));
            checks["OccupiedDropPreserved"] = !map.DropStudentAt("阿卜杜拉·艾合买提", new Point(xs[0] + 5, ys[0] + 5)) && layout.Get(0, 0) == "张三";
            checks["CanvasDropRoutedToViewModel"] = map.DropStudentAt("阿卜杜拉·艾合买提", new Point(xs[3] + 5, ys[3] + 5));
            await Task.Delay(100);
            checks["DropFiltersImmediately"] = items.Items.Count == 0;
            seat.UndoCommand.Execute(null); await Task.Delay(100);
            checks["UndoRestoresUnseated"] = items.Items.Count == 1 && AppServices.Seating.Layout.Get(3, 3) is null;
            checks["PlatformRetained"] = AppServices.Seating.Layout.Get(-1, 0) == "欧阳明月";
        }
        if (page.DataContext is Exam2PptViewModel exam)
        {
            await exam.StartCommand.ExecuteAsync(null);
            File.WriteAllText(Path.Combine(output, name + "-engine.log"), exam.LogText);
            checks["ResultOpensActualPath"] = exam.HasCompletedResult && File.Exists(exam.CompletedOutputPath);
            checks["ResultNameShown"] = exam.OutputName == "第三单元讲评.pptx";
            checks["PreparedWord"] = exam.HasMaterials && File.Exists(Path.Combine(exam.MaterialsFolder, "原卷.docx"));
            if (exam.IsReading) checks["ScrollFile"] = exam.HasScrollFile && File.Exists(exam.ScrollFile);
        }
        if (page.DataContext is IdPhotoViewModel photo)
        {
            checks["ActualImagePreview"] = photo.ResultPreviewImage is not null && photo.ResultPreviewDescription.Contains("295 × 413");
            photo.SelectedResult = Path.Combine(output, "missing.png"); await photo.RefreshResultPreviewAsync();
            checks["MissingImageHandled"] = photo.ResultPreviewImage is null;
            photo.SelectedResult = photo.Results[0]; await photo.RefreshResultPreviewAsync();
        }
        File.WriteAllText(Path.Combine(output, name + "-checks.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        if (checks.Any(c => !c.Value)) throw new InvalidOperationException("Classic checks failed: " + string.Join(",", checks.Where(c => !c.Value).Select(c => c.Key)));
    }

    private static void CaptureClassicWindow(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }
    private static void WritePreviewImage(string path)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(67, 142, 219)), null, new Rect(0, 0, 295, 413));
            drawing.DrawEllipse(Brushes.LightGray, null, new Point(148, 350), 105, 140);
            drawing.DrawEllipse(Brushes.Bisque, null, new Point(148, 155), 54, 75);
        }
        var bitmap = new RenderTargetBitmap(295, 413, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }

    private sealed class ClassicExamEngine : IExam2PptService
    {
        public string PayloadVersion => "offline-preview";
        public string EngineRoot => "";
        public string? LastEngineError => null;
        public Task<bool> EnsureEngineAsync(IProgress<string>? progress, CancellationToken ct) => Task.FromResult(true);
        public Task<Exam2PptResult> GenerateAsync(Exam2PptOptions options, IProgress<Exam2PptProgress>? progress, CancellationToken ct)
        { File.WriteAllText(options.OutputPath, "仅供离线界面验收的示例成果"); return Task.FromResult(new Exam2PptResult { Ok = true, OutputPath = options.OutputPath, SlideCount = 12, LogLines = new[] { "[离线验收] 已生成示例成果；没有运行真实引擎或调用 AI。" } }); }
    }
    private sealed class ClassicPhotoEngine : IIdPhotoService
    {
        public bool IsReady => true;
        public string? LastError => null;
        public Task<bool> EnsureDependenciesAsync(IProgress<string>? progress, CancellationToken ct) => Task.FromResult(true);
        public Task<IdPhotoResult> GenerateAsync(string srcImage, string outDir, IdPhotoSpec spec, IProgress<string>? progress, CancellationToken ct) => Task.FromResult(new IdPhotoResult(false, "离线预览不调用真实引擎", Array.Empty<string>(), false));
        public Task<string?> ComposeSheetAsync(string imagePath, string outputPath, IdPhotoSpec spec, IProgress<string>? progress, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
