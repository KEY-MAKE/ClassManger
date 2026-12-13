using System.IO;
using System.Windows.Media.Imaging;

namespace ClassManager.App.Services;

/// <summary>回读真实图片并释放文件句柄，尺寸来自图片元数据。</summary>
public sealed record PhotoResultPreview(BitmapSource? Image, string Description)
{
    public static PhotoResultPreview Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(null, "选择生成结果查看预览");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return new(frame, $"{Path.GetFileName(path)} · {frame.PixelWidth} × {frame.PixelHeight} 像素");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
        { return new(null, "图片已丢失或暂时无法读取，请重新选择结果。"); }
    }
}
