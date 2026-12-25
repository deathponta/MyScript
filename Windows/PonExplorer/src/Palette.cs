using System.Windows;
using System.Windows.Media;

namespace PonExplorer;

// UI の色は、Theme.xaml の配色から色合いと鮮やかさだけをずらして作る。
// 見た目の明るさは元の色に揃えるので、どの色を選んでも文字の読みやすさは変わらない
static class Palette
{
    public const double DefaultHue = 156;
    public const double MaxVividness = 1.8;

    static readonly string[] Keys = ["Soda", "SodaShade", "SodaPale", "SodaDeep", "Ink", "InkSoft"];
    static readonly Dictionary<string, Color> Originals = [];

    public static readonly (string Name, double Hue, double Vividness)[] Presets =
    [
        ("クリームソーダ", DefaultHue, 1),
        ("ラムネ", 200, 1.3),
        ("ブルーハワイ", 222, 1.3),
        ("ぶどう", 268, 1.2),
        ("いちごミルク", 342, 1.4),
        ("みかん", 26, 1.6),
        ("レモン", 50, 1.6),
        ("バニラ", 40, 0.35),
    ];

    public static void Apply(double hue, double vividness)
    {
        var resources = Application.Current.Resources;
        foreach (var key in Keys)
        {
            if (!Originals.ContainsKey(key)) Originals[key] = ((SolidColorBrush)resources[key]).Color;
            resources[key] = Frozen(new SolidColorBrush(Shift(Originals[key], hue, vividness)));
        }
    }

    public static Brush Sample(double hue, double vividness) => Frozen(new SolidColorBrush(SampleColor(hue, vividness)));

    public static Brush HueBand() => Band(i => SampleColor(i * 360, 1.3));

    public static Brush VividnessBand(double hue) => Band(i => SampleColor(hue, i * MaxVividness));

    static Color SampleColor(double hue, double vividness) => Shift(Originals["SodaShade"], hue, vividness);

    static Brush Band(Func<double, Color> at)
    {
        const int steps = 18;
        var stops = Enumerable.Range(0, steps + 1).Select(i => new GradientStop(at((double)i / steps), (double)i / steps));
        return Frozen(new LinearGradientBrush(new GradientStopCollection(stops), 0));
    }

    static T Frozen<T>(T brush) where T : Brush
    {
        brush.Freeze();
        return brush;
    }

    static Color Shift(Color original, double hue, double vividness)
    {
        if (hue == DefaultHue && vividness == 1) return original;
        var (h, s) = HueAndSaturation(original);
        h = (h + hue - DefaultHue + 360) % 360;
        s = Math.Min(1, s * vividness);
        var target = Luminance(original);
        double low = 0, high = 1;
        for (var i = 0; i < 12; i++)
        {
            var middle = (low + high) / 2;
            if (Luminance(FromHsl(h, s, middle)) < target) low = middle;
            else high = middle;
        }
        return FromHsl(h, s, high);
    }

    static (double Hue, double Saturation) HueAndSaturation(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var range = max - min;
        if (range == 0) return (0, 0);
        var hue = max == r ? (g - b) / range : max == g ? 2 + (b - r) / range : 4 + (r - g) / range;
        return ((hue * 60 + 360) % 360, range / (1 - Math.Abs(max + min - 1)));
    }

    static Color FromHsl(double hue, double saturation, double lightness)
    {
        byte Channel(double n)
        {
            var k = (n + hue / 30) % 12;
            var value = lightness - saturation * Math.Min(lightness, 1 - lightness) * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
            return (byte)Math.Round(value * 255);
        }
        return Color.FromRgb(Channel(0), Channel(8), Channel(4));
    }

    static double Luminance(Color c)
    {
        static double Linear(byte v) => v <= 10 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }
}
