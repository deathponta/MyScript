using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PonExplorer;

public partial class MainWindow
{
    const int ClosedLimit = 20;
    const double TearDistance = 30; // タブ列からこれだけ離れたら、並べ替えではなく引き出しと見なす

    readonly ObservableCollection<Tab> tabs = [];
    readonly List<(Tab Tab, int Index)> closedTabs = [];
    Tab tab = new("");
    Tab? pressedTab;
    bool draggingTab;
    bool tearingTab;

    void RestoreTabs(string? requested, Settings settings)
    {
        foreach (var folder in settings.Tabs.Where(f => !string.IsNullOrEmpty(f))) tabs.Add(new Tab(folder));
        var active = tabs.ElementAtOrDefault(settings.ActiveTab) ?? tabs.FirstOrDefault();
        if (requested is { Length: > 0 } && PathText.Normalize(requested, Environment.CurrentDirectory) is { Length: > 0 } asked)
        {
            active = tabs.FirstOrDefault(t => SamePath(t.Folder, asked));
            if (active is null) tabs.Add(active = new Tab(asked));
        }
        if (active is null) tabs.Add(active = new Tab(PathText.Computer));
        TabStrip.SelectedItem = active;
    }

    // 読むのも監視するのも表に出ているタブだけ。裏のタブはディスクに触らない
    async Task SwitchTo(Tab next)
    {
        if (next == tab) return;
        (tab.Selection, var offset) = KeptPlace();
        tab.Offset = offset ?? 0;
        StopSearch();
        loading.Cancel();
        moves++;
        moving = null;

        tab = next;
        ShowMessage(null);
        ShowLocation();
        var cached = tab.Entries;
        ShowEntries(cached ?? [], tab.Selection, tab.Offset);
        if (cached is null)
        {
            tab.Entries = null;
            EmptyView.Visibility = Visibility.Collapsed;
        }
        FileList.Focus();
        await Reload();
        // 初めて読んだ時だけ数える。開いてあるタブの行き来では並べ替えない
        if (cached is null && tab == next && next.Entries is not null) RecentFolders.Visit(next.Folder);
    }

    // 末尾の \ の有無だけの違いは同じフォルダとみなす
    Tab? ExistingTab(string folder, Tab? except = null) => tabs.FirstOrDefault(t => t != except
        && SamePath(Path.TrimEndingDirectorySeparator(t.Folder), Path.TrimEndingDirectorySeparator(folder)));

    Tab OpenTab(string folder, bool show, int? index = null)
    {
        // 同じフォルダのタブがあれば、新しいタブは作らず既存をアクティブにする
        if (ExistingTab(folder) is { } existing)
        {
            TabStrip.SelectedItem = existing;
            return existing;
        }
        var added = new Tab(folder);
        tabs.Insert(index ?? tabs.IndexOf(tab) + 1, added);
        if (show) TabStrip.SelectedItem = added;
        return added;
    }

    void NewTab() => OpenTab(PathText.Computer, true, tabs.Count);

    void DuplicateTab(Tab source)
    {
        // Stack は列挙すると逆順になるので、2 回通して元の順へ戻す
        var copy = new Tab(source.Folder) { Back = new(source.Back.Reverse()), Forward = new(source.Forward.Reverse()) };
        tabs.Insert(tabs.IndexOf(source) + 1, copy);
        TabStrip.SelectedItem = copy;
    }

    void CloseTab(Tab target)
    {
        var index = tabs.IndexOf(target);
        if (index < 0) return;
        if (tabs.Count == 1)
        {
            Close();
            return;
        }
        RemoveTab(target);
        target.Entries = null;
        target.Extension = null;
        target.DropIndex();
        closedTabs.Add((target, index));
        if (closedTabs.Count > ClosedLimit) closedTabs.RemoveAt(0);
    }

    void RemoveTab(Tab target)
    {
        var index = tabs.IndexOf(target);
        if (target == tab) TabStrip.SelectedItem = tabs[index + 1 < tabs.Count ? index + 1 : index - 1];
        tabs.RemoveAt(index);
    }

    void ReopenTab()
    {
        if (closedTabs.Count == 0) return;
        var (closed, index) = closedTabs[^1];
        closedTabs.RemoveAt(closedTabs.Count - 1);
        tabs.Insert(Math.Min(index, tabs.Count), closed);
        TabStrip.SelectedItem = closed;
    }

    void StepTab(int step) => TabStrip.SelectedIndex = (TabStrip.SelectedIndex + step + tabs.Count) % tabs.Count;

    void PickTab(int index)
    {
        if (index < tabs.Count) TabStrip.SelectedIndex = index;
    }

    // ブラウザと同じキー。Ctrl+9 は枚数に関係なく右端
    Action? TabAction(ModifierKeys modifiers, Key key) => (modifiers, key) switch
    {
        (ModifierKeys.Control, Key.T) => NewTab,
        (ModifierKeys.Control, Key.W) or (ModifierKeys.Control, Key.F4) => () => CloseTab(tab),
        (ModifierKeys.Control | ModifierKeys.Shift, Key.T) => ReopenTab,
        (ModifierKeys.Control, Key.Tab) or (ModifierKeys.Control, Key.PageDown) => () => StepTab(1),
        (ModifierKeys.Control | ModifierKeys.Shift, Key.Tab) or (ModifierKeys.Control, Key.PageUp) => () => StepTab(-1),
        (ModifierKeys.Control, >= Key.D1 and <= Key.D8) => () => PickTab(key - Key.D1),
        (ModifierKeys.Control, Key.D9) => () => PickTab(tabs.Count - 1),
        _ => null,
    };

    // 中ボタン: タブなら閉じ、フォルダなら新しいタブで開いて切り替える
    bool MiddleClick(object source)
    {
        var folder = "";
        switch (CrumbAt(source) ?? (source as FrameworkElement)?.DataContext)
        {
            case Tab target:
                CloseTab(target);
                return true;
            case Entry { IsFolder: true } entry: folder = entry.FullPath; break;
            case Place place: folder = place.FullPath; break;
            case Crumb crumb: folder = crumb.FullPath; break;
        }
        if (folder.Length == 0) return false;
        OpenTab(folder, true);
        return true;
    }

    async void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabStrip.SelectedItem is Tab next) await SwitchTo(next);
    }

    void NewTab_Click(object sender, RoutedEventArgs e) => NewTab();
    void CloseTab_Click(object sender, RoutedEventArgs e) => CloseTab((Tab)((FrameworkElement)sender).DataContext);
    void DuplicateTab_Click(object sender, RoutedEventArgs e) => DuplicateTab((Tab)((FrameworkElement)sender).DataContext);

    void CloseOtherTabs_Click(object sender, RoutedEventArgs e)
    {
        var keep = (Tab)((FrameworkElement)sender).DataContext;
        TabStrip.SelectedItem = keep;
        foreach (var other in tabs.Where(t => t != keep).ToList()) CloseTab(other);
    }

    // ---- フォルダは落とすと新しいタブで開き、ファイルはそのタブのフォルダへ入る ----

    readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    Tab? hoverTab;
    bool hoverLeft;

    void TabBar_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var row = RowOf<ListBoxItem>(e.OriginalSource);
        var over = row?.DataContext as Tab;
        if (IntoTab(e))
        {
            ShowDockLine(null);
            OverFolder(e, over?.Folder, row, TabBar);
            HoverTab(e.Effects != DragDropEffects.None || e.Data.GetDataPresent(DataFormats.FileDrop) ? over : null);
            return;
        }
        EndDrop();
        HoverTab(e.Data.GetDataPresent(DataFormats.FileDrop) ? over : null);
        e.Effects = DropEffect(e);
        ShowDockLine(e.Effects == DragDropEffects.None || tabs.Count == 0 ? null : TabSlot(e.GetPosition(TabStrip).X));
    }

    // ドラッグしたまま載せているタブへ切り替える。中の文字と絵をまたぐたびに DragLeave が来るので、そこでは計り直さない
    void HoverTab(Tab? over)
    {
        hoverLeft = false;
        if (over == tab) over = null;
        if (over == hoverTab) return;
        hoverTab = over;
        hoverTimer.Stop();
        if (over is not null) hoverTimer.Start();
    }

    void HoverTimer_Tick(object? sender, EventArgs e)
    {
        var over = hoverLeft ? null : hoverTab;
        HoverTab(null);
        if (over is not null && tabs.Contains(over)) TabStrip.SelectedItem = over;
    }

    // ファイルだけならタブのフォルダへ入れる。フォルダとブックマークは新しいタブで開く
    bool IntoTab(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) ? folderDrop.OnlyFiles(e) : !e.Data.GetDataPresent(BookmarkFormat);

    void TabBar_DragLeave(object sender, DragEventArgs e)
    {
        hoverLeft = true;
        ShowDockLine(null);
        EndDrop();
    }

    void TabBar_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ShowDockLine(null);
        HoverTab(null);
        if (tabs.Count == 0) return;
        if (IntoTab(e))
        {
            DropInto(e, (RowOf<ListBoxItem>(e.OriginalSource)?.DataContext as Tab)?.Folder);
            return;
        }
        var index = TabSlot(e.GetPosition(TabStrip).X);
        string[] paths = e.Data.GetData(BookmarkFormat) is string bookmark ? [bookmark] : e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
        // 渡す側を待たせたまま画面を作り替えない
        if (paths.Length > 0) Dispatcher.BeginInvoke(() => OpenDropped(paths, index));
    }

    async void OpenDropped(string[] paths, int index)
    {
        var folders = await Task.Run(() => paths.Where(p => p == PathText.Computer || Directory.Exists(p)).ToList());
        if (folders.Count == 0)
        {
            ShowMessage(paths.Length == 1 ? $"フォルダとして開けない: {paths[0]}" : "フォルダが入っていない。タブで開けるのはフォルダだけ。");
            return;
        }
        index = Math.Min(index, tabs.Count);
        Tab? first = null;
        var at = index;
        foreach (var folder in folders)
        {
            var count = tabs.Count;
            first ??= OpenTab(folder, false, at);
            if (tabs.Count > count) at++; // 既存のタブを使った分は挿入位置を進めない
        }
        if (first is not null) TabStrip.SelectedItem = first;
    }

    // ---- ホイールで切り替え ----

    int tabWheel;

    void TabBar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // フィルタの一覧は、自分でスクロールさせる
        if (FilterBox.IsMouseOver || FilterBox.IsDropDownOpen) return;
        e.Handled = true;
        if (pressedTab is not null) return;
        TabStrip.SelectedIndex = Math.Clamp(TabStrip.SelectedIndex - WheelSteps(ref tabWheel, e.Delta), 0, tabs.Count - 1);
    }

    // ---- タブの並べ替えと引き出し。別の窓へ入れる処理は MainWindow.Dock.cs ----

    void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (RowOf<ListBoxItem>(e.OriginalSource) is not { DataContext: Tab target } row || OnButton(e.OriginalSource, row)) return;
        // ListBox に任せると、ドラッグで通り過ぎたタブまで次々に選ばれる
        e.Handled = true;
        TabStrip.SelectedItem = target;
        pressedAt = e.GetPosition(this);
        pressedTab = target;
        TabStrip.CaptureMouse();
    }

    void TabStrip_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (pressedTab is null) return;
        draggingTab |= Dragged(e);
        if (!draggingTab) return;
        var at = e.GetPosition(TabBar);
        FindDock(TabBar.PointToScreen(at));
        tearingTab = IsOutside(at);
        ShowGhost(at);
        if (!tearingTab && dockTarget == IntPtr.Zero) MoveTab(pressedTab, e.GetPosition(TabStrip).X);
    }

    // 1 枚しか無い窓から引き出しても、同じ窓が出来るだけなので何もしない
    bool IsOutside(Point at) => tabs.Count > 1
        && (at.Y < -TearDistance || at.Y > TabBar.ActualHeight + TearDistance || at.X < -TearDistance || at.X > TabBar.ActualWidth + TearDistance);

    void ShowGhost(Point at)
    {
        TabGhost.DataContext = pressedTab;
        TabGhost.HorizontalOffset = at.X + 14;
        TabGhost.VerticalOffset = at.Y + 14;
        TabGhostHint.Text = dockTarget != IntPtr.Zero ? "離すとこのウィンドウに入る" : "離すと新しいウィンドウで開く";
        TabGhost.IsOpen = tearingTab || dockTarget != IntPtr.Zero;
    }

    // 履歴、フィルタ、選択、スクロール位置はタブが持っているので、そのまま新しい窓へ移る
    MainWindow TearOff(Tab target, Point screen)
    {
        RemoveTab(target);
        return ShowWindow(target, screen);
    }

    // 元の窓と重なって隠れないよう、少しずらして出す
    void OpenWindow(string folder) => ShowWindow(new Tab(folder), PointToScreen(new Point(130, 60)));

    MainWindow ShowWindow(Tab target, Point screen)
    {
        var size = WindowState == WindowState.Normal ? new Size(Width, Height) : RestoreBounds.Size;
        var window = new MainWindow(null, target)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            Width = size.Width,
            Height = size.Height,
            ShowActivated = ShowActivated,
        };
        window.SidebarColumn.Width = new GridLength(SidebarColumn.ActualWidth);
        (window.sortColumn, window.sortDescending) = (sortColumn, sortDescending);
        window.ShowSort();
        window.DeepBox.IsChecked = DeepBox.IsChecked;
        window.ShowView(mode);
        // 倍率の違うモニターへ落としてもずれないよう、画素の座標で置く。タブがポインターの真下に来る
        window.SourceInitialized += (_, _) =>
        {
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero,
                (int)(screen.X - 90 * scale), (int)(screen.Y - 50 * scale), 0, 0, NoSize | NoZOrder | NoActivate);
        };
        window.Show();
        return window;
    }

    const uint NoSize = 0x1, NoZOrder = 0x4, NoActivate = 0x10;

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    void MoveTab(Tab target, double x)
    {
        var from = tabs.IndexOf(target);
        var to = Math.Clamp((int)(x / (TabStrip.ActualWidth / tabs.Count)), 0, tabs.Count - 1);
        if (from >= 0 && from != to) tabs.Move(from, to);
    }

    void TabStrip_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var (moved, tear, dock) = (pressedTab, tearingTab, dockTarget);
        var screen = TabBar.PointToScreen(e.GetPosition(TabBar));
        TabStrip.ReleaseMouseCapture();
        if (moved is null || !tabs.Contains(moved)) return;
        if (dock != IntPtr.Zero && DockInto(dock, moved, screen)) SetForegroundWindow(dock);
        else if (tear) TearOff(moved, screen);
    }

    void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource != TabStrip) return;
        pressedTab = null;
        draggingTab = false;
        tearingTab = false;
        LeaveDock();
        TabGhost.IsOpen = false;
    }

    // 右クリックでは、メニューを出すだけでタブを切り替えない
    void TabStrip_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    static bool OnButton(object source, DependencyObject limit)
    {
        for (var at = source as DependencyObject; at is Visual && at != limit; at = VisualTreeHelper.GetParent(at))
            if (at is ButtonBase) return true;
        return false;
    }
}
