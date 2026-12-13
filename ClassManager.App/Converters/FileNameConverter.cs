using System.Globalization;
using System.IO;
using System.Windows.Data;
namespace ClassManager.App.Converters;
public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    { try { return Path.GetFileName(value as string ?? string.Empty); } catch { return value; } }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
