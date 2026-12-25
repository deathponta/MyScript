using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace PonExplorer;

public sealed class Entry
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsFolder { get; init; }
    public required DateTime Modified { get; init; }
    public long Size { get; init; }

    public string Extension => IsFolder ? "" : Path.GetExtension(Name).ToLowerInvariant();
    public string ModifiedText => Modified.ToString("yyyy/MM/dd HH:mm");
    public string SizeText => IsFolder ? "" : PathText.FormatSize(Size);
    public string TypeText => IsFolder ? "フォルダ" : Extension.Length > 1 ? Extension[1..].ToUpperInvariant() : "拡張子なし";
    public ImageSource Icon => IsFolder ? Icons.Folder : Icons.ForExtension(Extension);

    public static List<Entry> Read(string folder, CancellationToken cancel)
    {
        var entries = new List<Entry>();
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden };
        foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            cancel.ThrowIfCancellationRequested();
            var file = info as FileInfo;
            entries.Add(new Entry
            {
                Name = info.Name,
                FullPath = info.FullName,
                IsFolder = file is null,
                Modified = info.LastWriteTime,
                Size = file is null ? 0 : SizeOf(file),
            });
        }
        return entries;
    }

    static long SizeOf(FileInfo file)
    {
        try { return file.Length; }
        catch (IOException) { return 0; } // 一覧の取得中に消えたファイル
    }
}

sealed class EntryComparer(string column, bool descending) : IComparer<Entry>, System.Collections.IComparer
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int StrCmpLogicalW(string a, string b);

    public int Compare(object? a, object? b) => Compare(a as Entry, b as Entry);

    public int Compare(Entry? a, Entry? b)
    {
        if (a is null || b is null) return 0;
        if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
        var order = column switch
        {
            "Modified" => a.Modified.CompareTo(b.Modified),
            "Type" => string.CompareOrdinal(a.TypeText, b.TypeText),
            "Size" => a.Size.CompareTo(b.Size),
            _ => 0,
        };
        if (order == 0) order = StrCmpLogicalW(a.Name, b.Name);
        return descending ? -order : order;
    }
}
