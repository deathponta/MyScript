namespace PonExplorer;

// 最近開いたフォルダ。新しい順。同じプロセスの窓で共通にし、ディスクへ書くのは窓を閉じる時だけ
static class RecentFolders
{
    const int Limit = 10;

    static readonly List<string> visited = [];
    static readonly HashSet<string> removed = new(StringComparer.OrdinalIgnoreCase);
    static List<string> saved = [];

    public static event Action? Changed;

    public static IReadOnlyList<string> Items { get; private set; } = [];

    public static void Take(List<string> fromSettings)
    {
        saved = fromSettings;
        Show();
    }

    public static void Visit(string folder)
    {
        if (folder == PathText.Computer) return;
        visited.RemoveAll(v => Same(v, folder));
        visited.Insert(0, folder);
        if (visited.Count > Limit) visited.RemoveAt(Limit);
        removed.Remove(folder);
        Show();
    }

    public static void Remove(string folder)
    {
        visited.RemoveAll(v => Same(v, folder));
        removed.Add(folder);
        Show();
    }

    // 件数の都合で出していない分も外す
    public static void Clear()
    {
        removed.UnionWith(visited.Concat(saved));
        visited.Clear();
        Show();
    }

    // 別に起動した PonExplorer が書いた分も残す
    public static List<string> Merge(List<string> other) => visited.Concat(other.Where(f => !removed.Contains(f)))
        .Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).Take(Limit).ToList();

    static void Show()
    {
        var next = Merge(saved);
        if (next.SequenceEqual(Items)) return;
        Items = next;
        Changed?.Invoke();
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
