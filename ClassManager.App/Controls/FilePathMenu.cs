using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ClassManager.App.Controls;

/// <summary>为原路径输入框补充上下文操作，保留原来的浏览与选择方式。</summary>
public static class FilePathMenu
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached("Path", typeof(string), typeof(FilePathMenu), new PropertyMetadata(null, OnPathChanged));
    public static void SetPath(DependencyObject element, string? value) => element.SetValue(PathProperty, value);
    public static string? GetPath(DependencyObject element) => (string?)element.GetValue(PathProperty);

    private static void OnPathChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var menu = new ContextMenu();
        Add("打开", () => Open(GetPath(element)));
        Add("在文件夹中显示", () => Open(GetPath(element), true));
        Add("复制完整路径", () => { if (GetPath(element) is { Length: > 0 } path) { try { Clipboard.SetText(path); } catch { } } });
        menu.Opened += (_, _) => { foreach (MenuItem item in menu.Items) item.IsEnabled = !string.IsNullOrWhiteSpace(GetPath(element)); };
        element.ContextMenu = menu;
        void Add(string title, Action action) { var item = new MenuItem { Header = title }; item.Click += (_, _) => action(); menu.Items.Add(item); }
    }

    public static void Open(string? path, bool reveal = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else if (File.Exists(path))
            {
                if (reveal) { var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = true }; info.ArgumentList.Add("/select," + System.IO.Path.GetFullPath(path)); Process.Start(info); }
                else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else MessageBox.Show("文件或文件夹已被移动或删除，请重新选择。", "无法打开", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show("无法打开：" + ex.Message, "文件操作", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
