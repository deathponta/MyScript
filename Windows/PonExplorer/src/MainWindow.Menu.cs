using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PonExplorer;

// 右クリックメニューと、名前の変更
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
        var menu = ShellMenu.ForItems(Handle, items.ConvertAll(x => x.FullPath), items is [{ Drive: null }] ? ShellMenu.CanRename : 0);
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
                var cut = menu.Verb(id) == "cut";
                Run(menu, id, Path.GetDirectoryName(items[0].FullPath) ?? items[0].FullPath, at, into: items[0].FullPath, paths: items.Select(x => x.FullPath));
                if (cut) MarkCut(items);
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
        var menu = AtComputer ? ShellMenu.Empty(Handle) : ShellMenu.ForFolder(Handle, current);
        menu.Add(("最新の情報に更新\tF5", async () => await Refresh()), ("貼り付け", CanPaste && !AtComputer ? Paste : null));
        return menu;
    }

    static bool CanPaste => IsClipboardFormatAvailable(FileDropFormat) || IsClipboardFormatAvailable(FileContentsFormat);

    // 余白のメニューに Windows は貼り付けを入れないので、フォルダ自身のメニューから借りる
    void Paste()
    {
        if (!CanPaste)
        {
            ShowMessage("コピーしたファイルが無い。");
            return;
        }
        if (ClipboardStep(current) is { Changes.Count: > 0 } step && !step.Changes.Exists(c => Path.Exists(c.From)))
        {
            ShowMessage("切り取ったファイルが、元の場所にもう無い。");
            return;
        }
        if (PasteBeside(current)) return;
        using var menu = ShellMenu.ForItems(Handle, [current]);
        if (menu.Find("paste") is > 0 and var id) Run(menu, id, current, Pointer());
        else ShowMessage("ここには貼り付けられない。");
    }

    // 他のソフトがクリップボードを使っている間は読めない
    static Step? ClipboardStep(string into)
    {
        try { return UndoLog.Pasted(Clipboard.GetDataObject(), into); }
        catch (COMException) { return null; }
    }

    // コピーした物を元と同じフォルダへ貼る時だけ引き受ける
    bool PasteBeside(string into)
    {
        try { return PasteBeside(Clipboard.GetDataObject(), into); }
        catch (COMException) { return false; }
    }

    bool PasteBeside(IDataObject? data, string into)
    {
        if (data?.GetData(DataFormats.FileDrop) is not string[] paths || CutFiles.IsCut(data) || !paths.Any(p => PathText.IsIn(p, into))) return false;
        Duplicate(paths, into);
        return true;
    }

    List<string> made = []; // 続けて複製した時は、最後にできた物を選ぶ

    async void Duplicate(string[] paths, string into)
    {
        try
        {
            made = await ShellMenu.CopyAsync(Handle, paths, into);
            UndoLog.Note(UndoLog.Copied);
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"複製できない: {e.Message}");
            return;
        }
        if (SamePath(into, current)) await ReadAndSelect(_ => made);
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

    void Run(ShellMenu menu, int id, string folder, ScreenPoint at, bool wait = false, string? into = null, IEnumerable<string>? paths = null)
    {
        if (id == 0) return;
        if (menu.Own(id) is { } own)
        {
            own();
            return;
        }
        if (menu.Verb(id) == "paste" && PasteBeside(into ?? folder)) return;
        var step = menu.Verb(id) switch
        {
            "paste" => ClipboardStep(into ?? folder),
            "delete" => UndoLog.Deleted(paths ?? []),
            _ => null,
        };
        try
        {
            menu.Invoke(id, folder, at.X, at.Y, wait);
            UndoLog.Note(step);
        }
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
        var recent = sender == RecentList;
        var found = !marked && !recent || await Task.Run(() => Directory.Exists(place.FullPath));
        await Dispatcher.Yield(DispatcherPriority.Input);
        using var menu = PlaceMenu(place, marked, found, recent);
        var id = menu.Track(at.X, at.Y);
        if (menu.Verb(id) is "open" or "explore") await GoToPlace(place);
        else if (menu.Verb(id) == "opennewwindow") OpenWindow(place.FullPath);
        else Run(menu, id, place.FullPath, at, paths: [place.FullPath]);
    }

    ShellMenu PlaceMenu(Place place, bool marked, bool found, bool recent = false)
    {
        var menu = found ? ShellMenu.ForItems(Handle, [place.FullPath]) : ShellMenu.Empty(Handle);
        // 一覧から外すつもりで、フォルダ本体を消させない
        if (marked || recent) menu.Remove("delete", "cut");
        var own = new List<(string, Action?)>
        {
            ("新しいタブで開く", () => OpenTab(place.FullPath, false)),
            ("パスをコピー", () => CopyText(place.FullPath)),
        };
        if (marked) own.Add(("ブックマークから外す\tDelete", () => RemoveBookmark(place.FullPath)));
        if (recent)
        {
            own.Add(("ブックマークに追加", () => AddBookmarks([place.FullPath], bookmarks.Count)));
            own.Add(("この一覧から外す\tDelete", () => RemoveRecent(place.FullPath)));
            own.Add(("最近アクセスしたフォルダを全部外す", () => RemoveRecent(null)));
        }
        menu.Add([.. own]);
        return menu;
    }

    // ---- 名前の変更 ----

    readonly DispatcherTimer renameTimer = new() { Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime() + 50) };
    string renameSoon = "";
    bool nameClicked;
    long activatedAt;

    void RenameSelected()
    {
        if (FileList.SelectedItems.Count == 1) BeginRename(Selected.First());
        else if (FileList.SelectedItems.Count > 1) ShowMessage("名前を変えられるのは 1 個ずつ。1 個だけ選ぶ。");
    }

    // ダブルクリックの 1 回目かもしれないので、2 回目が来ないと分かるまで待つ
    void RenameSoon(Entry entry)
    {
        renameSoon = entry.FullPath;
        renameTimer.Stop();
        renameTimer.Start();
    }

    void RenameTimer_Tick(object? sender, EventArgs e)
    {
        renameTimer.Stop();
        if (IsTyping || Mouse.LeftButton == MouseButtonState.Pressed) return;
        if (FileList.SelectedItems.Count == 1 && Selected.First() is var entry && entry.FullPath == renameSoon) BeginRename(entry);
    }

    // 文字の欄は列の幅いっぱいにあるので、文字の載っている所だけを名前と見なす
    static bool OnName(object source, Entry entry, double x)
    {
        if (source is not TextBlock text || text.Text != entry.Name) return false;
        var left = text.TextAlignment == TextAlignment.Center ? (text.ActualWidth - text.DesiredSize.Width) / 2 : 0;
        return x >= left && x <= left + text.DesiredSize.Width;
    }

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
        var step = UndoLog.Renamed(entry.FullPath, Path.Combine(entry.Folder, name));
        try
        {
            ShellMenu.Rename(Handle, entry.FullPath, name);
            UndoLog.Note(step);
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"名前を変えられない: {entry.Name}\n{error.Message}");
            return;
        }
        if (SamePath(entry.Folder, current)) await ReadAndSelect(_ => [Path.Combine(entry.Folder, name)]);
    }

    // ---- 元に戻す ----

    async Task Undo()
    {
        while (UndoLog.Take() is { } step)
        {
            if (step.DeletedPaths.Length > 0)
            {
                var restored = await Task.Run(() => RecycleBin.Restore(step.DeletedPaths));
                if (restored.Count > 0)
                {
                    var here = restored.Where(p => SamePath(Path.GetDirectoryName(p)!, current)).ToList();
                    if (here.Count > 0 && !IsDeep) await ReadAndSelect(_ => here);
                    else await Reload();
                    if (restored.Count < step.DeletedPaths.Length)
                        ShowMessage($"削除のうち {step.DeletedPaths.Length - restored.Count} 個はごみ箱に無かった。");
                }
                else ShowMessage("削除した物はごみ箱に無い。もう 1 回押すと、その前の作業を戻す。");
                return;
            }
            if (step.Changes.Count == 0)
            {
                ShowMessage($"直前の{step.Name}は元に戻せない。もう 1 回押すと、その前の作業を戻す。");
                return;
            }
            var (ready, untouched) = await Task.Run(() => (step.Changes.Where(c => c.CanRevert).ToList(), step.Changes.TrueForAll(c => Path.Exists(c.From))));
            if (ready.Count == 0 && untouched) continue; // 確認画面で取り消された作業
            if (ready.Count > 0) await Restore(step, ready);
            else ShowMessage($"{step.Name}を元に戻せない。その後で動かされたか、移した先に同じ名前の物があった。");
            return;
        }
        ShowMessage("元に戻す作業が無い。");
    }

    async Task Restore(Step step, List<Change> ready)
    {
        ShowMessage(null);
        // 開いているフォルダごと戻す時は、見張ったままだと動かせない
        var around = ready.Find(c => PathText.Within(current, c.To));
        if (around is not null) StopWatching();
        try { await ShellMenu.RestoreAsync(Handle, ready); }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"{step.Name}を元に戻せない: {e.Message}");
            if (around is not null) Watch(current);
            await Reload();
            return;
        }
        if (around is not null)
        {
            if (await Task.Run(() => Directory.Exists(around.To))) Watch(current);
            else await Follow(around.To, around.From);
        }
        var here = ready.Select(c => c.From).Where(p => SamePath(Path.GetDirectoryName(p)!, current)).ToList();
        if (here.Count > 0 && !IsDeep) await ReadAndSelect(_ => here);
        else await Reload();
        if (ready.Count < step.Changes.Count) ShowMessage($"{step.Name}のうち {step.Changes.Count - ready.Count} 個は元に戻せなかった。");
        // 開いていない所で起きたことは、見ても分からない
        else if (here.Count == 0 && !ready.Exists(c => SamePath(Path.GetDirectoryName(c.To)!, current)))
            ShowMessage($"{step.Name}を元に戻した: {Path.GetFileName(ready[0].From)}{(ready.Count > 1 ? $" など {ready.Count} 個" : "")}");
    }

    // 作ったばかりの物を選び、エクスプローラーと同じように名前の入力から始める
    async void NameCreated(HashSet<string> before)
    {
        await ReadAndSelect(loaded => loaded.Select(x => x.FullPath).Where(x => !before.Contains(x)).ToList() is [var only] ? [only] : null);
        if (FileList.SelectedItem is Entry made && !before.Contains(made.FullPath)) BeginRename(made);
    }

    // サブフォルダの検索結果は、変化のあったフォルダだけが自動で読み直される
    async Task ReadAndSelect(Func<List<Entry>, List<string>?> pick)
    {
        var folder = current;
        // 同時に始まった自動更新に追い越されることがある
        for (var tries = 0; tries < 3 && moving is null && !IsDeep && SamePath(folder, current); tries++)
        {
            if (await Load(folder) is not { } loaded) continue;
            if (SamePath(folder, current) && pick(loaded) is { } paths) ShowEntries(loaded, paths, null);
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
    static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out ScreenPoint point);
}
