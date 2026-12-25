using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace PonExplorer;

static class Icons
{
    static readonly Brush Ink = Solid("#5B4636");
    static readonly Dictionary<string, ImageSource> Files = [];

    public static ImageSource Folder { get; } = DrawFolder();
    public static ImageSource Drive { get; } = DrawDrive();

    static readonly (string Color, string[] Extensions)[] Groups =
    [
        ("#FF9BB0", [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".psd", ".ico", ".tga", ".tif", ".tiff", ".avif", ".exr", ".hdr"]),
        ("#FFB26B", [".mp4", ".mov", ".webm", ".avi", ".mkv", ".aep", ".prproj"]),
        ("#8CCBF2", [".mp3", ".wav", ".ogg", ".flac", ".m4a", ".aac"]),
        ("#7FD3AE", [".glb", ".gltf", ".fbx", ".obj", ".blend", ".stl", ".vrm", ".usdz"]),
        ("#F2CF55", [".zip", ".7z", ".rar", ".gz", ".tar", ".unitypackage"]),
        ("#A9B8F0", [".cs", ".py", ".js", ".ts", ".html", ".css", ".json", ".xml", ".ps1", ".sh", ".bat", ".cpp", ".h", ".yml", ".yaml", ".xaml"]),
    ];

    // 一覧はUIスレッドだけで描くので、排他は要らない
    public static ImageSource ForExtension(string extension)
    {
        if (Files.TryGetValue(extension, out var icon)) return icon;
        var color = Groups.FirstOrDefault(g => g.Extensions.Contains(extension)).Color ?? "#C9D6D0";
        return Files[extension] = DrawFile(Solid(color), extension.TrimStart('.').ToUpperInvariant());
    }

    static ImageSource DrawFolder() => Draw(dc =>
    {
        var line = Line(Ink, 1.6);
        dc.DrawRoundedRectangle(Solid("#F5B83D"), line, new Rect(3, 5, 14, 12), 3, 3);
        dc.DrawRoundedRectangle(Solid("#FFD76B"), line, new Rect(3, 9, 26, 18), 4.5, 4.5);
        dc.DrawEllipse(Ink, null, new Point(11.5, 17), 1.4, 1.7);
        dc.DrawEllipse(Ink, null, new Point(20.5, 17), 1.4, 1.7);
        dc.DrawGeometry(null, Line(Ink, 1.3), Geometry.Parse("M14,19.2 Q16,21.6 18,19.2"));
        dc.DrawEllipse(Solid("#FF9B8A"), null, new Point(8, 20.5), 1.9, 1.2);
        dc.DrawEllipse(Solid("#FF9B8A"), null, new Point(24, 20.5), 1.9, 1.2);
    });

    static ImageSource DrawDrive() => Draw(dc =>
    {
        dc.DrawRoundedRectangle(Solid("#BFE6D6"), Line(Ink, 1.6), new Rect(3, 8, 26, 16), 5, 5);
        dc.DrawLine(Line(Ink, 1.4), new Point(8, 18.5), new Point(17, 18.5));
        dc.DrawEllipse(Solid("#E8506E"), null, new Point(23.5, 18.5), 1.9, 1.9);
    });

    static ImageSource DrawFile(Brush color, string label) => Draw(dc =>
    {
        var line = Line(Ink, 1.5);
        dc.DrawGeometry(Brushes.White, line, Geometry.Parse("M9,3 H19 L26,10 V26 Q26,29 23,29 H9 Q6,29 6,26 V6 Q6,3 9,3 Z"));
        dc.DrawGeometry(color, line, Geometry.Parse("M19,3 V8 Q19,10 21,10 H26 Z"));
        dc.DrawRoundedRectangle(color, null, new Rect(3, 15, 26, 10.5), 3.5, 3.5);
        if (label.Length is 0 or > 5) return;
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            label.Length > 4 ? 6.6 : 8, Ink, 1);
        dc.DrawText(text, new Point(16 - text.Width / 2, 20.2 - text.Height / 2));
    });

    static ImageSource Draw(Action<DrawingContext> paint)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
            paint(dc);
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    static Pen Line(Brush brush, double width)
    {
        var pen = new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    static Brush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
