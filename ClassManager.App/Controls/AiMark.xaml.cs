using System.Windows.Controls;
namespace ClassManager.App.Controls;
public partial class AiMark : UserControl
{
    public static System.Windows.Media.Geometry MarkGeometry { get; } = CreateGeometry();
    private static System.Windows.Media.Geometry CreateGeometry()
    {
        var shape = System.Windows.Media.Geometry.Parse("F1 M16,2 C7,2 7,11 16,18 C25,11 25,2 16,2 Z M16,5 C20,5 21,10 16,14 C11,10 12,5 16,5 Z M30,16 C30,7 21,7 14,16 C21,25 30,25 30,16 Z M27,16 C27,20 22,21 18,16 C22,11 27,12 27,16 Z M16,30 C25,30 25,21 16,14 C7,21 7,30 16,30 Z M16,27 C12,27 11,22 16,18 C21,22 20,27 16,27 Z M2,16 C2,25 11,25 18,16 C11,7 2,7 2,16 Z M5,16 C5,12 10,11 14,16 C10,21 5,20 5,16 Z");
        shape.Freeze();
        return shape;
    }

    public AiMark() => InitializeComponent();
}
