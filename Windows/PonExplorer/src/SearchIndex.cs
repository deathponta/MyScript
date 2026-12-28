using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace PonExplorer;

// 空白で区切った語を全部含む名前に当たる。* か ? を含む語は、名前全体と照合する
sealed class NameQuery(string text)
{
    readonly string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public bool IsEmpty => words.Length == 0;

    public bool Matches(string name)
    {
        foreach (var word in words)
        {
            var hit = word.AsSpan().ContainsAny('*', '?')
                ? FileSystemName.MatchesSimpleExpression(word, name)
                : name.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }
}

// Folder は探す範囲。控えの根か、その下のフォルダ
sealed record SearchRequest(string Folder, NameQuery Query, string? Extension, EntryComparer Order, int Limit);

// Rows は並べ替え済みの先頭 Limit 件。Total は拡張子で絞った後、Found は絞る前の件数
sealed record SearchHits(List<Entry> Rows, int Total, int Found, int Scanned, List<FilterChoice> Extensions);

// フォルダ以下の名前をメモリに控える。ディスクを読むのは最初の 1 回と、変化のあったフォルダだけ。ファイルには書かない
public sealed class SearchIndex : IDisposable
{
    const int Readers = 4;
    const int DirtyLimit = 5000;

    readonly bool showHidden;
    readonly Lock gate = new();
    readonly HashSet<string> dirty = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource stop = new();
    readonly FileSystemWatcher? watcher;
    Dictionary<string, Entry[]> folders = new(StringComparer.OrdinalIgnoreCase);
    Task updating = Task.CompletedTask;
    bool lost;
    volatile bool complete;

    public string Root { get; }
    public bool Complete => complete;
    public Task Walking { get; }

    public bool IsStale
    {
        get { lock (gate) return lost || dirty.Count > 0; }
    }

    // 監視のスレッドから呼ばれる
    public Action? Changed { get; set; }

    public SearchIndex(string root, bool showHidden = false)
    {
        Root = root;
        this.showHidden = showHidden;
        watcher = Watch(root); // 読んでいる間の変化も拾えるよう、先に見張る
        Walking = Task.Run(() =>
        {
            ReadTree([root], folders);
            complete = !stop.IsCancellationRequested;
        });
    }

    public void Dispose()
    {
        stop.Cancel();
        watcher?.Dispose();
    }

    // 読み終えた控えの中のフォルダなら、移っても読み直さずに済む
    public bool Covers(string folder)
    {
        lock (gate) return complete && folders.ContainsKey(folder);
    }

    internal SearchHits Find(SearchRequest request, CancellationToken cancel)
    {
        Entry[][] all;
        var below = Path.Join(request.Folder, @"\");
        lock (gate)
            all = request.Folder.Equals(Root, StringComparison.OrdinalIgnoreCase) ? [.. folders.Values]
                : [.. folders.Where(f => f.Key.Equals(request.Folder, StringComparison.OrdinalIgnoreCase)
                    || f.Key.StartsWith(below, StringComparison.OrdinalIgnoreCase)).Select(f => f.Value)];
        var found = all.AsParallel().WithCancellation(cancel)
            .SelectMany(rows => rows.Where(e => request.Query.Matches(e.Name)))
            .ToArray();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byExtension = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var entry in found)
            if (!entry.IsFolder) CollectionsMarshal.GetValueRefOrAddDefault(byExtension, Path.GetExtension(entry.Name.AsSpan()), out _)++;
        var extensions = counts.Select(c => new FilterChoice(c.Key.ToLowerInvariant(), c.Value))
            .OrderBy(c => c.Extension, StringComparer.Ordinal).ToList();

        var chosen = request.Extension is { } extension
            ? Array.FindAll(found, e => !e.IsFolder && Path.GetExtension(e.Name.AsSpan()).Equals(extension, StringComparison.OrdinalIgnoreCase))
            : found;
        return new SearchHits(First(chosen, request, cancel), chosen.Length, found.Length, all.Sum(rows => rows.Length), extensions);
    }

    // 全部を並べ替えると遅いので、先頭に入る物だけを残しながら 1 回なめる
    static List<Entry> First(Entry[] found, SearchRequest request, CancellationToken cancel)
    {
        var rows = found.ToList();
        if (found.Length > request.Limit)
        {
            var kept = new PriorityQueue<Entry, Entry>(Comparer<Entry>.Create((a, b) => request.Order.Compare(b, a)));
            foreach (var entry in found)
            {
                cancel.ThrowIfCancellationRequested();
                if (kept.Count < request.Limit) kept.Enqueue(entry, entry);
                else kept.EnqueueDequeue(entry, entry);
            }
            rows = kept.UnorderedItems.Select(item => item.Element).ToList();
        }
        rows.Sort(request.Order);
        return rows;
    }

    // 変化のあったフォルダだけを読み直す
    public Task Update()
    {
        lock (gate)
        {
            if (!complete || !updating.IsCompleted || dirty.Count == 0 && !lost) return updating;
            return updating = Task.Run(Apply);
        }
    }

    void Apply()
    {
        List<string> changed;
        bool all;
        lock (gate)
        {
            changed = [.. dirty.OrderBy(folder => folder.Length)];
            all = lost;
            dirty.Clear();
            lost = false;
        }
        if (!all)
        {
            foreach (var folder in changed) Refresh(folder);
            return;
        }
        var fresh = new Dictionary<string, Entry[]>(StringComparer.OrdinalIgnoreCase);
        ReadTree([Root], fresh);
        if (!stop.IsCancellationRequested) lock (gate) folders = fresh;
    }

    void Refresh(string folder)
    {
        Entry[]? before;
        lock (gate)
            if (!folders.TryGetValue(folder, out before)) return;
        var now = Read(folder);
        if (now is null)
        {
            Forget(folder);
            return;
        }
        List<string> added;
        lock (gate)
        {
            folders[folder] = now;
            added = Inside(now).Where(f => !folders.ContainsKey(f)).ToList();
        }
        foreach (var gone in Inside(before).Except(Inside(now), StringComparer.OrdinalIgnoreCase)) Forget(gone);
        ReadTree(added, folders);
    }

    void Forget(string folder)
    {
        var below = Path.Join(folder, @"\");
        lock (gate)
        {
            folders.Remove(folder);
            foreach (var path in folders.Keys.Where(k => k.StartsWith(below, StringComparison.OrdinalIgnoreCase)).ToList()) folders.Remove(path);
        }
    }

    static IEnumerable<string> Inside(Entry[] rows) => rows.Where(e => e.CanDescend).Select(e => e.FullPath);

    // 開けないフォルダは空として扱う。フォルダ自体が無ければ null
    Entry[]? Read(string folder)
    {
        try { return [.. Entry.Read(folder, stop.Token, skipLocked: true, showHidden)]; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return []; }
    }

    void ReadTree(IEnumerable<string> start, Dictionary<string, Entry[]> into)
    {
        var waiting = new Stack<string>(start);
        if (waiting.Count == 0) return;
        var busy = 0;

        void Work()
        {
            while (true)
            {
                string folder;
                lock (waiting)
                {
                    while (waiting.Count == 0 && busy > 0) Monitor.Wait(waiting);
                    if (waiting.Count == 0 || stop.IsCancellationRequested) return;
                    folder = waiting.Pop();
                    busy++;
                }
                var rows = Read(folder);
                if (rows is not null) lock (gate) into[folder] = rows;
                lock (waiting)
                {
                    foreach (var inner in Inside(rows ?? [])) waiting.Push(inner);
                    busy--;
                    Monitor.PulseAll(waiting);
                }
            }
        }

        Task.WaitAll(Enumerable.Range(0, Readers).Select(_ => Task.Factory.StartNew(Work, TaskCreationOptions.LongRunning)).ToArray());
    }

    FileSystemWatcher? Watch(string root)
    {
        FileSystemWatcher? next = null;
        try
        {
            next = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            next.Created += (_, e) => Note(e.FullPath);
            next.Deleted += (_, e) => Note(e.FullPath);
            next.Renamed += (_, e) => Note(e.OldFullPath, e.FullPath);
            next.Error += (_, _) =>
            {
                lock (gate) lost = true;
                Changed?.Invoke();
            };
            next.EnableRaisingEvents = true;
            return next;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            next?.Dispose(); // 監視できない共有フォルダは F5 で更新する
            return null;
        }
    }

    void Note(params ReadOnlySpan<string> paths)
    {
        var noted = false;
        lock (gate)
        {
            foreach (var path in paths)
            {
                noted |= NoteFolder(Path.GetDirectoryName(path));
                noted |= NoteFolder(path);
            }
            if (dirty.Count > DirtyLimit)
            {
                dirty.Clear();
                lost = true;
            }
        }
        if (noted) Changed?.Invoke();
    }

    // 隠しフォルダの中など、控えていない場所の変化は無視する
    bool NoteFolder(string? folder)
    {
        if (folder is null || complete && !folders.ContainsKey(folder)) return false;
        dirty.Add(folder);
        return true;
    }
}
