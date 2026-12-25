using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

public sealed record ColorChoice(string Name, double Hue, double Vividness, Brush Sample);

public partial class MainWindow
{
    double hue = Palette.DefaultHue;
    double vividness = 1;
    bool colorChanged;
    bool showingColor;

    void ShowColor(double nextHue, double nextVividness)
    {
        hue = Math.Clamp(nextHue, 0, 360);
        vividness = Math.Clamp(nextVividness, 0, Palette.MaxVividness);
        Palette.Apply(hue, vividness);

        showingColor = true;
        PresetList.ItemsSource ??= Palette.Presets.Select(p => new ColorChoice(p.Name, p.Hue, p.Vividness, Palette.Sample(p.Hue, p.Vividness))).ToList();
        PresetList.SelectedItem = PresetList.Items.Cast<ColorChoice>().FirstOrDefault(c => c.Hue == hue && c.Vividness == vividness);
        HueSlider.Background = Palette.HueBand();
        VividnessSlider.Background = Palette.VividnessBand(hue);
        HueSlider.Value = hue;
        VividnessSlider.Value = vividness;
        showingColor = false;
    }

    void PickColor(double nextHue, double nextVividness)
    {
        if (showingColor) return;
        ShowColor(nextHue, nextVividness);
        colorChanged = true;
    }

    // つまみを動かしている間は書かず、パネルを閉じた時に 1 回だけ保存する
    void SaveColor()
    {
        if (!colorChanged) return;
        colorChanged = false;
        UpdateSettings(s => (s.Hue, s.Vividness) = (hue, vividness));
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
