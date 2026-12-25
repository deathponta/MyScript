using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PonExplorer;

// 右クリックメニューと、そこから始まる名前の変更
public partial class MainWindow
{
    Entry? renaming;

    // ---- 一覧 ----

    async void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Inside<ScrollBar>(e.OriginalSource) || Inside<GridViewColumnHeader>(e.OriginalSource)) return;
        e.Handled = true;
        var row = RowOf<ListViewItem>(e.OriginalSource);
        // キーボードのメニューキーでは CursorLeft が -1 になる
        var byKey = e.CursorLeft < 0;
        if (!byKey && row is null) FileList.UnselectAll();
        var at = byKey ? Corner((FrameworkElement?)row ?? FileList) : Pointer();
        await Dispatcher.Yield(DispatcherPriority.Input); // マウスの処理を終えてから出す
        if (FileList.SelectedItems.Count == 0) ShowFolderMenu(at);
        else ShowItemMenu(at, row?.DataContext as Entry);
    }

    void ShowItemMenu(ScreenPoint at, Entry? pressed)
    {
        // Windows は先頭の物を見て項目を決める
        var items = Selected.OrderBy(x => x == pressed ? 0 : 1).ToList();
        // 選んだ数が多いと、項目を足すソフトが 1 個ずつ調べ終わるまで待たされる
        Mouse.OverrideCursor = items.Count > 50 ? Cursors.Wait : null;
        using var menu = ItemMenu(items);
        Mouse.OverrideCursor = null;
        RunItem(menu, menu.Track(at.X, at.Y), items, at);
    }

    ShellMenu ItemMenu(List<Entry> items)
    {
        var menu = ShellMenu.ForItems(Handle, items.ConvertAll(x => x.FullPath), items.Count == 1 ? ShellMenu.CanRename : 0);
        var folders = items.Where(x => x.IsFolder).Select(x => x.FullPath).ToList();
        var own = new List<(string, Action?)>();
        if (folders.Count > 0) own.Add(("新しいタブで開く", () => OpenTabs(folders)));
        if (hits is not null) own.Add(("ファイルの場所を開く", () => OpenLocation(items[0])));
        if (folders.Count > 0) own.Add(("ブックマークに追加", () => AddBookmarks(folders, bookmarks.Count)));
        own.Add(("パスをコピー\tCtrl+Shift+C", () => CopyPaths(items)));
        menu.Add([.. own]);
        return menu;
    }

    async void RunItem(ShellMenu menu, int id, List<Entry> items, ScreenPoint at)
    {
        switch (menu.Verb(id))
        {
            // Windows に任せると、フォルダが Windows のエクスプローラーで開く
            case "open" or "explore" when items.Exists(x => x.IsFolder || x.Extension == ".lnk"):
                await OpenItems(items);
                break;
            case "opennewwindow":
                foreach (var folder in items.Where(x => x.IsFolder)) OpenWindow(folder.FullPath);
                break;
            case "rename":
                BeginRename(items[0]);
                break;
            default:
                Run(menu, id, Path.GetDirectoryName(items[0].FullPath) ?? current, at);
                break;
        }
    }

    async Task OpenItems(List<Entry> items)
    {
        if (items is [var only])
        {
            await Open(only);
            return;
        }
        OpenTabs(items.Where(x => x.IsFolder).Select(x => x.FullPath).ToList());
        foreach (var file in items.Where(x => !x.IsFolder)) await OpenFile(file.FullPath);
    }

    void OpenTabs(List<string> folders)
    {
        foreach (var folder in folders.AsEnumerable().Reverse()) OpenTab(folder, false);
    }

    void ShowFolderMenu(ScreenPoint at)
    {
        using var menu = FolderMenu();
        RunFolder(menu, menu.Track(at.X, at.Y), at);
    }

    ShellMenu FolderMenu()
    {
        var menu = ShellMenu.ForFolder(Handle, current);
        menu.Add(("最新の情報に更新\tF5", async () => await Refresh()), ("貼り付け", CanPaste ? Paste : null));
        return menu;
    }

    static bool CanPaste => IsClipboardFormatAvailable(FileDropFormat) || IsClipboardFormatAvailable(FileContentsFormat);

    // 余白のメニューに Windows は貼り付けを入れないので、フォルダ自身のメニューから借りる
    void Paste()
    {
        using var menu = ShellMenu.ForItems(Handle, [current]);
        if (menu.Find("paste") is > 0 and var id) Run(menu, id, current, Pointer());
        else ShowMessage("ここには貼り付けられない。");
    }

    void RunFolder(ShellMenu menu, int id, ScreenPoint at)
    {
        var verb = menu.Verb(id);
        // 「新規作成」の動作名は、フォルダなら NewFolder、ファイルなら拡張子
        var creates = verb.Equals("NewFolder", StringComparison.OrdinalIgnoreCase) || verb.StartsWith('.');
        var before = entries.Select(x => x.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Run(menu, id, current, at, creates);
        if (creates) NameCreated(before);
    }

    void Run(ShellMenu menu, int id, string folder, ScreenPoint at, bool wait = false)
    {
        if (id == 0) return;
        if (menu.Own(id) is { } own)
        {
            own();
            return;
        }
        try { menu.Invoke(id, folder, at.X, at.Y, wait); }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException or NotImplementedException or InvalidCastException)
        {
            ShowMessage($"実行できない: {e.Message}");
        }
    }

    // ---- ブックマークとドライブ ----

    async void Side_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Inside<ScrollBar>(e.OriginalSource)) return;
        e.Handled = true;
        var byKey = e.CursorLeft < 0;
        var row = byKey ? Keyboard.FocusedElement as ListBoxItem : RowOf<ListBoxItem>(e.OriginalSource);
        if (row?.DataContext is not Place place) return;
        var at = byKey ? Corner(row) : Pointer();
        // つながらない共有フォルダを Windows に聞くと、返事が来るまで窓が固まる
        var marked = sender == BookmarkList;
        var found = !marked || await Task.Run(() => Directory.Exists(place.FullPath));
        await Dispatcher.Yield(DispatcherPriority.Input);
        using var menu = PlaceMenu(place, marked, found);
        var id = menu.Track(at.X, at.Y);
        if (menu.Verb(id) is "open" or "explore") await GoToPlace(place);
        else if (menu.Verb(id) == "opennewwindow") OpenWindow(place.FullPath);
        else Run(menu, id, place.FullPath, at);
    }

    ShellMenu PlaceMenu(Place place, bool marked, bool found)
    {
        var menu = found ? ShellMenu.ForItems(Handle, [place.FullPath]) : ShellMenu.Empty(Handle);
        // 「ブックマークから外す」のつもりで、フォルダ本体を消させない
        if (marked) menu.Remove("delete", "cut");
        var own = new List<(string, Action?)>
        {
            ("新しいタブで開く", () => OpenTab(place.FullPath, false)),
            ("パスをコピー", () => CopyText(place.FullPath)),
        };
        if (marked) own.Add(("ブックマークから外す\tDelete", () => RemoveBookmark(place.FullPath)));
        menu.Add([.. own]);
        return menu;
    }

    // ---- 名前の変更 ----

    void BeginRename(Entry entry)
    {
        FileList.ScrollIntoView(entry);
        FileList.UpdateLayout();
        if (FileList.ItemContainerGenerator.ContainerFromItem(entry) is not ListViewItem row) return;
        // 一覧が読み直されると行は作り直されるので、行ではなく一覧を基準に置く
        var (x, y, width) = mode switch
        {
            ViewMode.Thumbnails => (-20.0, row.ActualHeight - 40, row.ActualWidth + 40),
            ViewMode.Details => (18.0, -3.0, NameColumn.ActualWidth - 18),
            _ => (15.0, -3.0, row.ActualWidth - 15),
        };
        var corner = row.TranslatePoint(new Point(x, y), FileList);
        RenamePopup.HorizontalOffset = Math.Max(0, corner.X);
        RenamePopup.VerticalOffset = corner.Y;
        RenameBox.Width = Math.Max(170, width);
        RenameBox.Text = entry.Name;
        renaming = entry;
        RenamePopup.IsOpen = true;
    }

    void RenamePopup_Opened(object? sender, EventArgs e)
    {
        if (renaming is null) return;
        RenameBox.Focus();
        RenameBox.Select(0, renaming.IsFolder ? renaming.Name.Length : Path.GetFileNameWithoutExtension(renaming.Name) is { Length: > 0 } stem ? stem.Length : renaming.Name.Length);
    }

    void RenameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) renaming = null;
        RenamePopup.IsOpen = false;
        FileList.Focus();
    }

    // Enter でも、外側のクリックでも決まる
    async void RenamePopup_Closed(object? sender, EventArgs e)
    {
        if (renaming is not { } entry) return;
        renaming = null;
        var name = RenameBox.Text.Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name == entry.Name) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowMessage("名前に使えない文字がある: \\ / : * ? \" < > |");
            return;
        }
        try { ShellMenu.Rename(Handle, entry.FullPath, name); }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"名前を変えられない: {entry.Name}\n{error.Message}");
            return;
        }
        if (SamePath(entry.Folder, current)) await ReadAndSelect(_ => Path.Combine(entry.Folder, name));
    }

    // 作ったばかりの物を選び、エクスプローラーと同じように名前の入力から始める
    async void NameCreated(HashSet<string> before)
    {
        await ReadAndSelect(loaded => loaded.Select(x => x.FullPath).Where(x => !before.Contains(x)).ToList() is [var only] ? only : null);
        if (FileList.SelectedItem is Entry made && !before.Contains(made.FullPath)) BeginRename(made);
    }

    // サブフォルダの検索結果は、変化のあったフォルダだけが自動で読み直される
    async Task ReadAndSelect(Func<List<Entry>, string?> pick)
    {
        var folder = current;
        // 同時に始まった自動更新に追い越されることがある
        for (var tries = 0; tries < 3 && moving is null && !IsDeep && SamePath(folder, current); tries++)
        {
            if (await Load(folder) is not { } loaded) continue;
            if (SamePath(folder, current) && pick(loaded) is { } path) ShowEntries(loaded, [path], null);
            return;
        }
    }

    // ---- 場所 ----

    static bool Inside<T>(object source) where T : DependencyObject
    {
        for (var at = source as DependencyObject; at is Visual; at = VisualTreeHelper.GetParent(at))
            if (at is T) return true;
        return false;
    }

    static ScreenPoint Pointer() => GetCursorPos(out var at) ? at : default;

    static ScreenPoint Corner(FrameworkElement element)
    {
        var at = element.PointToScreen(new Point(24, Math.Min(element.ActualHeight, 22)));
        return new ScreenPoint((int)at.X, (int)at.Y);
    }

    const uint FileDropFormat = 15;
    static readonly uint FileContentsFormat = RegisterClipboardFormat("FileGroupDescriptorW");

    [DllImport("user32.dll")]
    static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterClipboardFormat(string name);

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out ScreenPoint point);
}
