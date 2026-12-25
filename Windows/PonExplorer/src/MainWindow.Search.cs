using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace PonExplorer;

public partial class MainWindow
{
    const int ShownLimit = 5000;
    static readonly TimeSpan ProgressWait = TimeSpan.FromMilliseconds(200);

    readonly QuietTimer searchTimer;
    CancellationTokenSource searching = new();
    NameQuery query = new("");
    SearchHits? hits; // サブフォルダも探した結果を出している時だけある
    bool searchDone;
    bool updatingSearch;
    (IReadOnlyCollection<string> Select, double? Offset)? restoring; // 結果が出たら戻す選択とスクロール位置

    bool IsDeep => !query.IsEmpty && DeepBox.IsChecked == true;

    IReadOnlyList<Entry> Rows => hits?.Rows ?? entries;

    (IReadOnlyCollection<string> Select, double? Offset) KeptPlace() =>
        restoring ?? (Selected.Select(e => e.FullPath).ToList(), ListScroll?.VerticalOffset ?? 0);

    // 入力欄をタブの検索語に合わせる
    void ShowSearch()
    {
        updatingSearch = true;
        SearchBox.Text = tab.Search;
        updatingSearch = false;
        query = new NameQuery(tab.Search);
        ShowSearchHint();
    }

    void ShowSearchHint()
    {
        SearchHint.Visibility = tab.Search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = tab.Search.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ApplySearch()
    {
        var wasDeep = hits is not null || restoring is not null;
        query = new NameQuery(tab.Search);
        ShowSearchHint();
        if (IsDeep)
        {
            restoring = (KeptPlace().Select, 0);
            SearchDeep(false);
            return;
        }
        StopSearch();
        if (wasDeep) ShowFolder(Selected.Select(e => e.FullPath).ToList(), 0);
        else
        {
            view?.Refresh();
            ListScroll?.ScrollToTop();
            ShowEmpty();
            ShowStatus();
        }
    }

    // 途中まで読んだ控えは捨てる。残すと、見ていない間もディスクを読み続ける
    void StopSearch()
    {
        searching.Cancel();
        searchTimer.Stop();
        restoring = null;
        if (tab.Index is { Complete: false }) tab.DropIndex();
    }

    // update は、変化のあったフォルダを読み直してから探す
    async void SearchDeep(bool update)
    {
        searching.Cancel();
        var mine = searching = new CancellationTokenSource();
        var index = tab.Index ??= new SearchIndex(current);
        index.Changed = () => Dispatcher.BeginInvoke(() =>
        {
            if (tab.Index == index && IsDeep && !staleWhileMinimized) searchTimer.Schedule();
        });
        var request = new SearchRequest(query, tab.Extension, new EntryComparer(sortColumn, sortDescending), ShownLimit);
        try
        {
            if (update) await index.Update();
            while (!mine.IsCancellationRequested)
            {
                var done = index.Complete;
                var started = Stopwatch.GetTimestamp();
                var found = await Task.Run(() => index.Find(request, mine.Token), mine.Token);
                if (mine.IsCancellationRequested) return;
                ShowHits(found, done);
                if (done)
                {
                    if (index.IsStale) searchTimer.Schedule(); // 読んでいる間に変化があった
                    return;
                }
                // 読み終わるまで途中経過を出す。探し直しが重くなるほど間隔を空ける
                var pause = Stopwatch.GetElapsedTime(started) * 5;
                await Task.WhenAny(index.Walking, Task.Delay(pause > ProgressWait ? pause : ProgressWait, mine.Token));
            }
        }
        catch (OperationCanceledException) { }
    }

    void AutoSearch()
    {
        if (WindowState == WindowState.Minimized) staleWhileMinimized = true;
        else if (IsDeep) SearchDeep(true);
    }

    void ShowHits(SearchHits found, bool done)
    {
        var same = hits is not null && hits.Rows.SequenceEqual(found.Rows);
        var (select, offset) = KeptPlace();
        hits = found;
        searchDone = done;
        ((RelativeFolder)FindResource("RelativeFolder")).Root = current;
        var choices = found.Extensions.Prepend(new FilterChoice(null, found.Found)).ToList();
        if (tab.Extension is not null && !choices.Exists(c => c.Extension == tab.Extension)) choices.Add(new FilterChoice(tab.Extension, 0));
        ShowChoices(choices);
        if (!same) ShowRows(new ListCollectionView(found.Rows), select, offset);
        ShowEmpty();
        ShowStatus();
        if (done || found.Rows.Count > 0) restoring = null;
    }

    string SearchStatus(SearchHits found)
    {
        var text = searchDone ? $"{found.Total:N0} 件見つかった({found.Scanned:N0} 件の中から)" : $"検索中　{found.Total:N0} 件({found.Scanned:N0} 件まで確認)";
        return found.Total > found.Rows.Count ? $"{text}　先頭の {found.Rows.Count:N0} 件を表示" : text;
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingSearch) return;
        tab.Search = SearchBox.Text;
        ApplySearch();
    }

    void DeepBox_Click(object sender, RoutedEventArgs e)
    {
        if (DeepBox.IsChecked != true)
        {
            searching.Cancel();
            foreach (var other in tabs) other.DropIndex();
        }
        ApplySearch();
    }

    void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SearchBox.Clear();
            FileList.Focus();
        }
        else if (e.Key is Key.Enter or Key.Down) FocusRow();
        else return;
        e.Handled = true;
    }

    void FocusRow()
    {
        if (FileList.Items.Count == 0) return;
        if (FileList.SelectedItem is null) FileList.SelectedIndex = 0;
        FileList.ScrollIntoView(FileList.SelectedItem);
        FileList.UpdateLayout();
        (FileList.ItemContainerGenerator.ContainerFromItem(FileList.SelectedItem) as ListViewItem)?.Focus();
    }

    async void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not Entry entry) return;
        tab.Search = "";
        await Navigate(entry.Folder, select: entry.FullPath);
    }
}

// 検索結果の「場所」。探し始めたフォルダからの道のりだけを出す
public sealed class RelativeFolder : IValueConverter
{
    public string Root { get; set; } = "";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Path.GetRelativePath(Root, (string)value) is not "." and var inner ? inner : "このフォルダ";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
