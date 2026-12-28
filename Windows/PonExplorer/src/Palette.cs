using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace PonExplorer;

// UI の色は、Theme.xaml の配色から色合いと鮮やかさだけをずらして作る。
// 見た目の明るさは元の色に揃えるので、どの色を選んでも文字の読みやすさは変わらない。
// カラーコードで決めた時だけは、背景をその色そのものにし、上に載る文字の色を背景に合わせて選ぶ
static class Palette
{
    public const double DefaultHue = 156;
    public const double MaxVividness = 1.8;

    static readonly string[] Keys = ["Soda", "SodaShade", "SodaPale", "SodaDeep", "Ink", "InkSoft", "Tint", "OnSoda", "SodaEdge"];
    static readonly string[] Fixed = ["TabHover", "PanelEdge"];
    static readonly Dictionary<string, Color> Originals = [];

    public static void Apply(double hue, double vividness, Color? background, Color? box)
    {
        var resources = Application.Current.Resources;
        if (Originals.Count == 0)
            foreach (var key in Keys.Concat(Fixed)) Originals[key] = ((SolidColorBrush)resources[key]).Color;
        var colors = Keys.ToDictionary(key => key, key => Shift(Originals[key], hue, vividness));
        foreach (var key in Fixed) colors[key] = Originals[key];
        if (background is { } exact) Fit(colors, exact);
        colors["HeaderMark"] = Mark(colors["SodaShade"], colors["OnSoda"]);
        (colors["PanelInk"], colors["PanelInkSoft"]) = (colors["Ink"], colors["InkSoft"]);
        (colors["PanelHover"], colors["PanelArrow"]) = (colors["SodaPale"], colors["SodaDeep"]);
        (colors["PanelThumb"], colors["PanelThumbHover"]) = (colors["Tint"], colors["SodaDeep"]);
        PaintBox(colors, box ?? Colors.White);
        foreach (var (key, color) in colors) resources[key] = Frozen(new SolidColorBrush(color));
    }

    static void PaintBox(Dictionary<string, Color> colors, Color back)
    {
        (colors["BoxBack"], colors["BoxInk"], colors["BoxInkSoft"]) = (back, colors["Ink"], colors["InkSoft"]);
        (colors["BoxEdge"], colors["BoxArrow"]) = (colors["SodaDeep"], colors["SodaDeep"]);
        (colors["BoxHover"], colors["BoxMark"]) = (colors["Tint"], Now("Cherry"));
        if (back == Colors.White) return;

        var ink = Readable(colors["Ink"], back);
        colors["BoxInk"] = ink;
        if (Contrast(colors["InkSoft"], back) < ReadableContrast) colors["BoxInkSoft"] = ink;
        if (Contrast(colors["SodaDeep"], back) < 1.5) colors["BoxEdge"] = Fade(ink, 0x80);
        colors["BoxArrow"] = colors["BoxInkSoft"];
        colors["BoxHover"] = Hover(back, ink);
        if (Contrast(Now("Cherry"), back) < 2.5) colors["BoxMark"] = ink; // 星は線が細いので、はっきり見える差が要る
    }

    // タイトルバーの文字
    public static Color TitleInk(Color back) => Readable(Now("Ink"), back);

    // 1 つの欄の中だけに効く色を入れる。白なら何も置き換えず、一覧は Windows のエクスプローラーと同じ色のまま
    public static void PaintPanel(ResourceDictionary panel, Color? background)
    {
        panel.Clear();
        if (background is not { } back || back == Colors.White) return;

        var ink = Readable(Now("Ink"), back);
        var soft = Contrast(Now("InkSoft"), back) >= ReadableContrast ? Now("InkSoft") : ink;
        var list = Readable(Colors.Black, back);
        var dark = list == Colors.White;
        var selected = Apart(back, dark ? DarkSelected : LightSelected);
        var idle = Apart(back, dark ? DarkIdle : LightIdle);
        var gray = dark ? Rgb(0xC8C8C8) : Rgb(0x6D6D6D);
        if (Contrast(gray, back) < ReadableContrast || Contrast(gray, selected) < 3.5 || Contrast(gray, idle) < 3.5) gray = list;

        Dictionary<string, Color> colors = new()
        {
            ["PanelBack"] = back,
            ["PanelInk"] = ink,
            ["PanelInkSoft"] = soft,
            ["PanelHover"] = Hover(back, ink),
            ["PanelArrow"] = soft,
            ["PanelThumb"] = Fade(ink, 0x55),
            ["PanelThumbHover"] = Fade(ink, 0x99),
            ["PanelMark"] = Mark(back, ink),
            ["PanelPickEdge"] = Distance(back, Now("CherryPale")) < Visible ? Now("Cherry") : Colors.Transparent,
            ["PanelEdge"] = Distance(back, Now("Soda")) < Visible ? Fade(ink, 0x40) : Colors.Transparent,
            ["ListInk"] = list,
            ["ListInkSoft"] = gray,
            ["ListHover"] = Hover(back, list),
            ["ListSelected"] = selected,
            ["ListIdle"] = idle,
            ["ListEdge"] = dark ? Rgb(0x66B2FF) : Rgb(0x0078D7),
            ["ListLine"] = Fade(list, 0x33),
        };
        foreach (var (key, color) in colors) panel[key] = Frozen(new SolidColorBrush(color));
    }

    const double ReadableContrast = 4.5;
    const double Visible = 40; // 隣り合う 2 つの色を見分けられる差

    // 選択中の行の色。前から順に、背景と見分けが付く物を使う
    static readonly Color[] LightSelected = [Rgb(0xCCE8FF), Rgb(0x99D1FF), Rgb(0x66B7FF)];
    static readonly Color[] LightIdle = [Rgb(0xD9D9D9), Rgb(0xBDBDBD), Rgb(0xA0A0A0)];
    static readonly Color[] DarkSelected = [Rgb(0x0B5394), Rgb(0x083A66), Rgb(0x3D2C8D)];
    static readonly Color[] DarkIdle = [Rgb(0x505050), Rgb(0x2A2A2A), Rgb(0x000000)];

    static Color Rgb(int value) => Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);

    static Color Apart(Color background, Color[] choices)
    {
        foreach (var choice in choices)
            if (Distance(background, choice) >= Visible) return choice;
        return choices.MaxBy(choice => Distance(background, choice));
    }

    static Color Mark(Color background, Color text) => Contrast(Now("Cherry"), background) < 1.5 ? text : Now("Cherry");

    // ポインターを載せた所に重ねる色。文字が読みにくくならない向きへずらす
    static Color Hover(Color background, Color text)
    {
        var light = Luminance(background);
        if (Luminance(text) > 0.5) return Fade(light < 0.05 ? Colors.White : Colors.Black, 0x33);
        return light > 0.6 ? Fade(Colors.Black, 0x14) : Fade(Colors.White, 0x40);
    }

    static Color Fade(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    static Color Readable(Color preferred, Color background) =>
        Contrast(preferred, background) >= ReadableContrast ? preferred
        : Contrast(Colors.Black, background) > Contrast(Colors.White, background) ? Colors.Black : Colors.White;

    static double Distance(Color a, Color b) => Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));

    // 指定された色を背景に敷き、その上に載る物だけを見える色に直す。白い欄の中の色はそのまま
    static void Fit(Dictionary<string, Color> colors, Color background)
    {
        var light = Luminance(background);
        var text = Readable(colors["Ink"], background);

        var (h, s) = HueAndSaturation(background);
        var shade = WithLuminance(h, s, light < 0.02 ? light + 0.02 : light * 0.77);
        if (Contrast(text, shade) < ReadableContrast) shade = WithLuminance(h, s, light + (1 - light) * 0.15);
        if (text != Colors.Black && text != Colors.White && Contrast(text, shade) < ReadableContrast) text = Colors.Black;

        colors["Soda"] = background;
        colors["SodaShade"] = shade;
        colors["OnSoda"] = text;
        if (Contrast(colors["SodaEdge"], background) < 1.5) colors["SodaEdge"] = text;
        colors["TabHover"] = Hover(shade, text);
        if (Contrast(background, Colors.White) < 1.15) colors["PanelEdge"] = colors["Tint"];
    }

    // 枠線などを背景に揃えるための、色合いと鮮やかさ
    public static (double Hue, double Vividness) Nearest(Color color)
    {
        var original = Originals["Soda"];
        var (hue, saturation) = HueAndSaturation(color);
        var (baseHue, baseSaturation) = HueAndSaturation(original);
        // 白や黒に近い色は、わずかな色の差でも彩度の計算値が跳ね上がる
        var vividness = Math.Min(saturation / baseSaturation, Range(color) / Range(original));
        return ((hue - baseHue + DefaultHue + 360) % 360, Math.Min(vividness, MaxVividness));
    }

    public static Color Now(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    public static string Code(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    // #RRGGBB と #RGB。# は無くてもよく、全角で打たれても読む
    public static Color? Parse(string? text)
    {
        var digits = (text ?? "").Normalize(NormalizationForm.FormKC).Trim();
        if (digits.StartsWith('#')) digits = digits[1..];
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => $"{c}{c}"));
        if (digits.Length != 6 || !digits.All(char.IsAsciiHexDigit)) return null;
        return Rgb(int.Parse(digits, NumberStyles.HexNumber));
    }

    public static Brush HueBand { get; } = Frozen(new LinearGradientBrush(
        new GradientStopCollection(Enumerable.Range(0, 7).Select(i => new GradientStop(FromHsv(i * 60, 1, 1), i / 6.0))), 0));

    public static (double Hue, double Saturation, double Brightness) ToHsv(Color c)
    {
        var max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;
        return (HueAndSaturation(c).Hue, max == 0 ? 0 : Range(c) / max, max);
    }

    public static Color FromHsv(double hue, double saturation, double brightness)
    {
        byte Channel(double n)
        {
            var k = (n + hue / 60) % 6;
            return (byte)Math.Round(255 * brightness * (1 - saturation * Math.Clamp(Math.Min(k, 4 - k), 0, 1)));
        }
        return Color.FromRgb(Channel(5), Channel(3), Channel(1));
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
        return WithLuminance(h, Math.Min(1, s * vividness), Luminance(original));
    }

    static Color WithLuminance(double h, double s, double target)
    {
        double low = 0, high = 1;
        for (var i = 0; i < 12; i++)
        {
            var middle = (low + high) / 2;
            if (Luminance(FromHsl(h, s, middle)) < target) low = middle;
            else high = middle;
        }
        return FromHsl(h, s, high);
    }

    static double Range(Color c) => (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / 255.0;

    static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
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
