using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

// 色を選ぶ四角。右へ行くほど鮮やかに、下へ行くほど暗くなる。色相は外のつまみから受け取る
public sealed class ColorSquare : FrameworkElement
{
    const double Corner = 10, KeyStep = 0.02;

    static readonly Brush White = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0);
    static readonly Brush Black = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90);
    static readonly Pen Outer = new(Brushes.White, 3), Inner = new(Brushes.Black, 1.2);

    double hue;

    static ColorSquare()
    {
        foreach (var item in new Freezable[] { White, Black, Outer, Inner }) item.Freeze();
    }

    public ColorSquare()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
    }

    public event EventHandler? Picked;

    public double Saturation { get; private set; }
    public double Brightness { get; private set; } = 1;

    public double Hue
    {
        get => hue;
        set
        {
            hue = value;
            InvalidateVisual();
        }
    }

    public void Show(double saturation, double brightness)
    {
        (Saturation, Brightness) = (Math.Clamp(saturation, 0, 1), Math.Clamp(brightness, 0, 1));
        InvalidateVisual();
    }

    void Pick(double saturation, double brightness)
    {
        Show(saturation, brightness);
        Picked?.Invoke(this, EventArgs.Empty);
    }

    void PickAt(Point at) => Pick(at.X / Math.Max(1, ActualWidth), 1 - at.Y / Math.Max(1, ActualHeight));

    protected override void OnRender(DrawingContext drawing)
    {
        var area = new Rect(RenderSize);
        foreach (var brush in new[] { new SolidColorBrush(Palette.FromHsv(hue, 1, 1)), White, Black })
            drawing.DrawRoundedRectangle(brush, null, area, Corner, Corner);
        var at = new Point(Saturation * area.Width, (1 - Brightness) * area.Height);
        drawing.DrawEllipse(null, Outer, at, 8, 8);
        drawing.DrawEllipse(null, Inner, at, 9.6, 9.6);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Focus();
        CaptureMouse();
        PickAt(e.GetPosition(this));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) PickAt(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var (x, y) = e.Key switch
        {
            Key.Left => (-KeyStep, 0.0),
            Key.Right => (KeyStep, 0.0),
            Key.Up => (0.0, KeyStep),
            Key.Down => (0.0, -KeyStep),
            _ => (0.0, 0.0),
        };
        if (x == 0 && y == 0) return;
        e.Handled = true;
        Pick(Saturation + x, Brightness + y);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
