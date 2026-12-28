using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PonExplorer;

// ドライブの使用量。エクスプローラーと同じで、色の付いた所が使用中、残りが空き。空きが 1 割を切ると赤くなる
public sealed class SpaceGauge : FrameworkElement
{
    const double Low = 0.1;

    public static readonly DependencyProperty UsedProperty = Register(nameof(Used), 0.0);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null);
    public static readonly DependencyProperty LowFillProperty = Register<Brush?>(nameof(LowFill), null);

    public double Used { get => (double)GetValue(UsedProperty); set => SetValue(UsedProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? LowFill { get => (Brush?)GetValue(LowFillProperty); set => SetValue(LowFillProperty, value); }

    static DependencyProperty Register<T>(string name, T start) => DependencyProperty.Register(name, typeof(T), typeof(SpaceGauge),
        new FrameworkPropertyMetadata(start, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        var all = new Rect(RenderSize);
        if (all.Width == 0 || all.Height == 0) return;
        var round = all.Height / 2;
        dc.DrawRoundedRectangle(Track, null, all, round, round);
        dc.PushClip(new RectangleGeometry(all, round, round));
        dc.DrawRectangle(1 - Used < Low ? LowFill : Fill, null, new Rect(0, 0, all.Width * Math.Clamp(Used, 0, 1), all.Height));
        dc.Pop();
    }
}

// 容量の分かるドライブだけ、ゲージの付いた形で出す
sealed class DriveTemplates(DataTemplate plain, DataTemplate drive) : DataTemplateSelector
{
    public override DataTemplate SelectTemplate(object item, DependencyObject container) => item is Entry { Total: > 0 } ? drive : plain;
}
