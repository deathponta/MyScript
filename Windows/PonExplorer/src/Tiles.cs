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
    public int Columns { get; private set; } = 1;
    public int PageRows => Math.Max(1, (int)(viewport.Height / TileHeight));
    public int FirstVisible => (int)Math.Ceiling(offset / TileHeight) * Columns;

    double Extent => (count + Columns - 1) / Columns * TileHeight;

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren; // 先に触らないと ItemContainerGenerator が使えない
        IItemContainerGenerator generator = ItemContainerGenerator;
        count = ItemsControl.GetItemsOwner(this).Items.Count;
        viewport = available;
        Columns = Math.Max(1, (int)(available.Width / TileWidth));
        offset = Clamp(offset);
        ScrollOwner?.InvalidateScrollInfo();

        var first = (int)(offset / TileHeight) * Columns;
        var last = Math.Min(count, (int)Math.Ceiling((offset + available.Height) / TileHeight) * Columns) - 1;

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
        foreach (UIElement child in children) child.Measure(new Size(available.Width / Columns, TileHeight));
        return available;
    }

    protected override Size ArrangeOverride(Size final)
    {
        IItemContainerGenerator generator = ItemContainerGenerator;
        var width = final.Width / Columns;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(new Rect(index % Columns * width, index / Columns * TileHeight - offset, width, TileHeight));
        }
        return final;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
    }

    protected override void BringIndexIntoView(int index) => Reveal(index / Columns * TileHeight, TileHeight);

    void Reveal(double top, double height)
    {
        if (top < offset) SetVerticalOffset(top);
        else if (top + height > offset + viewport.Height) SetVerticalOffset(top + height - viewport.Height);
    }

    double Clamp(double y) => Math.Clamp(y, 0, Math.Max(0, Extent - viewport.Height));

    // ---- IScrollInfo ----

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => viewport.Width;
    public double ExtentHeight => Extent;
    public double ViewportWidth => viewport.Width;
    public double ViewportHeight => viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => offset;

    public void SetVerticalOffset(double y)
    {
        y = Clamp(y);
        if (y == offset) return;
        offset = y;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (!IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        Reveal(bounds.Top + offset, bounds.Height);
        return bounds;
    }

    public void LineUp() => SetVerticalOffset(offset - WheelStep);
    public void LineDown() => SetVerticalOffset(offset + WheelStep);
    public void MouseWheelUp() => LineUp();
    public void MouseWheelDown() => LineDown();
    public void PageUp() => SetVerticalOffset(offset - viewport.Height);
    public void PageDown() => SetVerticalOffset(offset + viewport.Height);
    public void SetHorizontalOffset(double x) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}

// 標準のキー移動は画面外のコマへ進めないので、TilePanel の時だけ自前で動かす
public sealed class FileListView : ListView
{
    object? anchor; // Shift で範囲を選ぶ時の起点
    bool extending;

    public ScrollViewer? Scroll => FindScroll(this);

    TilePanel? Tiles => Scroll?.Content is ItemsPresenter presenter && VisualTreeHelper.GetChildrenCount(presenter) > 0
        ? VisualTreeHelper.GetChild(presenter, 0) as TilePanel : null;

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
        Key.Left => -1,
        Key.Right => 1,
        Key.Up => -tiles.Columns,
        Key.Down => tiles.Columns,
        Key.PageUp => -tiles.Columns * tiles.PageRows,
        Key.PageDown => tiles.Columns * tiles.PageRows,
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
        // 一番上の段で ↑ を押しても、横へは動かさない
        if (step == -(Tiles?.Columns ?? 1) && step != -1 && from + step < 0) to = Math.Max(from, 0);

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
