using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

public enum ColorPlace { All, Header, Sidebar, Main }

public sealed record ColorChoice(string Name, double Hue, double Vividness, Color Color, Brush Sample);

public partial class MainWindow
{
    double hue = Palette.DefaultHue;
    double vividness = 1;
    Color? exactColor; // カラーコードで決めた色。見本かつまみを使うと外れる
    Color? headerColor, sidebarColor, mainColor; // 場所ごとに決めた色。無ければタブバーは全体に合わせ、残り 2 つは白
    ColorPlace colorPlace; // パネルで今選んでいる場所
    double placeHue, placeVividness; // その場所の、つまみの位置
    ColorPlace? presetsFor;
    bool colorChanged;
    bool showingColor;

    Color? OwnColor
    {
        get => colorPlace switch
        {
            ColorPlace.Header => headerColor,
            ColorPlace.Sidebar => sidebarColor,
            ColorPlace.Main => mainColor,
            _ => exactColor,
        };
        set
        {
            if (colorPlace == ColorPlace.Header) headerColor = value;
            else if (colorPlace == ColorPlace.Sidebar) sidebarColor = value;
            else if (colorPlace == ColorPlace.Main) mainColor = value;
            else exactColor = value;
        }
    }

    Color CurrentColor => colorPlace switch
    {
        ColorPlace.All => Palette.Now("Soda"),
        ColorPlace.Header => Palette.Now("SodaShade"),
        _ => OwnColor ?? Colors.White,
    };

    void TakeColors(Settings saved)
    {
        var next = (saved.Hue, saved.Vividness, Palette.Parse(saved.Color),
            Palette.Parse(saved.HeaderColor), Palette.Parse(saved.SidebarColor), Palette.Parse(saved.MainColor));
        if (presetsFor is not null && next == (hue, vividness, exactColor, headerColor, sidebarColor, mainColor)) return;
        (_, _, _, headerColor, sidebarColor, mainColor) = next;
        ShowColor(next.Item1, next.Item2, next.Item3);
    }

    void ShowColor(double nextHue, double nextVividness, Color? exact = null)
    {
        exactColor = exact;
        hue = Math.Clamp(nextHue, 0, 360);
        vividness = Math.Clamp(nextVividness, 0, Palette.MaxVividness);
        PaintColors();
        FindSliders();
        ShowPicker();
    }

    void PaintColors()
    {
        Palette.Apply(hue, vividness, exactColor, headerColor);
        Palette.PaintPanel(SidebarPanel.Resources, sidebarColor);
        Palette.PaintPanel(MainPanel.Resources, mainColor);
    }

    // まだ色を決めていない場所は、全体のつまみと同じ所から始める
    void FindSliders() => (placeHue, placeVividness) =
        colorPlace != ColorPlace.All && OwnColor is { } own ? Palette.Nearest(own, colorPlace) : (hue, vividness);

    void ShowPicker()
    {
        showingColor = true;
        if (presetsFor != colorPlace)
        {
            presetsFor = colorPlace;
            PresetList.ItemsSource = Palette.Presets.Select(p =>
            {
                var color = Palette.SampleColor(colorPlace, p.Hue, p.Vividness);
                return new ColorChoice(p.Name, p.Hue, p.Vividness, color, Palette.Sample(color));
            }).ToList();
        }
        PresetList.SelectedItem = PresetList.Items.Cast<ColorChoice>().FirstOrDefault(c =>
            colorPlace == ColorPlace.All ? exactColor is null && c.Hue == hue && c.Vividness == vividness : c.Color == OwnColor);
        HueSlider.Background = Palette.HueBand(colorPlace);
        VividnessSlider.Background = Palette.VividnessBand(colorPlace, placeHue);
        HueSlider.Value = placeHue;
        VividnessSlider.Value = placeVividness;
        ResetPlace.Visibility = colorPlace == ColorPlace.All ? Visibility.Collapsed : Visibility.Visible;
        ResetPlace.IsEnabled = OwnColor is not null;
        // 打っている途中の文字は書き換えない
        if (Palette.Parse(ColorBox.Text) != CurrentColor) ShowColorCode();
        showingColor = false;
    }

    void PickColor(double nextHue, double nextVividness)
    {
        if (showingColor) return;
        colorChanged = true;
        if (colorPlace == ColorPlace.All)
        {
            ShowColor(nextHue, nextVividness);
            return;
        }
        (placeHue, placeVividness) = (nextHue, nextVividness);
        OwnColor = Palette.SampleColor(colorPlace, nextHue, nextVividness);
        PaintColors();
        ShowPicker();
    }

    void ShowColorCode()
    {
        ColorBox.Text = Palette.Code(CurrentColor);
        ColorHint.Visibility = Visibility.Collapsed;
    }

    void PickExact(Color color)
    {
        if (color == CurrentColor) return;
        colorChanged = true;
        if (colorPlace == ColorPlace.All)
        {
            var (nearHue, nearVividness) = Palette.Nearest(color, colorPlace);
            ShowColor(nearHue, nearVividness, color);
            return;
        }
        OwnColor = color;
        PaintColors();
        FindSliders();
        ShowPicker();
    }

    void Place_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        colorPlace = (ColorPlace)((FrameworkElement)sender).Tag;
        FindSliders();
        ShowPicker();
        ColorHint.Visibility = Visibility.Collapsed;
    }

    void ResetPlace_Click(object sender, RoutedEventArgs e)
    {
        OwnColor = null;
        colorChanged = true;
        PaintColors();
        FindSliders();
        ShowPicker();
        PresetList.Focus(); // 押せなくなったボタンに残すと、キー操作の行き先が無くなる
    }

    // 6 桁そろった時点で映す。3 桁は 6 桁の途中かもしれないので、Enter か欄を離れるまで待つ
    void ColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (showingColor || !IsInitialized) return;
        ColorHint.Visibility = Visibility.Collapsed;
        if (ColorBox.Text.Trim().Length >= 6 && Palette.Parse(ColorBox.Text) is { } color) PickExact(color);
    }

    void ColorBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (Palette.Parse(ColorBox.Text) is null)
        {
            ColorHint.Visibility = Visibility.Visible;
            return;
        }
        CommitColorCode();
        ColorBox.SelectAll();
    }

    void ColorBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitColorCode();

    // 読めない文字は捨てて、今の色に戻す
    void CommitColorCode()
    {
        if (Palette.Parse(ColorBox.Text) is { } color) PickExact(color);
        ShowColorCode();
    }

    // つまみを動かしている間は書かず、パネルを閉じた時に 1 回だけ保存する
    void SaveColor()
    {
        if (!colorChanged) return;
        colorChanged = false;
        static string? Code(Color? color) => color is { } c ? Palette.Code(c) : null;
        UpdateSettings(s =>
        {
            (s.Hue, s.Vividness, s.Color) = (hue, vividness, Code(exactColor));
            (s.HeaderColor, s.SidebarColor, s.MainColor) = (Code(headerColor), Code(sidebarColor), Code(mainColor));
        });
    }

    void PresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PresetList.SelectedItem is ColorChoice choice) PickColor(choice.Hue, choice.Vividness);
    }

    void ColorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsInitialized) PickColor(HueSlider.Value, VividnessSlider.Value);
    }

    void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsPopup.IsOpen = true;

    // 開いている間にボタンを押した時、閉じてすぐ開き直すのを防ぐ
    void SettingsPopup_Opened(object? sender, EventArgs e)
    {
        SettingsButton.IsHitTestVisible = false;
        PresetList.Focus();
    }

    void SettingsPopup_Closed(object? sender, EventArgs e)
    {
        SettingsButton.IsHitTestVisible = true;
        CommitColorCode();
        SaveColor();
    }

    void SettingsPanel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        SettingsPopup.IsOpen = false;
        SettingsButton.Focus();
    }
}
