using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace PonExplorer;

public sealed class Tab(string folder) : INotifyPropertyChanged
{
    string folder = folder;

    public string Folder
    {
        get => folder;
        set
        {
            folder = value;
            PropertyChanged?.Invoke(this, new(nameof(Folder)));
            PropertyChanged?.Invoke(this, new(nameof(Name)));
        }
    }

    public string Name => Path.GetFileName(folder) is { Length: > 0 } name ? name : folder;

    public Stack<string> Back { get; init; } = new();
    public Stack<string> Forward { get; init; } = new();
    public string? Extension { get; set; }
    public string Search { get; set; } = "";
    public SearchIndex? Index { get; set; }

    // 別のタブを見ている間の控え。Entries が null なら、まだ一度も読んでいない
    public List<Entry>? Entries { get; set; }
    public IReadOnlyCollection<string> Selection { get; set; } = [];
    public double Offset { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void DropIndex()
    {
        Index?.Dispose();
        Index = null;
    }
}

// 枚数が増えるとタブを縮め、必ず 1 段に収める
public sealed class TabPanel : Panel
{
    const double Widest = 210;
    const double CompactBelow = 84;

    public static readonly DependencyProperty IsCompactProperty =
        DependencyProperty.RegisterAttached("IsCompact", typeof(bool), typeof(TabPanel), new PropertyMetadata(false));

    public static bool GetIsCompact(DependencyObject o) => (bool)o.GetValue(IsCompactProperty);
    public static void SetIsCompact(DependencyObject o, bool value) => o.SetValue(IsCompactProperty, value);

    double TabWidth(double available) => Math.Min(Widest, available / Math.Max(1, InternalChildren.Count));

    protected override Size MeasureOverride(Size available)
    {
        var width = TabWidth(available.Width);
        var height = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            SetIsCompact(child, width < CompactBelow);
            child.Measure(new Size(width, available.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(width * InternalChildren.Count, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var width = TabWidth(final.Width);
        for (var i = 0; i < InternalChildren.Count; i++) InternalChildren[i].Arrange(new Rect(i * width, 0, width, final.Height));
        return final;
    }
}
