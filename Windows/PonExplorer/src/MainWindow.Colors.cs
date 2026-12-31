using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

public enum ColorPlace { All, Panel, Box }

public partial class MainWindow
{
    double hue = Palette.DefaultHue;
    double vividness = 1;
    Color? exactColor; // 全体の色。無ければ hue と vividness から作る。旧版の設定にはこの 2 つしか無いことがある
    Color? panelColor, boxColor; // ブックマークとメインの背景、入力欄の背景。無ければ白
    ColorPlace colorPlace; // パネルで今選んでいる場所
    bool colorChanged;
    bool showingColor;

    Color CurrentColor => colorPlace switch
    {
        ColorPlace.All => Palette.Now("Soda"),
        ColorPlace.Panel => panelColor ?? Colors.White,
        _ => boxColor ?? Colors.White,
    };

    bool IsStandardColor => colorPlace switch
    {
        ColorPlace.All => exactColor is null && hue == Palette.DefaultHue && vividness == 1,
        ColorPlace.Panel => panelColor is null,
        _ => boxColor is null,
    };

    Color CubeColor => Palette.FromHsv(HueSlider.Value, ColorCube.Saturation, ColorCube.Brightness);

    void TakeColors(Settings saved)
    {
        hue = Math.Clamp(saved.Hue, 0, 360);
        vividness = Math.Clamp(saved.Vividness, 0, Palette.MaxVividness);
        exactColor = Palette.Parse(saved.Color);
        panelColor = Palette.Parse(saved.PanelColor);
        boxColor = Palette.Parse(saved.BoxColor);
        ShowColors();
    }

    void ShowColors()
    {
        Palette.Apply(hue, vividness, exactColor, boxColor);
        Palette.PaintPanel(SidebarPanel.Resources, panelColor);
        Palette.PaintPanel(MainPanel.Resources, panelColor);
        PaintTitle();
        ShowPicker();
    }

    // タイトルバーは Windows が描く。Windows 10 は色の指定に対応せず、標準の色のまま
    void PaintTitle()
    {
        if (Handle == IntPtr.Zero) return;
        const int darkMode = 20, captionColor = 35, textColor = 36, standard = -1;
        static int Ref(Color c) => c.R | c.G << 8 | c.B << 16;
        var ink = boxColor is { } back ? Palette.TitleInk(back) : Colors.Black;
        Set(darkMode, ink == Colors.White ? 1 : 0); // 最小化や閉じるの記号も白くする
        Set(captionColor, boxColor is { } color ? Ref(color) : standard);
        Set(textColor, boxColor is null ? standard : Ref(ink));

        void Set(int attribute, int value) => _ = DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));
    }

    void ShowPicker()
    {
        showingColor = true;
        // 白や黒には色相が無い。つまみが勝手に動かないよう、同じ色を指している間は触らない
        if (CubeColor != CurrentColor)
        {
            var (nextHue, saturation, brightness) = Palette.ToHsv(CurrentColor);
            if (saturation > 0) HueSlider.Value = nextHue;
            ColorCube.Show(saturation, brightness);
        }
        ColorCube.Hue = HueSlider.Value;
        ResetPlace.IsEnabled = !IsStandardColor;
        // 打っている途中の文字は書き換えない
        if (Palette.Parse(ColorBox.Text) != CurrentColor) ShowColorCode();
        showingColor = false;
    }

    void ShowColorCode()
    {
        ColorBox.Text = Palette.Code(CurrentColor);
        ColorHint.Visibility = Visibility.Collapsed;
    }

    void PickColor(Color color)
    {
        if (color == CurrentColor) return;
        colorChanged = true;
        if (colorPlace == ColorPlace.Panel) panelColor = color;
        else if (colorPlace == ColorPlace.Box) boxColor = color;
        else
        {
            exactColor = color;
            (hue, vividness) = Palette.Nearest(color);
        }
        ShowColors();
    }

    void ColorCube_Picked(object? sender, EventArgs e) => PickColor(CubeColor);

    void HueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized || showingColor) return;
        ColorCube.Hue = HueSlider.Value;
        PickColor(CubeColor);
    }

    void Place_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        colorPlace = (ColorPlace)((FrameworkElement)sender).Tag;
        ShowPicker();
        ColorHint.Visibility = Visibility.Collapsed;
    }

    void ResetPlace_Click(object sender, RoutedEventArgs e)
    {
        if (colorPlace == ColorPlace.Panel) panelColor = null;
        else if (colorPlace == ColorPlace.Box) boxColor = null;
        else (hue, vividness, exactColor) = (Palette.DefaultHue, 1, null);
        colorChanged = true;
        ShowColors();
        ColorCube.Focus(); // 押せなくなったボタンに残すと、キー操作の行き先が無くなる
    }

    // 6 桁そろった時点で映す。3 桁は 6 桁の途中かもしれないので、Enter か欄を離れるまで待つ
    void ColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (showingColor || !IsInitialized) return;
        ColorHint.Visibility = Visibility.Collapsed;
        if (ColorBox.Text.Trim().Length >= 6 && Palette.Parse(ColorBox.Text) is { } color) PickColor(color);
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
        if (Palette.Parse(ColorBox.Text) is { } color) PickColor(color);
        ShowColorCode();
    }

    // 色を動かしている間は書かず、パネルを閉じた時に 1 回だけ保存する
    void SaveColor()
    {
        if (!colorChanged) return;
        colorChanged = false;
        static string? Code(Color? color) => color is { } c ? Palette.Code(c) : null;
        UpdateSettings(s =>
        {
            (s.Hue, s.Vividness, s.Color) = (hue, vividness, Code(exactColor));
            (s.PanelColor, s.BoxColor) = (Code(panelColor), Code(boxColor));
        });
    }

    void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsPopup.IsOpen = true;

    void InfoButton_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, $"PonExplorer {AppVersion.Text}", "PonExplorer");

    // 開いている間にボタンを押した時、閉じてすぐ開き直すのを防ぐ
    void SettingsPopup_Opened(object? sender, EventArgs e)
    {
        SettingsButton.IsHitTestVisible = false;
        ShowStorage();
        ColorCube.Focus();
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

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
