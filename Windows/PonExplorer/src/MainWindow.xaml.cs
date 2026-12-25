using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PonExplorer;

public sealed record Place(string Name, string FullPath, ImageSource Icon);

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

    static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    readonly DispatcherTimer reloadTimer = new() { Interval = ShortestWait };
    long lastAutoReload;
    bool staleWhileMinimized;
    CancellationTokenSource loading = new();
    FileSystemWatcher? watcher;
    List<string> bookmarks = [];
    List<Entry> entries = [];
    ListCollectionView? view;
    string sortColumn = "Name";
    bool sortDescending;
    bool thumbnails;
    DateTime settingsSeen;
    bool updatingFilter;
    CancellationTokenSource? moving; // 移動のための読み込み。終わったら null
    Point pressedAt;
    Place? pressedBookmark;
    Entry? pressedEntry;
    bool collapseOnRelease;

    string current => tab.Folder;

    // torn は、別の窓から引き出されたタブ。渡された時は前回のタブを復元しない
    public MainWindow(string? startFolder, Tab? torn = null)
    {
        InitializeComponent();
        EmptyIcon.Source = Icons.Folder;
        TabStrip.ItemsSource = tabs;

        var settings = SettingsStore.Load();
        settingsSeen = settings.Stamp;
        Width = Math.Clamp(settings.Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(settings.Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        if (settings.Maximized) WindowState = WindowState.Maximized;
        SidebarColumn.Width = new GridLength(Math.Clamp(settings.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
        ShowBookmarks(settings.Bookmarks);
        ShowSort();
        ShowView(settings.Thumbnails);
        ShowColor(settings.Hue, settings.Vividness);

        reloadTimer.Tick += async (_, _) =>
        {
            reloadTimer.Stop();
            if (WindowState == WindowState.Minimized)
            {
                staleWhileMinimized = true;
                return;
            }
            lastAutoReload = Stopwatch.GetTimestamp();
            await Reload();
        };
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
            await ShowDrives();
        };
    }

    // ---- 移動 ----

    async Task<bool> Navigate(string folder, bool record = true, string? select = null)
    {
        var reading = Load(folder);
        var mine = moving = loading;
        var loaded = await reading;
        if (moving == mine) moving = null;
        if (loaded is null) return false;

        if (!SamePath(current, folder))
        {
            tab.Extension = null;
            if (record)
            {
                tab.Back.Push(current);
                tab.Forward.Clear();
            }
        }
        tab.Folder = folder;
        ShowLocation();
        ShowEntries(loaded, select is null ? [] : [select], select is null ? 0 : null);
        return true;
    }

    void ShowLocation()
    {
        Title = $"{PlaceName(current)} - PonExplorer";
        Crumbs.ItemsSource = PathText.Crumbs(current).Select(c => new Crumb(c.Name, c.Path)).ToList();
        CrumbScroll.UpdateLayout();
        CrumbScroll.ScrollToRightEnd();
        EndEdit();
        Watch(current);
        ShowPlaces();
        ShowHistory();
        UpButton.IsEnabled = Path.GetDirectoryName(current) is not null;
    }

    // 後から始めた読み込みに追い越された時と、失敗した時は null
    async Task<List<Entry>?> Load(string folder)
    {
        loading.Cancel();
        var mine = loading = new CancellationTokenSource();
        StatusText.Text = "読み込み中";
        try
        {
            var result = await Task.Run(() => Entry.Read(folder, mine.Token));
            if (mine.IsCancellationRequested) return null;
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

    async Task Reload()
    {
        // 移動中に今のフォルダを読み直すと、移動のほうが取り消される
        if (current.Length == 0 || moving is not null) return;
        var folder = current;
        var loaded = await Load(folder);
        if (loaded is null || !SamePath(folder, current)) return;
        ShowEntries(loaded, Selected.Select(e => e.FullPath).ToList(), ListScroll?.VerticalOffset ?? 0);
    }

    async Task GoBack()
    {
        if (tab.Back.Count == 0) return;
        var from = current;
        if (!await Navigate(tab.Back.Peek(), false, from)) return;
        tab.Back.Pop();
        tab.Forward.Push(from);
        ShowHistory();
    }

    async Task GoForward()
    {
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
        if (Path.GetDirectoryName(current) is { } parent) await Navigate(parent, select: current);
    }

    void Watch(string folder)
    {
        watcher?.Dispose();
        watcher = null;
        reloadTimer.Stop();
        staleWhileMinimized = false;
        try
        {
            // サイズや日時の変化まで追うと、書き込み中のログなどで読み直しが止まらなくなる
            var next = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
            void Changed() => Dispatcher.BeginInvoke(() =>
            {
                if (watcher == next) ScheduleReload();
            });
            next.Created += (_, _) => Changed();
            next.Deleted += (_, _) => Changed();
            next.Renamed += (_, _) => Changed();
            next.Error += (_, _) => Changed();
            watcher = next;
            next.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 監視できない共有フォルダは F5 で更新する
            watcher?.Dispose();
            watcher = null;
        }
    }

    // 変化が続くフォルダでは待ち時間を倍々に延ばし、ディスクの読み取りを抑える
    void ScheduleReload()
    {
        if (reloadTimer.IsEnabled || staleWhileMinimized) return;
        var busy = lastAutoReload != 0 && Stopwatch.GetElapsedTime(lastAutoReload) < reloadTimer.Interval * 2;
        reloadTimer.Interval = busy ? TimeSpan.FromTicks(Math.Min(reloadTimer.Interval.Ticks * 2, LongestWait.Ticks)) : ShortestWait;
        reloadTimer.Start();
    }

    // ---- 一覧とフィルタ ----

    IEnumerable<Entry> Selected => FileList.SelectedItems.Cast<Entry>();

    ScrollViewer? ListScroll => FileList.Scroll;

    // offset が null なら、選んだ行が見える所まで送る
    void ShowEntries(List<Entry> next, IReadOnlyCollection<string> select, double? offset)
    {
        entries = tab.Entries = next;
        var choices = entries.Where(e => !e.IsFolder)
            .GroupBy(e => e.Extension)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new FilterChoice(g.Key, g.Count()))
            .Prepend(new FilterChoice(null, entries.Count))
            .ToList();
        var chosen = choices.Find(c => c.Extension == tab.Extension) ?? choices[0];
        tab.Extension = chosen.Extension;

        updatingFilter = true;
        FilterBox.ItemsSource = choices;
        FilterBox.SelectedItem = chosen;
        updatingFilter = false;

        view = new ListCollectionView(entries) { CustomSort = new EntryComparer(sortColumn, sortDescending), Filter = Matches };
        FileList.ItemsSource = view;
        FileList.SelectedItem = null;
        var wanted = select.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = view.Cast<Entry>().Where(e => wanted.Contains(e.FullPath)).ToList();
        foreach (var entry in selected) FileList.SelectedItems.Add(entry);
        if (offset is { } row)
        {
            FileList.UpdateLayout();
            ListScroll?.ScrollToVerticalOffset(row);
            FileList.UpdateLayout(); // ここで確定させないと、直後の読み直しが 0 行目と見なす
        }
        else if (selected.Count > 0) FileList.ScrollIntoView(selected[0]);
        EmptyView.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowStatus();
    }

    bool Matches(object item) => tab.Extension is null || item is Entry { IsFolder: false } entry && entry.Extension == tab.Extension;

    void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingFilter || FilterBox.SelectedItem is not FilterChoice choice) return;
        tab.Extension = choice.Extension;
        view?.Refresh();
        ShowStatus();
    }

    void ShowStatus()
    {
        var shown = view?.Count ?? 0;
        var text = tab.Extension is null ? $"{shown} 項目" : $"{shown} 項目を表示(全 {entries.Count} 項目)";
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
        MessageText.Text = text ?? "";
        MessageBar.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowStatus();

    void FileList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        NameColumn.Width = Math.Max(160, e.NewSize.Width - ModifiedColumn.ActualWidth - TypeColumn.ActualWidth - SizeColumn.ActualWidth - 28);
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string column }) return;
        sortDescending = column == sortColumn && !sortDescending;
        sortColumn = column;
        ShowSort();
        if (view is not null) view.CustomSort = new EntryComparer(sortColumn, sortDescending);
    }

    void ShowSort()
    {
        foreach (var (column, title) in new[] { (NameColumn, "名前"), (ModifiedColumn, "更新日時"), (TypeColumn, "種類"), (SizeColumn, "サイズ") })
        {
            var header = (GridViewColumnHeader)column.Header;
            header.Content = (string)header.Tag == sortColumn ? $"{title} {(sortDescending ? "▼" : "▲")}" : title;
        }
    }

    // ---- リストとサムネイルの切り替え ----

    void ShowView(bool asThumbnails)
    {
        thumbnails = asThumbnails;
        ListButton.IsChecked = !thumbnails;
        ThumbnailButton.IsChecked = thumbnails;
        FileList.View = thumbnails ? null : ListColumns;
        FileList.ItemContainerStyle = (Style)FindResource(thumbnails ? "TileItem" : "FileItem");
        if (thumbnails)
        {
            FileList.ItemTemplate = (DataTemplate)FindResource("Tile");
            FileList.ItemsPanel = (ItemsPanelTemplate)FindResource("Tiles");
        }
        else
        {
            FileList.ClearValue(ItemsControl.ItemTemplateProperty);
            FileList.ClearValue(ItemsControl.ItemsPanelProperty);
        }
    }

    void SwitchView(bool asThumbnails)
    {
        if (asThumbnails != thumbnails)
        {
            var keep = FileList.SelectedItem ?? FileList.TopItem;
            ShowView(asThumbnails);
            foreach (var other in tabs) other.Offset = 0; // 行数と画素数で単位が違うので持ち越せない
            FileList.UpdateLayout();
            if (keep is not null) FileList.ScrollIntoView(keep);
        }
        FileList.Focus();
    }

    void ListButton_Click(object sender, RoutedEventArgs e) => SwitchView(false);
    void ThumbnailButton_Click(object sender, RoutedEventArgs e) => SwitchView(true);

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
        var paths = new StringCollection();
        paths.AddRange(Selected.Select(e => e.FullPath).ToArray());
        UseClipboard(() => Clipboard.SetFileDropList(paths));
    }

    void CopySelectedPath()
    {
        if (FileList.SelectedItems.Count > 0) CopyText(string.Join(Environment.NewLine, Selected.Select(e => e.FullPath)));
    }

    async void OpenSelected_Click(object sender, RoutedEventArgs e) => await OpenSelected();
    void CopySelected_Click(object sender, RoutedEventArgs e) => CopySelected();
    void CopySelectedPath_Click(object sender, RoutedEventArgs e) => CopySelectedPath();

    void AddSelectedBookmark_Click(object sender, RoutedEventArgs e) =>
        AddBookmarks(Selected.Where(x => x.IsFolder).Select(x => x.FullPath).ToList(), bookmarks.Count);

    void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (FileList.SelectedItems.Count == 0 || RowOf<ListViewItem>(e.OriginalSource) is null) e.Handled = true;
        AddBookmarkItem.IsEnabled = OpenInTabItem.IsEnabled = Selected.Any(x => x.IsFolder);
    }

    async void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && RowOf<ListViewItem>(e.OriginalSource) is { DataContext: Entry entry }) await Open(entry);
    }

    async void FileList_KeyDown(object sender, KeyEventArgs e)
    {
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await OpenSelected();
        }
        else if (e.Key == Key.C && control)
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) CopySelectedPath();
            else CopySelected();
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            await GoBack();
        }
    }

    // ---- 一覧からのドラッグ ----

    void FileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = RowOf<ListViewItem>(e.OriginalSource);
        pressedAt = e.GetPosition(this);
        pressedEntry = row?.DataContext as Entry;
        // 複数選択した行をつかんだ時に、選択が 1 個へ減るのを離すまで待つ
        collapseOnRelease = row is { IsSelected: true } && FileList.SelectedItems.Count > 1
            && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1;
        if (!collapseOnRelease) return;
        row!.Focus();
        e.Handled = true;
    }

    void FileList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressedEntry is null || !Dragged(e) || !Selected.Contains(pressedEntry)) return;
        pressedEntry = null;
        collapseOnRelease = false;
        var data = new DataObject(DataFormats.FileDrop, Selected.Select(x => x.FullPath).ToArray());
        DragDrop.DoDragDrop(FileList, data, DragDropEffects.Copy | DragDropEffects.Link);
    }

    void FileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (collapseOnRelease && pressedEntry is not null) FileList.SelectedItem = pressedEntry;
        collapseOnRelease = false;
        pressedEntry = null;
    }

    bool Dragged(MouseEventArgs e)
    {
        var moved = e.GetPosition(this) - pressedAt;
        return Math.Abs(moved.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(moved.Y) > SystemParameters.MinimumVerticalDragDistance;
    }

    // ---- アドレスバー ----

    void BeginEdit()
    {
        AddressBox.Text = current;
        CrumbScroll.Visibility = Visibility.Hidden;
        AddressBox.Visibility = Visibility.Visible;
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    void EndEdit()
    {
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
            await GoTo(AddressBox.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ShowMessage(null);
            EndEdit();
            FileList.Focus();
        }
    }

    void AddressBox_LostFocus(object sender, RoutedEventArgs e) => EndEdit();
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
        BookmarkList.ItemsSource = bookmarks.Select(path => new Place(PlaceName(path), path, Icons.Folder)).ToList();
        BookmarkHint.Visibility = bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPlaces();
    }

    async Task ShowDrives()
    {
        DriveList.ItemsSource = await Task.Run(() => DriveInfo.GetDrives().Select(drive =>
        {
            var letter = drive.Name.TrimEnd('\\');
            try { return new Place(drive.VolumeLabel.Length > 0 ? $"{letter} {drive.VolumeLabel}" : letter, drive.Name, Icons.Drive); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new Place(letter, drive.Name, Icons.Drive); }
        }).ToList());
        ShowPlaces();
    }

    // 今いる場所を左側と星に映す
    void ShowPlaces()
    {
        BookmarkList.SelectedItem = BookmarkList.Items.Cast<Place>().FirstOrDefault(p => SamePath(p.FullPath, current));
        DriveList.SelectedItem = DriveList.Items.Cast<Place>().FirstOrDefault(p => SamePath(p.FullPath, current));
        var marked = BookmarkList.SelectedItem is not null;
        StarButton.Background = marked ? (Brush)FindResource("Cherry") : Brushes.Transparent;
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

    void Star_Click(object sender, RoutedEventArgs e)
    {
        if (current.Length == 0) return;
        if (bookmarks.Exists(b => SamePath(b, current))) RemoveBookmark(current);
        else AddBookmarks([current], bookmarks.Count);
    }

    void Bookmarks_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressedAt = e.GetPosition(this);
        pressedBookmark = RowOf<ListBoxItem>(e.OriginalSource)?.DataContext as Place;
    }

    void Bookmarks_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressedBookmark is null || !Dragged(e)) return;
        var data = new DataObject(BookmarkFormat, pressedBookmark.FullPath);
        pressedBookmark = null;
        DragDrop.DoDragDrop(BookmarkList, data, DragDropEffects.Move);
        ShowPlaces();
    }

    void Bookmarks_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = e.Data.GetDataPresent(BookmarkFormat) ? DragDropEffects.Move
            : !e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.None
            : e.AllowedEffects.HasFlag(DragDropEffects.Link) ? DragDropEffects.Link
            : e.AllowedEffects & DragDropEffects.Copy;
    }

    void Bookmarks_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var row = RowOf<ListBoxItem>(e.OriginalSource);
        var index = row is null ? bookmarks.Count : BookmarkList.ItemContainerGenerator.IndexFromContainer(row);
        if (row is not null && e.GetPosition(row).Y > row.ActualHeight / 2) index++;

        if (e.Data.GetData(BookmarkFormat) is string moved) MoveBookmark(moved, index);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddBookmarks(paths.Where(Directory.Exists).ToList(), index);
    }

    void MoveBookmark(string folder, int index) => ChangeBookmarks(list =>
    {
        var from = list.FindIndex(b => SamePath(b, folder));
        if (from < 0) return;
        list.RemoveAt(from);
        list.Insert(Math.Min(from < index ? index - 1 : index, list.Count), folder);
    });

    // 右クリックで選択が動くと、その場所へ移動したように見える
    void Side_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressedBookmark = RowOf<ListBoxItem>(e.OriginalSource)?.DataContext as Place;
        e.Handled = true;
    }

    void Bookmarks_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // キーボードのメニューキーでは CursorLeft が -1 になる
        if (e.CursorLeft < 0) pressedBookmark = (Keyboard.FocusedElement as ListBoxItem)?.DataContext as Place;
        if (pressedBookmark is null) e.Handled = true;
    }

    void CopyBookmarkPath_Click(object sender, RoutedEventArgs e)
    {
        if (pressedBookmark is not null) CopyText(pressedBookmark.FullPath);
    }

    void RemoveBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (pressedBookmark is not null) RemoveBookmark(pressedBookmark.FullPath);
    }

    async void Side_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        pressedBookmark = null;
        if (RowOf<ListBoxItem>(e.OriginalSource)?.DataContext is Place place) await GoToPlace(place);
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
    }

    async Task GoToPlace(Place place)
    {
        if (!await Navigate(place.FullPath)) ShowPlaces();
    }

    // ---- 窓全体 ----

    async void Back_Click(object sender, RoutedEventArgs e) => await GoBack();
    async void Forward_Click(object sender, RoutedEventArgs e) => await GoForward();
    async void Up_Click(object sender, RoutedEventArgs e) => await GoUp();
    async void Refresh_Click(object sender, RoutedEventArgs e) => await Reload();

    async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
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
        Func<Task>? action = (Keyboard.Modifiers, key) switch
        {
            (ModifierKeys.Alt, Key.Left) => GoBack,
            (ModifierKeys.Alt, Key.Right) => GoForward,
            (ModifierKeys.Alt, Key.Up) => GoUp,
            (ModifierKeys.None, Key.F5) => Reload,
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

    async void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) e.Handled = MiddleClick(e.OriginalSource);
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        e.Handled = true;
        await (e.ChangedButton == MouseButton.XButton1 ? GoBack() : GoForward());
    }

    // 別の窓で変えたブックマークと色を取り込む
    void Window_Activated(object? sender, EventArgs e)
    {
        try
        {
            if (SettingsStore.Stamp == settingsSeen) return;
            var saved = SettingsStore.Load();
            settingsSeen = saved.Stamp;
            if (!saved.Bookmarks.SequenceEqual(bookmarks)) ShowBookmarks(saved.Bookmarks);
            if (!colorChanged && (saved.Hue, saved.Vividness) != (hue, vividness)) ShowColor(saved.Hue, saved.Vividness);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"設定を読めない: {error.Message}");
        }
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        watcher?.Dispose();
        loading.Cancel();
        SaveColor();
        var bounds = WindowState == WindowState.Normal ? new Rect(0, 0, Width, Height) : RestoreBounds;
        UpdateSettings(s =>
        {
            s.SidebarWidth = SidebarColumn.ActualWidth;
            if (!bounds.IsEmpty) (s.Width, s.Height) = (bounds.Width, bounds.Height);
            s.Maximized = WindowState == WindowState.Maximized;
            s.Thumbnails = thumbnails;
            // 一覧を出す前に閉じられた時は、前回のタブを残す
            if (tabs.Count > 0) (s.Tabs, s.ActiveTab) = (tabs.Select(t => t.Folder).ToList(), tabs.IndexOf(tab));
        });
    }

    static T? RowOf<T>(object source) where T : DependencyObject =>
        source as T ?? (source is Visual child ? ItemsControl.ContainerFromElement(null, child) as T : null);

    static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static string PlaceName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;
}
