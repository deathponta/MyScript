using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

// 大きい順。Ctrl + ホイールはこの順に動く
public enum ViewMode { Thumbnails, Details, Compact }

// サムネイル表示と一覧表示の並び。見えているコマだけを作るので、画面外のファイルは読まれない
public sealed class TilePanel : VirtualizingPanel, IScrollInfo
{
    const double WheelStep = 120;

    Size viewport;
    double offset;
    int count;

    public double TileWidth { get; set; }
    public double TileHeight { get; set; }

    // 上から下へ並べ、横へスクロールする。false なら左から右へ並べ、縦へスクロールする
    public bool Sideways { get; set; }

    // 1 段(横へスクロールする時は 1 列)に入る数
    public int PerLine { get; private set; } = 1;
    public int PageLines => Math.Max(1, (int)(Shown / LineSize));
    public int FirstVisible => (int)Math.Ceiling(offset / LineSize) * PerLine;

    double LineSize => Sideways ? TileWidth : TileHeight;
    double Shown => Sideways ? viewport.Width : viewport.Height;
    double Extent => (count + PerLine - 1) / PerLine * LineSize;
    double Notch => Sideways ? TileWidth : WheelStep; // 横は 1 列ずつ送る

    // 縦へスクロールする時は、右端の余りを各コマに分ける
    Size TileSize(Size area) => new(Sideways ? TileWidth : area.Width / PerLine, TileHeight);

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren; // 先に触らないと ItemContainerGenerator が使えない
        IItemContainerGenerator generator = ItemContainerGenerator;
        count = ItemsControl.GetItemsOwner(this).Items.Count;
        viewport = available;
        PerLine = Math.Max(1, (int)(Sideways ? available.Height / TileHeight : available.Width / TileWidth));
        offset = Clamp(offset);
        ScrollOwner?.InvalidateScrollInfo();

        var first = (int)(offset / LineSize) * PerLine;
        var last = Math.Min(count, (int)Math.Ceiling((offset + Shown) / LineSize) * PerLine) - 1;

        for (var i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(position);
            // キー操作の起点が消えないよう、フォーカスのあるコマは残す
            if (index >= first && index <= last || children[i].IsKeyboardFocusWithin) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }

        if (first <= last)
        {
            var start = generator.GeneratorPositionFromIndex(first);
            var at = start.Offset == 0 ? start.Index : start.Index + 1;
            using (generator.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (var index = first; index <= last; index++, at++)
                {
                    var tile = (UIElement)generator.GenerateNext(out var created);
                    if (!created) continue;
                    if (at < children.Count) InsertInternalChild(at, tile);
                    else AddInternalChild(tile);
                    generator.PrepareItemContainer(tile);
                }
            }
        }
        foreach (UIElement child in children) child.Measure(TileSize(available));
        return available;
    }

    protected override Size ArrangeOverride(Size final)
    {
        IItemContainerGenerator generator = ItemContainerGenerator;
        var size = TileSize(final);
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var (line, place) = Math.DivRem(generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0)), PerLine);
            var at = Sideways ? new Point(line * size.Width - offset, place * size.Height) : new Point(place * size.Width, line * size.Height - offset);
            InternalChildren[i].Arrange(new Rect(at, size));
        }
        return final;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
    }

    // 囲まれた物の番号。area は先頭のコマの左上から数える
    public List<int> IndexesIn(Rect area)
    {
        var size = TileSize(viewport);
        var gap = Sideways ? 0 : 8; // サムネイルの間の隙間に触れただけでは選ばない
        var (from, to) = Sideways ? (area.Left, area.Right) : (area.Top, area.Bottom);
        var found = new List<int>();
        for (var i = Math.Max(0, (int)(from / LineSize)) * PerLine; i < Math.Min(count, ((int)(to / LineSize) + 1) * PerLine); i++)
        {
            var (line, place) = Math.DivRem(i, PerLine);
            var corner = Sideways ? new Point(line * size.Width, place * size.Height) : new Point(place * size.Width, line * size.Height);
            if (new Rect(corner.X + gap, corner.Y + gap, size.Width - gap * 2, size.Height - gap * 2).IntersectsWith(area)) found.Add(i);
        }
        return found;
    }

    protected override void BringIndexIntoView(int index) => Reveal(index / PerLine * LineSize, LineSize);

    void Reveal(double start, double size)
    {
        if (start < offset) MoveTo(start);
        else if (start + size > offset + Shown) MoveTo(start + size - Shown);
    }

    double Clamp(double at) => Math.Clamp(at, 0, Math.Max(0, Extent - Shown));

    void MoveTo(double at)
    {
        at = Clamp(at);
        if (at == offset) return;
        offset = at;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    // ---- IScrollInfo ----

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => Sideways ? Extent : viewport.Width;
    public double ExtentHeight => Sideways ? viewport.Height : Extent;
    public double ViewportWidth => viewport.Width;
    public double ViewportHeight => viewport.Height;
    public double HorizontalOffset => Sideways ? offset : 0;
    public double VerticalOffset => Sideways ? 0 : offset;

    public void SetVerticalOffset(double y)
    {
        if (!Sideways) MoveTo(y);
    }

    public void SetHorizontalOffset(double x)
    {
        if (Sideways) MoveTo(x);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (!IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        if (Sideways) Reveal(bounds.Left + offset, bounds.Width);
        else Reveal(bounds.Top + offset, bounds.Height);
        return bounds;
    }

    // 動く向きは 1 つだけなので、普通の縦のホイールでも横へ送れる
    public void LineUp() => MoveTo(offset - Notch);
    public void LineDown() => MoveTo(offset + Notch);
    public void PageUp() => MoveTo(offset - Shown);
    public void PageDown() => MoveTo(offset + Shown);
    public void LineLeft() => LineUp();
    public void LineRight() => LineDown();
    public void PageLeft() => PageUp();
    public void PageRight() => PageDown();
    public void MouseWheelUp() => LineUp();
    public void MouseWheelDown() => LineDown();
    public void MouseWheelLeft() => LineUp();
    public void MouseWheelRight() => LineDown();
}

// 標準のキー移動は画面外のコマへ進めないので、TilePanel の時だけ自前で動かす
public sealed class FileListView : ListView
{
    object? anchor; // Shift で範囲を選ぶ時の起点
    bool extending;

    public ScrollViewer? Scroll => FindScroll(this);

    // 切り取った物と隠しファイルの行に付ける印。中の絵まで届いて薄くなる (Theme.xaml)
    public static readonly DependencyProperty IsFaintProperty = DependencyProperty.RegisterAttached("IsFaint", typeof(bool), typeof(FileListView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsFaint(DependencyObject at) => (bool)at.GetValue(IsFaintProperty);
    public static void SetIsFaint(DependencyObject at, bool value) => at.SetValue(IsFaintProperty, value);

    static bool Faint(Entry entry) => entry.IsHidden || CutFiles.Has(entry.FullPath);

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        SetIsFaint(element, item is Entry entry && Faint(entry));
    }

    // 画面に出ている行だけを塗り直す。他の行は、出てくる時に決まる
    public void ShowCut() => ShowCut(this);

    static void ShowCut(DependencyObject at)
    {
        if (at is ListViewItem { Content: Entry entry })
        {
            SetIsFaint(at, Faint(entry));
            return;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++) ShowCut(VisualTreeHelper.GetChild(at, i));
    }

    TilePanel? Tiles => Host as TilePanel;

    Panel? Host => Scroll?.Content is ItemsPresenter presenter && VisualTreeHelper.GetChildrenCount(presenter) > 0
        ? VisualTreeHelper.GetChild(presenter, 0) as Panel : null;

    // スクロールした量。一覧表示だけは横の量になる
    public double Offset => Tiles is { Sideways: true } tiles ? tiles.HorizontalOffset : Scroll?.VerticalOffset ?? 0;

    public void ScrollTo(double offset)
    {
        if (Tiles is { Sideways: true }) Scroll?.ScrollToHorizontalOffset(offset);
        else Scroll?.ScrollToVerticalOffset(offset);
    }

    // ---- 囲んで選ぶ (SelectionBand) ----

    // 行の並ぶ範囲。見出しとスクロールバーは入らない
    public Rect Viewport => Host is { } host ? new Rect(host.TranslatePoint(new Point(), this), host.RenderSize) : new Rect(RenderSize);

    // 詳細表示の縦のスクロールは、画素ではなく行で数える
    double RowHeight => ItemContainerGenerator.ContainerFromIndex((int)(Scroll?.VerticalOffset ?? 0)) is ListViewItem { ActualHeight: > 0 } row ? row.ActualHeight : 22;

    // 先頭の物の左上が、一覧の左上からどれだけ離れているか
    public Vector Scrolled
    {
        get
        {
            var scrolled = Tiles is { } tiles ? new Vector(tiles.HorizontalOffset, tiles.VerticalOffset)
                : new Vector(Scroll?.HorizontalOffset ?? 0, (Scroll?.VerticalOffset ?? 0) * RowHeight);
            return scrolled - (Vector)Viewport.TopLeft;
        }
    }

    public List<int> IndexesIn(Rect area)
    {
        if (Tiles is { } tiles) return tiles.IndexesIn(area);
        var first = Math.Max(0, (int)(area.Top / RowHeight));
        var last = Math.Min(Items.Count - 1, (int)(area.Bottom / RowHeight));
        return first > last ? [] : [.. Enumerable.Range(first, last - first + 1)];
    }

    public void Pick(IReadOnlyList<int> indexes) => SetSelectedItems(indexes.Select(i => Items[i]).ToList());
    public void Pick(Func<Entry, bool> wanted) => SetSelectedItems(Items.Cast<Entry>().Where(wanted).ToList());

    // 端の外まで引っ張られている間、離れているほど速く送る
    public void ScrollToward(Point at)
    {
        var view = Viewport;
        var sideways = Tiles is { Sideways: true };
        var (place, low, high) = sideways ? (at.X, view.Left, view.Right) : (at.Y, view.Top, view.Bottom);
        var over = place < low ? place - low : place > high ? place - high : 0;
        if (over == 0) return;
        ScrollTo(Offset + (Tiles is null ? Math.Sign(over) * Math.Ceiling(Math.Abs(over) / 40) : over / 2 + Math.Sign(over) * 8));
        UpdateLayout();
    }

    public object? TopItem
    {
        get
        {
            var index = Tiles?.FirstVisible ?? (int)(Scroll?.VerticalOffset ?? 0);
            return index < Items.Count ? Items[index] : null;
        }
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && !extending && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) anchor = e.AddedItems[0];
        base.OnSelectionChanged(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Tiles is { } tiles && Items.Count > 0 && Step(e.Key, tiles) is { } step)
        {
            e.Handled = true;
            MoveBy(step, Keyboard.Modifiers);
        }
        else base.OnKeyDown(e);
    }

    static int? Step(Key key, TilePanel tiles) => key switch
    {
        Key.Left => tiles.Sideways ? -tiles.PerLine : -1,
        Key.Right => tiles.Sideways ? tiles.PerLine : 1,
        Key.Up => tiles.Sideways ? -1 : -tiles.PerLine,
        Key.Down => tiles.Sideways ? 1 : tiles.PerLine,
        Key.PageUp => -tiles.PerLine * tiles.PageLines,
        Key.PageDown => tiles.PerLine * tiles.PageLines,
        Key.Home => int.MinValue,
        Key.End => int.MaxValue,
        _ => null,
    };

    void MoveBy(int step, ModifierKeys modifiers)
    {
        var from = FocusManager.GetFocusedElement(FocusManager.GetFocusScope(this)) is ListViewItem focused
            ? ItemContainerGenerator.IndexFromContainer(focused) : -1;
        if (from < 0) from = SelectedIndex;
        var to = from < 0 ? 0 : (int)Math.Clamp((long)from + step, 0, Items.Count - 1);
        // 一番上の段で ↑(一覧表示では左端の列で ←)を押しても、先頭へは飛ばさない
        if (step == -(Tiles?.PerLine ?? 1) && step != -1 && from + step < 0) to = Math.Max(from, 0);

        ScrollIntoView(Items[to]);
        UpdateLayout();
        if (ItemContainerGenerator.ContainerFromIndex(to) is not ListViewItem tile) return;
        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            var start = anchor is null ? -1 : Items.IndexOf(anchor);
            if (start < 0) start = Math.Max(from, 0);
            anchor = Items[start];
            extending = true;
            SetSelectedItems(Enumerable.Range(Math.Min(start, to), Math.Abs(start - to) + 1).Select(i => Items[i]).ToList());
            extending = false;
        }
        else if (!modifiers.HasFlag(ModifierKeys.Control))
        {
            SelectedItem = Items[to];
            AnchorItem = Items[to]; // 続けて Shift+クリックした時の起点を揃える
        }
        tile.Focus();
    }

    static ScrollViewer? FindScroll(DependencyObject at)
    {
        if (at is ScrollViewer found) return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
            if (FindScroll(VisualTreeHelper.GetChild(at, i)) is { } inner) return inner;
        return null;
    }
}
