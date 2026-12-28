using System.Windows;
using System.Windows.Media;

namespace PonExplorer;

// タブと空の画面に出すフォルダの絵。一覧の中は ShellIcons
static class Icons
{
    public static ImageSource Folder { get; } = DrawFolder();

    static ImageSource DrawFolder()
    {
        var line = new Pen(Solid("#5B4636"), 1.6) { LineJoin = PenLineJoin.Round };
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
            dc.DrawRoundedRectangle(Solid("#F5B83D"), line, new Rect(3, 5, 14, 12), 3, 3);
            dc.DrawRoundedRectangle(Solid("#FFD76B"), line, new Rect(3, 9, 26, 18), 4.5, 4.5);
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    static SolidColorBrush Solid(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
}
