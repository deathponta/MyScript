using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace PonExplorer;

public sealed record Place(string Name, string FullPath, IconKey Icon);

public sealed record Crumb(string Name, string FullPath);

public sealed record FilterChoice(string? Extension, int Count)
{
    public override string ToString() => Extension switch
    {
        null => "none",
        "" => $"拡張子なし ({Count})",
        _ => $"{Extension} ({Count})",
    };
}

public partial class MainWindow : Window
{
    const string BookmarkFormat = "PonExplorer.Bookmark";

    CancellationTokenSource loading = new();
    List<string> bookmarks = [];
    List<Entry> entries = [];
    ListCollectionView? view;
    string sortColumn = "Name";
    bool sortDescending;
    ViewMode mode = ViewMode.Details;
    int wheelTurn;
    DateTime settingsSeen;
    bool updatingFilter;
    CancellationTokenSource? moving; // 移動のための読み込み。終わったら null
    Point pressedAt;
    Place? pressedBookmark;
    long bookmarksScrolledAt;
    Entry? pressedEntry;
    Crumb? pressedCrumb;
    bool collapseOnRelease;
    bool toggleOnRelease;

    string current => tab.Folder;
    bool AtComputer => current == PathText.Computer;

    // torn は、別の窓から引き出されたタブ。渡された時は前回のタブを復元しない
    public MainWindow(string? startFolder, Tab? torn = null)
    {
        InitializeComponent();
        reloadTimer = new QuietTimer(AutoReload);
        searchTimer = new QuietTimer(AutoSearch);
        touchedTimer.Tick += TouchedTimer_Tick;
        hoverTimer.Tick += HoverTimer_Tick;
        renameTimer.Tick += RenameTimer_Tick;
        ListColumns.Columns.Remove(LocationColumn); // 検索結果の時だけ入れる
        ListColumns.Columns.Remove(SpaceColumn); // ドライブの一覧の時だけ入れる
        EmptyIcon.Source = Icons.Folder;
        TabStrip.ItemsSource = tabs;

        var settings = SettingsStore.Load();
        settingsSeen = settings.Stamp;
        CheckStorage();
        Width = Math.Clamp(settings.Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(settings.Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        SourceInitialized += (_, _) =>
        {
            // 引き出したタブの窓のように、置き場所が決まっている窓は動かさない
            if (WindowStartupLocation != WindowStartupLocation.CenterScreen) return;
            if (settings.Place is { } place) PutAt(place);
            if (settings.Maximized) WindowState = WindowState.Maximized; // 先に置いたモニターで最大化される
        };
        SidebarColumn.Width = new GridLength(Math.Clamp(settings.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
        ShowBookmarks(settings.Bookmarks);
        ShowSort();
        ShowView(settings.Thumbnails ? ViewMode.Thumbnails : settings.Compact ? ViewMode.Compact : ViewMode.Details);
        DrivesToggle.IsChecked = !settings.DrivesClosed;
        RecentToggle.IsChecked = !settings.RecentClosed;
        RecentFolders.Changed += RecentChanged;
        RecentFolders.Take(settings.Recent);
        ShowRecent();
        TakeColors(settings);
        HiddenBox.IsChecked = showHidden = settings.ShowHidden;

        StateChanged += async (_, _) =>
        {
            if (WindowState == WindowState.Minimized || !staleWhileMinimized) return;
            staleWhileMinimized = false;
            await Reload();
        };
        Loaded += async (_, _) =>
        {
            if (torn is null) RestoreTabs(startFolder, settings);
            else
            {
                tabs.Add(torn);
                TabStrip.SelectedItem = torn;
            }
            CollectCache();
            await ShowDrives();
        };
    }

    // ---- 移動 ----

    int moves; // 移動を始めるたびに増える。待っている間に別の移動が始まったかを見分ける

    async Task<bool> Navigate(string folder, bool record = true, string? select = null)
    {
        moves++;
        var reading = Load(folder);
        var mine = moving = loading;
        var loaded = await reading;
        if (moving == mine) moving = null;
        if (loaded is null) return false;

        // 履歴の行き来(record=false)や今のフォルダの読み直しでは切り替えない。通常の開きだけ既存タブへ切り替える
        if (record && !SamePath(current, folder) && ExistingTab(folder, tab) is { } existing)
        {
            existing.Entries = loaded;
            if (select is not null) existing.Selection = [select];
            TabStrip.SelectedItem = existing;
            RecentFolders.Visit(folder);
            return true;
        }

        if (!SamePath(current, folder))
        {
            tab.Extension = null;
            if (tab.Index?.Covers(folder) != true) tab.DropIndex(); // 検索の文字は残し、移った先でも同じ文字で探す
            if (record)
            {
                tab.Back.Push(current);
                tab.Forward.Clear();
            }
        }
        tab.Folder = folder;
        ShowLocation();
        ShowEntries(loaded, select is null ? [] : [select], select is null ? 0 : null);
        RecentFolders.Visit(folder);
        return true;
    }

    void ShowLocation()
    {
        Title = $"{PlaceName(current)} - PonExplorer";
        Crumbs.ItemsSource = PathText.Crumbs(current).Select(c => new Crumb(c.Name, c.Path)).ToList();
        CrumbScroll.UpdateLayout();
        CrumbScroll.ScrollToRightEnd();
        EndEdit();
        ShowSearch();
        Watch(current);
        ShowPlaces();
        ShowHistory();
        UpButton.IsEnabled = DeepBox.IsEnabled = !AtComputer;
    }

    // 後から始めた読み込みに追い越された時と、失敗した時は null
    async Task<List<Entry>?> Load(string folder)
    {
        loading.Cancel();
        var mine = loading = new CancellationTokenSource();
        StatusText.Text = "読み込み中";
        try
        {
            List<Entry> result;
            bool hidden;
            do
            {
                hidden = showHidden;
                result = await Task.Run(() => Entry.Read(folder, mine.Token, showHidden: hidden));
                if (mine.IsCancellationRequested) return null;
            }
            while (hidden != showHidden); // 読んでいる間に設定が変わった
            ShowMessage(null);
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (mine.IsCancellationRequested) return null;
            ShowMessage(e switch
            {
                UnauthorizedAccessException => $"開く権限がない: {folder}",
                DirectoryNotFoundException => $"フォルダが見つからない: {folder}",
                _ => $"開けない: {folder}\n{e.Message}",
            });
            ShowStatus();
            return null;
        }
    }

    bool showHidden;

    void HiddenBox_Click(object sender, RoutedEventArgs e)
    {
        var show = HiddenBox.IsChecked == true;
        ShowHidden(show);
        UpdateSettings(s => s.ShowHidden = show);
    }

    async void ShowHidden(bool show)
    {
        HiddenBox.IsChecked = show;
        if (show == showHidden) return;
        showHidden = show;
        foreach (var open in tabs) open.DropIndex(); // 隠しファイルの有無が違う控えは使えない
        await Reload();
    }

    async Task Reload()
    {
        // 移動中に今のフォルダを読み直すと、移動のほうが取り消される
        if (current.Length == 0 || moving is not null) return;
        var folder = current;
        var loaded = await Load(folder);
        if (loaded is null || !SamePath(folder, current)) return;
        var (select, offset) = KeptPlace();
        ShowEntries(loaded, select, offset);
    }

    // 検索の控えも捨てて、今のディスクの中身を映す
    async Task Refresh()
    {
        tab.DropIndex();
        await Reload();
    }

    // 戻る・進む・上へ・星は、アドレスバーに打った行き先へ移り終えてから効かせる
    async Task GoBack()
    {
        await leavingAddress;
        if (tab.Back.Count == 0) return;
        var from = current;
        if (!await Navigate(tab.Back.Peek(), false, from)) return;
        tab.Back.Pop();
        tab.Forward.Push(from);
        ShowHistory();
    }

    async Task GoForward()
    {
        await leavingAddress;
        if (tab.Forward.Count == 0) return;
        var from = current;
        if (!await Navigate(tab.Forward.Peek(), false)) return;
        tab.Forward.Pop();
        tab.Back.Push(from);
        ShowHistory();
    }

    void ShowHistory()
    {
        BackButton.IsEnabled = tab.Back.Count > 0;
        ForwardButton.IsEnabled = tab.Forward.Count > 0;
    }

    async Task GoUp()
    {
        await leavingAddress;
        if (!AtComputer) await Navigate(Path.GetDirectoryName(current) ?? PathText.Computer, select: current);
    }

    // ---- 一覧とフィルタ ----

    IEnumerable<Entry> Selected => FileList.SelectedItems.Cast<Entry>();

    // offset が null なら、選んだ行が見える所まで送る
    void ShowEntries(List<Entry> next, IReadOnlyCollection<string> select, double? offset)
    {
        entries = tab.Entries = next;
        if (IsDeep)
        {
            restoring = (select, offset);
            SearchDeep(true);
            return;
        }
        StopSearch();
        ShowFolder(select, offset);
    }

    void ShowFolder(IReadOnlyCollection<string> select, double? offset)
    {
        hits = null;
        ShowChoices(entries.Where(e => !e.IsFolder)
            .GroupBy(e => e.Extension)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new FilterChoice(g.Key, g.Count()))
            .Prepend(new FilterChoice(null, entries.Count))
            .ToList());
        ShowRows(new ListCollectionView(entries) { CustomSort = new EntryComparer(sortColumn, sortDescending), Filter = Matches }, select, offset);
        ShowEmpty();
        ShowStatus();
    }

    void ShowChoices(List<FilterChoice> choices)
    {
        var chosen = choices.Find(c => c.Extension == tab.Extension) ?? choices[0];
        tab.Extension = chosen.Extension;
        updatingFilter = true;
        // 検索の途中経過が届くたびに差し替えると、開いているプルダウンが選びにくい
        if (FilterBox.ItemsSource is not List<FilterChoice> shown || !shown.SequenceEqual(choices)) FilterBox.ItemsSource = choices;
        FilterBox.SelectedItem = chosen;
        updatingFilter = false;
    }

    void ShowRows(ListCollectionView next, IReadOnlyCollection<string> select, double? offset)
    {
        view = next;
        ShowColumns();
        FileList.ItemsSource = view;
        FileList.SelectedItem = null;
        var wanted = select.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = wanted.Count == 0 ? [] : view.Cast<Entry>().Where(e => wanted.Contains(e.FullPath)).ToList();
        foreach (var entry in selected) FileList.SelectedItems.Add(entry);
        if (offset is { } row)
        {
            FileList.UpdateLayout();
            FileList.ScrollTo(row);
            FileList.UpdateLayout(); // ここで確定させないと、直後の読み直しが 0 行目と見なす
        }
        else if (selected.Count > 0) FileList.ScrollIntoView(selected[0]);
    }

    void ShowEmpty()
    {
        var stillSearching = hits is not null && !searchDone;
        EmptyView.Visibility = view is { Count: > 0 } || stillSearching ? Visibility.Collapsed : Visibility.Visible;
        // 検索の文字は移っても残るので、空のフォルダと取り違えないようにする
        EmptyText.Text = hits is null && entries.Count == 0 ? "空のフォルダ"
            : query.IsEmpty ? "見つからない" : $"「{tab.Search.Trim()}」は見つからない";
    }

    bool Matches(object item) => item is Entry entry
        && (tab.Extension is null || !entry.IsFolder && entry.Extension == tab.Extension)
        && query.Matches(entry.Name);

    void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingFilter || FilterBox.SelectedItem is not FilterChoice choice) return;
        tab.Extension = choice.Extension;
        ApplySearch();
    }

    void ShowStatus()
    {
        var shown = view?.Count ?? 0;
        var text = hits is not null ? SearchStatus(hits)
            : tab.Extension is null && query.IsEmpty ?$"{shown} 項目" : $"{shown} 項目を表示(全 {entries.Count} 項目)";
        var count = FileList.SelectedItems.Count;
        if (count > 0)
        {
            text += $"　{count} 個を選択";
            if (Selected.All(e => !e.IsFolder)) text += $"　{PathText.FormatSize(Selected.Sum(e => e.Size))}";
        }
        StatusText.Text = text;
    }

    void ShowMessage(string? text)
    {
        text ??= storageLost;
        MessageText.Text = text ?? "";
        MessageBar.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowStatus();

    void FileList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) FitNameColumn();
    }

    void FitNameColumn() =>
        NameColumn.Width = Math.Max(160, FileList.ActualWidth - ListColumns.Columns.Where(c => c != NameColumn).Sum(c => c.Width) - 28);

    void ShowColumns()
    {
        GridViewColumn[] wanted = AtComputer ? [NameColumn, TypeColumn, SpaceColumn]
            : hits is not null ? [NameColumn, LocationColumn, ModifiedColumn, TypeColumn, SizeColumn]
            : [NameColumn, ModifiedColumn, TypeColumn, SizeColumn];
        if (ListColumns.Columns.SequenceEqual(wanted)) return;
        foreach (var column in ListColumns.Columns.Except(wanted).ToList()) ListColumns.Columns.Remove(column);
        for (var i = 0; i < wanted.Length; i++)
            if (!ListColumns.Columns.Contains(wanted[i])) ListColumns.Columns.Insert(i, wanted[i]);
        FitNameColumn();
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string column }) return;
        sortDescending = column == sortColumn ? !sortDescending : column == "Modified"; // 更新日時は新しい順から始める
        sortColumn = column;
        ShowSort();
        if (hits is not null) SearchDeep(false); // 先頭の件数しか出していないので、全部から選び直す
        else if (view is not null) view.CustomSort = new EntryComparer(sortColumn, sortDescending);
    }

    void ShowSort()
    {
        foreach (var (column, title) in new[] { (NameColumn, "名前"), (LocationColumn, "場所"),(ModifiedColumn, "更新日時"), (TypeColumn, "種類"), (SizeColumn, "サイズ"), (SpaceColumn, "空き容量") })
        {
            var header = (GridViewColumnHeader)column.Header;
            header.Content = title;
            AutomationProperties.SetItemStatus(header, (string)header.Tag != sortColumn ? "" : sortDescending ? "降順" : "昇順");
        }
    }

    // ---- 表示の切り替え ----

    void ShowView(ViewMode next)
    {
        mode = next;
        if (watcher is not null) Watch(current); // 見張る変化の種類が変わる
        ThumbnailButton.IsChecked = mode == ViewMode.Thumbnails;
        DetailsButton.IsChecked = mode == ViewMode.Details;
        CompactButton.IsChecked = mode == ViewMode.Compact;
        FileList.View = mode == ViewMode.Details ? ListColumns : null;
        if (mode == ViewMode.Details)
        {
            FileList.ItemContainerStyle = (Style)FindResource("FileItem");
            FileList.ClearValue(ItemsControl.ItemTemplateSelectorProperty);
            FileList.ClearValue(ItemsControl.ItemsPanelProperty);
            return;
        }
        var kind = mode == ViewMode.Thumbnails ? "Tile" : "Name";
        FileList.ItemContainerStyle = (Style)FindResource(kind + "Item");
        FileList.ItemTemplateSelector = new DriveTemplates((DataTemplate)FindResource(kind), (DataTemplate)FindResource("Drive" + kind));
        FileList.ItemsPanel = (ItemsPanelTemplate)FindResource(kind + "s");
    }

    async void SwitchView(ViewMode next)
    {
        if (next == mode) return;
        var keep = FileList.SelectedItem ?? FileList.TopItem;
        ShowView(next);
        foreach (var other in tabs) other.Offset = 0; // 行数、縦の画素数、横の画素数と、意味が違うので持ち越せない
        FileList.UpdateLayout();
        if (keep is not null) FileList.ScrollIntoView(keep);
        if (mode == ViewMode.Thumbnails) await Reload(); // 他の表示の間に中身の変わったファイルを、古い絵のまま出さない
    }

    void ViewButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchView(sender == ThumbnailButton ? ViewMode.Thumbnails : sender == DetailsButton ? ViewMode.Details : ViewMode.Compact);
        FileList.Focus();
    }

    // 奥へ回すと大きく、手前へ回すと小さくなる
    void FileList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        TurnWheel(e.Delta);
    }

    void TurnWheel(int delta)
    {
        var steps = WheelSteps(ref wheelTurn, delta);
        if (steps != 0) SwitchView((ViewMode)Math.Clamp((int)mode - steps, 0, (int)ViewMode.Compact));
    }

    // 細かく刻むホイールやタッチパッドでは、1 目盛り分たまるまで待つ
    static int WheelSteps(ref int turn, int delta)
    {
        turn = Math.Sign(delta) == -Math.Sign(turn) ? delta : turn + delta;
        var steps = turn / Mouse.MouseWheelDeltaForOneLine;
        turn %= Mouse.MouseWheelDeltaForOneLine;
        return steps;
    }

    // ---- 開く・コピー ----

    async Task Open(Entry entry)
    {
        if (entry.IsFolder) await Navigate(entry.FullPath);
        else await OpenFile(entry.FullPath);
    }

    async Task OpenFile(string path)
    {
        // フォルダへのショートカットを既定の動作に任せると、Windows のエクスプローラーが開く
        if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            && ShortcutTarget(path) is { Length: > 0 } target
            && await Task.Run(() => Directory.Exists(target)))
        {
            await Navigate(target);
            return;
        }
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) });
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { } // ユーザーが確認画面で取り消した
        catch (Exception e) when (e is Win32Exception or FileNotFoundException)
        {
            ShowMessage($"開けない: {path}\n{e.Message}");
        }
    }

    static string? ShortcutTarget(string path)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            return shell.CreateShortcut(path).TargetPath;
        }
        catch (COMException)
        {
            return null;
        }
    }

    async Task OpenSelected()
    {
        var items = Selected.ToList();
        if (items is [var only]) await Open(only);
        else foreach (var file in items.Where(e => !e.IsFolder)) await OpenFile(file.FullPath);
    }

    void CopyText(string text) => UseClipboard(() => Clipboard.SetText(text));

    void UseClipboard(Action action)
    {
        try { action(); }
        catch (COMException) { ShowMessage("クリップボードを使えない。別のアプリが使用中。"); }
    }

    void CopySelected()
    {
        if (FileList.SelectedItems.Count == 0) return;
        var data = CopiedFiles(Selected);
        UseClipboard(() => Clipboard.SetDataObject(data, true));
    }

    void CutSelected()
    {
        if (FileList.SelectedItems.Count == 0) return;
        var data = CopiedFiles(Selected);
        CutFiles.Tag(data);
        UseClipboard(() =>
        {
            Clipboard.SetDataObject(data, true);
            MarkCut(Selected);
        });
    }

    // 他の窓は、クリップボードが変わった知らせで薄くする
    void MarkCut(IEnumerable<Entry> items)
    {
        CutFiles.Mark(items.Select(e => e.FullPath));
        FileList.ShowCut();
    }

    // エクスプローラーに貼ればファイル、文字の欄に貼れば絶対パスになる
    static DataObject CopiedFiles(IEnumerable<Entry> items)
    {
        var paths = items.Select(e => e.FullPath).ToArray();
        var data = new DataObject(DataFormats.FileDrop, paths);
        data.SetText(string.Join(Environment.NewLine, paths));
        return data;
    }

    bool deleting; // 削除の間は、同じ物をもう一度送らない

    async Task DeleteSelected()
    {
        if (deleting) return;
        var paths = Selected.Select(e => e.FullPath).ToList();
        if (paths.Count == 0) return;
        deleting = true;
        try
        {
            await ShellMenu.RecycleAsync(Handle, paths);
            UndoLog.Note(UndoLog.Deleted(paths));
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"削除できない: {e.Message}");
        }
        finally { deleting = false; }
        await Reload();
    }

    void CopyPaths(IEnumerable<Entry> items) => CopyText(string.Join(Environment.NewLine, items.Select(e => e.FullPath)));

    async void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || RowOf<ListViewItem>(e.OriginalSource) is not { DataContext: Entry entry }) return;
        // 1 回目と 2 回目の間に一覧が入れ替わったら、別の物を開いてしまう
        if (firstClicked == entry.FullPath) await OpenClicked(entry, Keyboard.Modifiers);
    }

    async Task OpenClicked(Entry entry, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.Alt) await Open(entry);
        else if (!ShellMenu.ShowProperties(Handle, entry.FullPath)) ShowMessage($"プロパティを開けない: {entry.Name}");
    }

    async void FileList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await OpenSelected();
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            await GoBack();
        }
    }

    // ---- 一覧からのドラッグ ----

    string? firstClicked;

    bool banding; // 今の押し方でドラッグすると、ファイルを運ばずに囲んで選ぶ
    ModifierKeys bandKeys;
    Point bandFrom;
    HashSet<string> bandBefore = [];

    // 行の無い所と、まだ選んでいない行の、名前と絵以外の所から囲める
    void ReadyBand(ListViewItem? row, MouseButtonEventArgs e)
    {
        banding = false;
        if (e.ClickCount > 1 || Inside<ScrollBar>(e.OriginalSource) || Inside<GridViewColumnHeader>(e.OriginalSource)) return;
        if (row is { DataContext: Entry entry } && (row.IsSelected || e.OriginalSource is ShellIcon or Thumbnail
            || OnName(e.OriginalSource, entry, e.GetPosition((IInputElement)e.OriginalSource).X))) return;
        banding = true;
        bandKeys = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
        bandFrom = e.GetPosition(FileList);
        bandBefore = Selected.Select(x => x.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (row is not null) return;
        FileList.Focus();
        if (bandKeys == ModifierKeys.None) FileList.UnselectAll();
    }

    void FileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = RowOf<ListViewItem>(e.OriginalSource);
        ReadyBand(row, e);
        pressedAt = e.GetPosition(this);
        pressedEntry = row?.DataContext as Entry;
        if (e.ClickCount == 1) firstClicked = pressedEntry?.FullPath;
        // 複数選択した行をつかんだ時に、選択が 1 個へ減るのを離すまで待つ
        collapseOnRelease = row is { IsSelected: true } && FileList.SelectedItems.Count > 1
            && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1;
        nameClicked = row is { IsSelected: true } && FileList.SelectedItems.Count == 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1
            && Environment.TickCount64 - activatedAt > 300 // 裏の窓を前に出しただけのクリックでは始めない
            && pressedEntry!.Drive is null && OnName(e.OriginalSource, pressedEntry, e.GetPosition((IInputElement)e.OriginalSource).X);
        // 選択済みの行は Ctrl を押しながらつかむとその場で選択が外れ、運べなくなる。外すのは離すまで待つ
        toggleOnRelease = row is { IsSelected: true } && Keyboard.Modifiers == ModifierKeys.Control && e.ClickCount == 1;
        if (!collapseOnRelease && !toggleOnRelease) return;
        row!.Focus();
        e.Handled = true;
    }

    void FileList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (banding && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!Dragged(e)) return;
            (banding, pressedEntry) = (false, null);
            Band.Begin(FileList, bandFrom, bandBefore, bandKeys);
            Band.MoveTo(e.GetPosition(FileList));
            e.Handled = true;
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed || pressedEntry is null || !Dragged(e) || !Selected.Contains(pressedEntry)) return;
        pressedEntry = null;
        collapseOnRelease = toggleOnRelease = false;
        var data = new DataObject(DataFormats.FileDrop, Selected.Select(x => x.FullPath).ToArray());
        DragDrop.DoDragDrop(FileList, data, DragEffects(Selected.First().FullPath));
        EndDrop();
    }

    // ---- 一覧、ブックマーク、ドライブ、アドレスバーのフォルダへ落とす。タブは MainWindow.Tabs.cs ----

    readonly FolderDrop folderDrop = new();

    void Main_DragOver(object sender, DragEventArgs e)
    {
        var (folder, row) = DropFolder(e);
        OverFolder(e, folder, (FrameworkElement?)row ?? MainPanel, MainPanel);
    }

    void Main_Drop(object sender, DragEventArgs e) => DropInto(e, DropFolder(e).Folder);

    // フォルダの行の上ならその中、他は今のフォルダ
    (string Folder, ListViewItem? Row) DropFolder(DragEventArgs e) =>
        RowOf<ListViewItem>(e.OriginalSource) is { DataContext: Entry { IsFolder: true } entry } row ? (entry.FullPath, row) : (current, null);

    void Drives_DragOver(object sender, DragEventArgs e)
    {
        var row = RowOf<ListBoxItem>(e.OriginalSource);
        OverFolder(e, (row?.DataContext as Place)?.FullPath, row, SidebarPanel);
    }

    void Drives_Drop(object sender, DragEventArgs e) => DropInto(e, (RowOf<ListBoxItem>(e.OriginalSource)?.DataContext as Place)?.FullPath);

    void Address_DragOver(object sender, DragEventArgs e)
    {
        ScrollCrumbs(e.GetPosition(CrumbScroll).X);
        var item = CrumbItem(e);
        var name = item is not null && VisualTreeHelper.GetChild(item, 0) is Panel panel ? panel.Children[0] as FrameworkElement : null;
        OverFolder(e, (item?.DataContext as Crumb)?.FullPath, name, CrumbScroll);
    }

    void Address_Drop(object sender, DragEventArgs e) => DropInto(e, (CrumbItem(e)?.DataContext as Crumb)?.FullPath);

    static ContentPresenter? CrumbItem(DragEventArgs e) => RowOf<ContentPresenter>(e.OriginalSource);

    void Crumbs_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressedAt = e.GetPosition(this);
        pressedCrumb = CrumbAt(e.OriginalSource);
    }

    // ボタンの中の文字は、DataContext がフォルダではなく文字列になっている
    static Crumb? CrumbAt(object source) => Inside<Button>(source) ? RowOf<ContentPresenter>(source)?.DataContext as Crumb : null;

    async void Crumbs_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressedCrumb is null || pressedCrumb.FullPath == PathText.Computer || !Dragged(e)) return;
        var folder = pressedCrumb.FullPath;
        pressedCrumb = null;
        e.Handled = true;
        Mouse.Capture(null); // 押したままのボタンが、離した時にそのフォルダへ移動しないようにする
        // 見張っている間は、その上のフォルダを動かせない
        StopWatching();
        carrying = true;
        try { DragDrop.DoDragDrop(Crumbs, new DataObject(DataFormats.FileDrop, new[] { folder }), DragEffects(folder)); }
        finally { carrying = false; }
        EndDrop();
        await AfterCarry(folder);
    }

    // ドライブを丸ごとコピーさせない。ブックマーク、タブ、ショートカットには使える
    static DragDropEffects DragEffects(string folder) => Path.GetDirectoryName(folder) is null
        ? DragDropEffects.Link
        : DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;

    // 運んだフォルダの中を開いているので、動いたら付いていく
    async Task AfterCarry(string folder)
    {
        // エクスプローラーへ落とした時は、離した後で動き始める
        if (await Task.Run(() => Directory.Exists(folder))) await Task.Delay(500);
        if (!IsLoaded || carrying) return;
        if (await Task.Run(() => Directory.Exists(folder)))
        {
            Watch(current);
            await Reload();
        }
        else if (UndoLog.MovedTo(folder) is { } to) await Follow(folder, to);
        else if (PathText.Within(current, folder) && await Task.Run(() => Existing(folder)) is { } parent) await Navigate(parent);
        else Watch(current);
    }

    static string? Existing(string? folder)
    {
        while (folder is not null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        return folder;
    }

    // from が to へ動いた。その中を開いているタブの行き先を直す
    async Task Follow(string from, string to)
    {
        foreach (var moved in tabs.Where(t => PathText.Within(t.Folder, from)))
        {
            moved.Folder = to + moved.Folder[from.Length..];
            moved.DropIndex();
            if (moved != tab) moved.Entries = null;
        }
        ShowLocation();
        await Reload();
    }

    // 長いパスでは上のフォルダが左へ隠れている。端へ寄せている間は出てくる
    void ScrollCrumbs(double x)
    {
        const double edge = 24;
        if (x < edge) CrumbScroll.ScrollToHorizontalOffset(CrumbScroll.HorizontalOffset - 8);
        else if (x > CrumbScroll.ActualWidth - edge) CrumbScroll.ScrollToHorizontalOffset(CrumbScroll.HorizontalOffset + 8);
    }

    void Folder_DragLeave(object sender, DragEventArgs e) => EndDrop();

    // mark を枠で囲む。スクロールで隠れた分は within の外へはみ出させない
    void OverFolder(DragEventArgs e, string? folder, FrameworkElement? mark, FrameworkElement within)
    {
        e.Handled = true;
        e.Effects = folderDrop.Over(e, folder, Pointer());
        if (e.Effects == DragDropEffects.None || mark is null)
        {
            DropFrame.Visibility = Visibility.Collapsed;
            return;
        }
        var area = mark.TransformToVisual(DropLayer).TransformBounds(new Rect(mark.RenderSize));
        area.Intersect(within.TransformToVisual(DropLayer).TransformBounds(new Rect(within.RenderSize)));
        if (area.IsEmpty) return;
        DropFrame.Margin = new Thickness(area.X, area.Y, 0, 0);
        (DropFrame.Width, DropFrame.Height) = (area.Width, area.Height);
        DropFrame.RadiusX = DropFrame.RadiusY = mark == MainPanel ? 18 : 4;
        DropFrame.Visibility = Visibility.Visible;
    }

    void DropInto(DragEventArgs e, string? folder)
    {
        e.Handled = true;
        DropFrame.Visibility = Visibility.Collapsed;
        Activate(); // 上書きの確認が、渡す側の窓の後ろに隠れないようにする
        e.Effects = folderDrop.Drop(e, folder, Pointer(), Duplicate);
    }

    void EndDrop()
    {
        folderDrop.Leave();
        DropFrame.Visibility = Visibility.Collapsed;
    }

    void FileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (collapseOnRelease && pressedEntry is not null) FileList.SelectedItem = pressedEntry;
        if (toggleOnRelease && pressedEntry is not null) FileList.SelectedItems.Remove(pressedEntry);
        if (nameClicked && pressedEntry is not null) RenameSoon(pressedEntry);
        nameClicked = banding = false;
        collapseOnRelease = toggleOnRelease = false;
        pressedEntry = null;
    }

    bool Dragged(MouseEventArgs e)
    {
        var moved = e.GetPosition(this) - pressedAt;
        return Math.Abs(moved.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(moved.Y) > SystemParameters.MinimumVerticalDragDistance;
    }

    // ---- アドレスバー ----

    string settledAddress = ""; // 開き終えたか、取り消した文字。欄を離れても開き直さない
    Task leavingAddress = Task.CompletedTask;

    void BeginEdit()
    {
        AddressBox.Text = settledAddress = current;
        CrumbScroll.Visibility = Visibility.Hidden;
        AddressBox.Visibility = Visibility.Visible;
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    void EndEdit()
    {
        settledAddress = AddressBox.Text;
        AddressBox.Visibility = Visibility.Collapsed;
        CrumbScroll.Visibility = Visibility.Visible;
    }

    async Task GoTo(string text)
    {
        var path = PathText.Normalize(text, current);
        if (path.Length == 0)
        {
            ShowMessage($"パスとして読めない: {text}");
            return;
        }
        if (await Task.Run(() => File.Exists(path)))
        {
            EndEdit();
            await OpenFile(path);
        }
        else if (await Navigate(path)) FileList.Focus();
    }

    void AddressBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (AddressBox.IsVisible) return;
        BeginEdit();
        e.Handled = true;
    }

    async void AddressBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await GoTo(settledAddress = AddressBox.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ShowMessage(null);
            EndEdit();
            FileList.Focus();
        }
    }

    async void AddressBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var typed = AddressBox.Text == settledAddress ? null : AddressBox.Text;
        EndEdit();
        if (typed is not null) await (leavingAddress = OpenTyped(typed));
    }

    // Enter を押さずに欄を離れた時。ファイルは起動せず、入っているフォルダで選ぶだけにする
    async Task OpenTyped(string text)
    {
        var path = PathText.Normalize(text, current);
        if (path.Length == 0 || SamePath(path, current)) return;
        var mine = ++moves;
        var isFile = await Task.Run(() => File.Exists(path));
        if (mine != moves) return; // 離れるついでに押した行き先を優先する
        var inList = FileList.IsKeyboardFocusWithin;
        var opened = isFile ? await Navigate(Path.GetDirectoryName(path)!, select: path) : await Navigate(path);
        if (opened && inList) FileList.Focus();
    }

    async void Crumb_Click(object sender, RoutedEventArgs e) => await Navigate(((Crumb)((Button)sender).DataContext).FullPath);
    void CopyAddress_Click(object sender, RoutedEventArgs e) => CopyText(current);
    void EditAddress_Click(object sender, RoutedEventArgs e) => BeginEdit();

    async void PasteAndGo_Click(object sender, RoutedEventArgs e)
    {
        var text = "";
        UseClipboard(() => text = Clipboard.GetText());
        if (text.Length > 0) await GoTo(text);
    }

    // ---- ブックマークとドライブ ----

    void ShowBookmarks(List<string> next)
    {
        bookmarks = next;
        BookmarkList.ItemsSource = bookmarks.Select(path => new Place(PlaceName(path), path, BookmarkIcon(path))).ToList();
        BookmarkHint.Visibility = bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPlaces();
    }

    // つながらないネットワークの場所を、絵のためだけに待たない
    static IconKey BookmarkIcon(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || new DriveInfo(path).DriveType == DriveType.Network) return new IconKey(IconKind.Folder, "");
        return Path.GetDirectoryName(path) is null ? new IconKey(IconKind.Drive, "", path) : new IconKey(IconKind.Folder, "", path);
    }

    async Task ShowDrives()
    {
        DriveList.ItemsSource = await Task.Run(() => DriveInfo.GetDrives().Select(drive =>
        {
            var letter = drive.Name.TrimEnd('\\');
            var icon = new IconKey(IconKind.Drive, "", drive.Name);
            try { return new Place(drive.VolumeLabel.Length > 0 ? $"{letter} {drive.VolumeLabel}" : letter, drive.Name, icon); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new Place(letter, drive.Name, icon); }
        }).ToList());
        ShowPlaces();
    }

    // 今いる場所を左側と星に映す
    void ShowPlaces()
    {
        BookmarkList.SelectedItem = BookmarkList.Items.Cast<Place>().FirstOrDefault(p => SamePath(p.FullPath, current));
        RecentList.SelectedItem = RecentList.Items.Cast<Place>().FirstOrDefault(p => SamePath(p.FullPath, current));
        DriveList.SelectedItem = DriveList.Items.Cast<Place>().FirstOrDefault(p => SamePath(p.FullPath, current));
        var marked = BookmarkList.SelectedItem is not null;
        if (marked) StarButton.SetResourceReference(BackgroundProperty, "BoxMark");
        else StarButton.Background = Brushes.Transparent;
        StarButton.ToolTip = marked ? "このフォルダをブックマークから外す" : "このフォルダをブックマークに追加";
    }

    void AddBookmarks(IReadOnlyCollection<string> folders, int index)
    {
        if (folders.Count == 0) return;
        ChangeBookmarks(list =>
        {
            var at = Math.Min(index, list.Count);
            foreach (var folder in folders.Where(f => !list.Exists(b => SamePath(b, f)))) list.Insert(at++, folder);
        });
    }

    void RemoveBookmark(string folder) => ChangeBookmarks(list => list.RemoveAll(b => SamePath(b, folder)));

    void ChangeBookmarks(Action<List<string>> change)
    {
        if (UpdateSettings(s => change(s.Bookmarks)) is { } settings) ShowBookmarks(settings.Bookmarks);
    }

    Settings? UpdateSettings(Action<Settings> change)
    {
        try
        {
            var settings = SettingsStore.Update(change);
            settingsSeen = settings.Stamp;
            return settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"設定を保存できない: {e.Message}");
            return null;
        }
    }

    async void Star_Click(object sender, RoutedEventArgs e)
    {
        await leavingAddress;
        if (current.Length == 0) return;
        if (bookmarks.Exists(b => SamePath(b, current))) RemoveBookmark(current);
        else AddBookmarks([current], bookmarks.Count);
    }

    void Bookmarks_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = RowOf<ListBoxItem>(e.OriginalSource);
        var onRemove = row is not null && OnButton(e.OriginalSource, row);
        // 外すと下の行がポインターの下へ上がってくる。ダブルクリックで 2 つ消さない
        if (onRemove && e.ClickCount > 1) e.Handled = true;
        pressedAt = e.GetPosition(this);
        pressedBookmark = onRemove ? null : row?.DataContext as Place;
    }

    void RemoveBookmark_Click(object sender, RoutedEventArgs e) => RemoveBookmark(((Place)((FrameworkElement)sender).DataContext).FullPath);

    void Bookmarks_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressedBookmark is null || !Dragged(e)) return;
        var data = new DataObject(BookmarkFormat, pressedBookmark.FullPath);
        var row = BookmarkList.ItemContainerGenerator.ContainerFromItem(pressedBookmark) as ListBoxItem;
        pressedBookmark = null;
        if (row is not null) row.Opacity = 0.4;
        DragDrop.DoDragDrop(BookmarkList, data, DragDropEffects.Move);
        if (row is not null) row.Opacity = 1;
        BookmarkDropLine.Visibility = Visibility.Collapsed;
        ShowPlaces();
    }

    void Bookmarks_DragOver(object sender, DragEventArgs e)
    {
        var y = e.GetPosition(BookmarkList).Y;
        ScrollBookmarks(y);
        // フォルダなら並びに加え、ファイルだけならそのブックマークの中へ入れる
        if (folderDrop.OnlyFiles(e))
        {
            Drives_DragOver(sender, e);
            return;
        }
        e.Handled = true;
        e.Effects = DropEffect(e);
        if (e.Effects == DragDropEffects.None) return;
        var line = BookmarkSlot(y).Line - BookmarkDropLine.Height / 2;
        BookmarkDropLine.Margin = new Thickness(4, Math.Clamp(line, 0, Math.Max(0, BookmarkList.ActualHeight - BookmarkDropLine.Height)), 4, 0);
        BookmarkDropLine.Visibility = Visibility.Visible;
    }

    // ブックマーク欄とタブバーで受け取れる物。元のファイルは動かさない
    static DragDropEffects DropEffect(DragEventArgs e) =>
        e.Data.GetDataPresent(BookmarkFormat) ? DragDropEffects.Move
        : !e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.None
        : e.AllowedEffects.HasFlag(DragDropEffects.Link) ? DragDropEffects.Link
        : e.AllowedEffects & DragDropEffects.Copy;

    void Bookmarks_DragLeave(object sender, DragEventArgs e)
    {
        BookmarkDropLine.Visibility = Visibility.Collapsed;
        EndDrop();
    }

    // 落とした時に入る位置と、その目印を引く高さ。行と行の隙間でも決まるよう、行の当たり判定は使わない
    (int Index, double Line) BookmarkSlot(double y)
    {
        var slot = (Index: 0, Line: 0.0);
        for (var i = 0; i < BookmarkList.Items.Count; i++)
        {
            // 画面から遠い行は作られていない
            if (BookmarkList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem row) continue;
            var top = row.TranslatePoint(new Point(), BookmarkList).Y;
            if (y < top + row.ActualHeight / 2) return (i, top);
            slot = (i + 1, top + row.ActualHeight);
        }
        return slot;
    }

    // 欄の上端か下端へ寄せている間は、隠れている行を出す
    void ScrollBookmarks(double y)
    {
        const double edge = 20;
        var up = y < edge;
        if ((!up && y < BookmarkList.ActualHeight - edge) || Environment.TickCount64 - bookmarksScrolledAt < 120) return;
        bookmarksScrolledAt = Environment.TickCount64;
        if (VisualTreeHelper.GetChild(BookmarkList, 0) is not Border { Child: ScrollViewer view }) return;
        if (up) view.LineUp();
        else view.LineDown();
    }

    void Bookmarks_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        BookmarkDropLine.Visibility = Visibility.Collapsed;
        if (folderDrop.OnlyFiles(e))
        {
            Drives_Drop(sender, e);
            return;
        }
        var index = BookmarkSlot(e.GetPosition(BookmarkList).Y).Index;
        if (e.Data.GetData(BookmarkFormat) is string moved) MoveBookmark(moved, index);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddBookmarks(paths.Where(Directory.Exists).ToList(), index);
    }

    void MoveBookmark(string folder, int index)
    {
        var now = bookmarks.FindIndex(b => SamePath(b, folder));
        if (now >= 0 && (index == now || index == now + 1)) return; // 元の場所なら設定を書かない
        ChangeBookmarks(list =>
        {
            var from = list.FindIndex(b => SamePath(b, folder));
            if (from < 0) return;
            list.RemoveAt(from);
            list.Insert(Math.Min(from < index ? index - 1 : index, list.Count), folder);
        });
    }

    // 右クリックで選択が動くと、その場所へ移動したように見える
    void Side_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressedBookmark = RowOf<ListBoxItem>(e.OriginalSource)?.DataContext as Place;
        e.Handled = true;
    }

    async void Side_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        pressedBookmark = null;
        if (RowOf<ListBoxItem>(e.OriginalSource) is { DataContext: Place place } row && !OnButton(e.OriginalSource, row)) await GoToPlace(place);
    }

    async void Side_KeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.FocusedElement as ListBoxItem)?.DataContext is not Place place) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await GoToPlace(place);
        }
        else if (e.Key == Key.Delete && sender == BookmarkList)
        {
            e.Handled = true;
            RemoveBookmark(place.FullPath);
        }
        else if (e.Key == Key.Delete && sender == RecentList)
        {
            e.Handled = true;
            RemoveRecent(place.FullPath);
        }
    }

    async Task GoToPlace(Place place)
    {
        if (!await Navigate(place.FullPath)) ShowPlaces();
    }

    // ---- 窓全体 ----

    async void Back_Click(object sender, RoutedEventArgs e) => await GoBack();
    async void Forward_Click(object sender, RoutedEventArgs e) => await GoForward();
    async void Up_Click(object sender, RoutedEventArgs e) => await GoUp();
    async void Refresh_Click(object sender, RoutedEventArgs e) => await Refresh();

    async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        renameTimer.Stop();
        if (Band.IsActive)
        {
            e.Handled = true;
            if (key == Key.Escape) Band.Cancel();
            return;
        }
        if (TabAction(Keyboard.Modifiers, key) is { } tabAction)
        {
            e.Handled = true;
            tabAction();
            return;
        }
        if (key == Key.Escape && pressedTab is not null)
        {
            e.Handled = true;
            TabStrip.ReleaseMouseCapture(); // ドラッグの取り消し
            return;
        }
        // 一覧が読み直されるとフォーカスが行から外れることがあるので、一覧ではなく窓で受ける
        if (!IsTyping && FileAction(Keyboard.Modifiers, key) is { } fileAction)
        {
            e.Handled = true;
            if (!e.IsRepeat) await fileAction();
            return;
        }
        Func<Task>? action = (Keyboard.Modifiers, key) switch
        {
            (ModifierKeys.Alt, Key.Left) => GoBack,
            (ModifierKeys.Alt, Key.Right) => GoForward,
            (ModifierKeys.Alt, Key.Up) => GoUp,
            (ModifierKeys.None, Key.F5) => Refresh,
            (ModifierKeys.Control, Key.F or Key.E) or (ModifierKeys.None, Key.F3) => () =>
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                return Task.CompletedTask;
            },
            (ModifierKeys.Control, Key.L) or (ModifierKeys.Alt, Key.D) or (ModifierKeys.None, Key.F4) => () =>
            {
                BeginEdit();
                return Task.CompletedTask;
            },
            _ => null,
        };
        if (action is null) return;
        e.Handled = true;
        await action();
    }

    // 文字の欄、左の欄、開いているパネルを操作している間は、一覧のファイルに手を出さない
    bool IsTyping => Keyboard.FocusedElement is TextBoxBase || SidebarPanel.IsKeyboardFocusWithin
        || SettingsPopup.IsOpen || RenamePopup.IsOpen || FilterBox.IsDropDownOpen;

    Func<Task>? FileAction(ModifierKeys modifiers, Key key) => (modifiers, key) switch
    {
        // ドライブを丸ごと消したりコピーしたりさせない
        (ModifierKeys.Control, Key.C or Key.X or Key.V or Key.D) or (ModifierKeys.None, Key.F2 or Key.Delete) when AtComputer =>
            () => Done(() => ShowMessage("ドライブの一覧では使えない。")),
        (ModifierKeys.Control, Key.C) => () => Done(CopySelected),
        (ModifierKeys.Control | ModifierKeys.Shift, Key.C) => () => Done(() =>
        {
            if (FileList.SelectedItems.Count > 0) CopyPaths(Selected);
        }),
        (ModifierKeys.Control, Key.X) => () => Done(CutSelected),
        (ModifierKeys.Control, Key.Z) => Undo,
        (ModifierKeys.Control, Key.V) => () => Done(Paste),
        (ModifierKeys.Control, Key.D) or (ModifierKeys.None, Key.Delete) => DeleteSelected,
        (ModifierKeys.None, Key.F2) => () => Done(RenameSelected),
        _ => null,
    };

    static Task Done(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    async void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        renameTimer.Stop();
        if (e.ChangedButton == MouseButton.Middle) e.Handled = MiddleClick(e.OriginalSource);
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        e.Handled = true;
        await (e.ChangedButton == MouseButton.XButton1 ? GoBack() : GoForward());
    }

    // 別の窓で変えたブックマークと設定を取り込む
    void Window_Activated(object? sender, EventArgs e)
    {
        activatedAt = Environment.TickCount64;
        try
        {
            if (SettingsStore.Stamp == settingsSeen) return;
            TakeSettings();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"設定を読めない: {error.Message}");
        }
    }

    void TakeSettings()
    {
        var saved = SettingsStore.Load();
        settingsSeen = saved.Stamp;
        CheckStorage();
        if (SettingsStore.IsMissing) return; // 読めなかっただけなので、今の見た目を保つ
        if (!saved.Bookmarks.SequenceEqual(bookmarks)) ShowBookmarks(saved.Bookmarks);
        RecentFolders.Take(saved.Recent);
        if (!colorChanged) TakeColors(saved);
        ShowHidden(saved.ShowHidden);
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        RecentFolders.Changed -= RecentChanged;
        watcher?.Dispose();
        renameTimer.Stop();
        loading.Cancel();
        searching.Cancel();
        foreach (var open in tabs) open.DropIndex();
        SaveColor();
        var place = ReadPlace();
        var bounds = WindowState == WindowState.Normal ? new Rect(0, 0, Width, Height) : RestoreBounds;
        UpdateSettings(s =>
        {
            s.SidebarWidth = SidebarColumn.ActualWidth;
            if (!bounds.IsEmpty) (s.Width, s.Height) = (bounds.Width, bounds.Height);
            s.Place = place ?? s.Place;
            s.Maximized = WindowState == WindowState.Maximized;
            s.Thumbnails = mode == ViewMode.Thumbnails;
            s.Compact = mode == ViewMode.Compact;
            s.DrivesClosed = DrivesToggle.IsChecked != true;
            s.RecentClosed = RecentToggle.IsChecked != true;
            s.Recent = RecentFolders.Merge(s.Recent);
            // 一覧を出す前に閉じられた時は、前回のタブを残す
            if (tabs.Count > 0) (s.Tabs, s.ActiveTab) = (tabs.Select(t => t.Folder).ToList(), tabs.IndexOf(tab));
        });
    }

    static T? RowOf<T>(object source) where T : DependencyObject =>
        source as T ?? (source is Visual child ? ItemsControl.ContainerFromElement(null, child) as T : null);

    static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static string PlaceName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;
}
