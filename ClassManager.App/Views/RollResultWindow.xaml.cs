using System.Windows.Input;
using Wpf.Ui.Controls;
namespace ClassManager.App.Views;
public partial class RollResultWindow : FluentWindow
{
    public RollResultWindow() { InitializeComponent(); PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } }; }
}
