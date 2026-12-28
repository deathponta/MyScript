using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PonExplorer;

// 何も無い所からドラッグして、囲んだ物をまとめて選ぶ。色と動きは標準のエクスプローラーに合わせる。
// 一覧自身にマウスを捕まえさせると、ListBox 固有のドラッグ選択と自動スクロールが動くので、上に重ねたこの部品で受ける
public sealed class SelectionBand : FrameworkElement
{
    static readonly Brush Fill = Frozen(Color.FromArgb(0x40, 0x00, 0x78, 0xD7));
    static readonly Pen Edge = FrozenPen(Color.FromRgb(0x00, 0x78, 0xD7));

    readonly DispatcherTimer scroller = new() { Interval = TimeSpan.FromMilliseconds(40) };
    FileListView list = null!;
    HashSet<string> before = [];
    ModifierKeys modifiers;
    Point start; // スクロールしても動かないよう、一覧の先頭から数えた位置
    Point pointer;
    IReadOnlyList<int> covered = [];

    public SelectionBand() => scroller.Tick += (_, _) =>
    {
        list.ScrollToward(pointer);
        Update();
    };

    public bool IsActive { get; private set; }

    // before は、押す前に選ばれていた物。from は一覧の左上から見た、押した位置
    public void Begin(FileListView over, Point from, HashSet<string> selected, ModifierKeys keys)
    {
        (list, before, modifiers) = (over, selected, keys);
        (start, pointer, covered) = (from + list.Scrolled, from, []);
        IsActive = CaptureMouse();
        if (!IsActive) return;
        Pick();
        scroller.Start();
    }

    // 選び直す前に戻す
    public void Cancel()
    {
        if (!IsActive) return;
        list.Pick(entry => before.Contains(entry.FullPath));
        ReleaseMouseCapture();
    }

    public void MoveTo(Point at)
    {
        pointer = at;
        Update();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsActive) MoveTo(e.GetPosition(list));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        IsActive = false;
        scroller.Stop();
        InvalidateVisual();
        list.Focus();
    }

    // 一覧の外へ出た分は、端で止める
    Rect Area
    {
        get
        {
            var view = list.Viewport;
            var end = new Point(Math.Clamp(pointer.X, view.Left, view.Right), Math.Clamp(pointer.Y, view.Top, view.Bottom));
            return new Rect(start, end + list.Scrolled);
        }
    }

    void Update()
    {
        InvalidateVisual();
        var now = list.IndexesIn(Area);
        if (now.SequenceEqual(covered)) return;
        covered = now;
        Pick();
    }

    // Ctrl なら囲んだ物の選択を反転し、Shift なら足す
    void Pick()
    {
        if (modifiers == ModifierKeys.None)
        {
            list.Pick(covered);
            return;
        }
        var inside = covered.Select(i => list.Items[i]).ToHashSet();
        var flip = modifiers.HasFlag(ModifierKeys.Control);
        list.Pick(entry => inside.Contains(entry) ? !flip || !before.Contains(entry.FullPath) : before.Contains(entry.FullPath));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!IsActive) return;
        var area = Area;
        area.Offset(-list.Scrolled);
        area.Intersect(list.Viewport);
        if (area.IsEmpty) return;
        area.Offset(list.TranslatePoint(new Point(), this) - new Point());
        dc.DrawRectangle(Fill, Edge, area);
    }

    static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    static Pen FrozenPen(Color color)
    {
        var pen = new Pen(Frozen(color), 1);
        pen.Freeze();
        return pen;
    }
}
