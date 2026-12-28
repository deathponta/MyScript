using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace PonExplorer;

// 変化が続く間は待ち時間を倍々に延ばし、ディスクの読み取りを抑える
sealed class QuietTimer
{
    static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);

    readonly DispatcherTimer timer = new() { Interval = Shortest };
    long last;

    public QuietTimer(Action action) => timer.Tick += (_, _) =>
    {
        timer.Stop();
        last = Stopwatch.GetTimestamp();
        action();
    };

    public void Schedule()
    {
        if (timer.IsEnabled) return;
        var busy = last != 0 && Stopwatch.GetElapsedTime(last) < timer.Interval * 2;
        timer.Interval = busy ? TimeSpan.FromTicks(Math.Min(timer.Interval.Ticks * 2, Longest.Ticks)) : Shortest;
        timer.Start();
    }

    public void Stop() => timer.Stop();
}

public partial class MainWindow
{
    static readonly TimeSpan WriteSettles = TimeSpan.FromMilliseconds(500);
    const int TouchedLimit = 100; // これより多ければ、1 個ずつ調べるより一覧を読み直すほうが軽い

    readonly QuietTimer reloadTimer;
    readonly ConcurrentDictionary<string, long> touched = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer touchedTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    volatile bool watchingTouched;
    bool staleWhileMinimized;
    FileSystemWatcher? watcher;
    bool carrying; // アドレスバーのフォルダを運んでいる間は見張らない

    // サイズや日時の変化は、絵を出している時だけ追う
    NotifyFilters WatchedChanges => NotifyFilters.FileName | NotifyFilters.DirectoryName
        | (mode == ViewMode.Thumbnails ? NotifyFilters.LastWrite | NotifyFilters.Size : 0);

    void StopWatching()
    {
        watcher?.Dispose();
        watcher = null;
        reloadTimer.Stop();
    }

    void Watch(string folder)
    {
        StopWatching();
        touched.Clear();
        staleWhileMinimized = false;
        if (carrying || AtComputer) return;
        try
        {
            var next = new FileSystemWatcher(folder) { NotifyFilter = WatchedChanges };
            void Changed() => Dispatcher.BeginInvoke(() =>
            {
                if (watcher == next) ScheduleReload();
            });
            next.Created += (_, _) => Changed();
            next.Deleted += (_, _) => Changed();
            next.Renamed += (_, _) => Changed();
            next.Error += (_, _) => Changed();
            next.Changed += (_, e) => NoteChange(e.FullPath);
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

    void ScheduleReload()
    {
        if (!staleWhileMinimized) reloadTimer.Schedule();
    }

    async void AutoReload()
    {
        if (WindowState == WindowState.Minimized) staleWhileMinimized = true;
        else await Reload();
    }

    // 中身の変わったファイル。どのスレッドから呼んでもよい
    public void NoteChange(string path)
    {
        touched[path] = Stopwatch.GetTimestamp();
        if (watchingTouched) return;
        watchingTouched = true;
        Dispatcher.BeginInvoke(touchedTimer.Start);
    }

    // 書き込みが止まったファイルのサイズと日時を取り直す。変わっていれば、表示中のコマが絵を作り直す
    async void TouchedTimer_Tick(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            touched.Clear();
            staleWhileMinimized = true;
        }
        var settled = touched.Where(t => Stopwatch.GetElapsedTime(t.Value) >= WriteSettles).Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in settled) touched.TryRemove(path, out _);
        watchingTouched = false;
        if (touched.IsEmpty) touchedTimer.Stop();
        else watchingTouched = true;

        if (settled.Count > TouchedLimit) ScheduleReload();
        else if (settled.Count > 0)
        {
            var rows = Rows.Where(row => !row.IsFolder && settled.Contains(row.FullPath)).ToList();
            var stamps = await Task.Run(() => rows.ConvertAll(row => Entry.StampOf(row.FullPath)));
            foreach (var (row, stamp) in rows.Zip(stamps))
                if (stamp is { } now) row.Update(now);
        }
    }
}
