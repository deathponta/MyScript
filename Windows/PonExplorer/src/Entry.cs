using System.ComponentModel;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace PonExplorer;

public sealed class Entry : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public required string Folder { get; init; }
    public required bool IsFolder { get; init; }
    public required DateTime ModifiedUtc { get; set; }
    public long Size { get; set; }
    public bool CanDescend { get; init; } // リンクの先へは入らない。輪になっていると終わらなくなる

    public bool HasOwnIcon { get; init; }

    public string FullPath => Path.Join(Folder, Name);
    public DateTime Modified => ModifiedUtc.ToLocalTime();
    public string Extension => IsFolder ? "" : Path.GetExtension(Name).ToLowerInvariant();
    public string ModifiedText => Modified.ToString("g");
    public string SizeText => IsFolder ? "" : PathText.Kilobytes(Size);
    public string TypeText => ShellIcons.TypeName(Extension, IsFolder);
    public IconKey Icon
    {
        get
        {
            var common = new IconKey(IsFolder ? IconKind.Folder : IconKind.File, Extension);
            return HasOwnIcon || ShellIcons.HasOwnIcon(Extension) ? common with { Path = FullPath, Modified = ModifiedUtc, Size = Size } : common;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // フォルダの一覧だけで済ませ、ファイルには 1 つも触らない
    public static List<Entry> Read(string folder, CancellationToken cancel, bool skipLocked = false)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = skipLocked, AttributesToSkip = FileAttributes.Hidden };
        var rows = new FileSystemEnumerable<Entry>(folder, (ref FileSystemEntry found) => new Entry
        {
            Name = found.FileName.ToString(),
            Folder = folder,
            IsFolder = found.IsDirectory,
            ModifiedUtc = found.LastWriteTimeUtc.UtcDateTime,
            Size = found.IsDirectory ? 0 : found.Length,
            CanDescend = found.IsDirectory && !found.Attributes.HasFlag(FileAttributes.ReparsePoint),
            // Windows は、絵を変えたフォルダに読み取り専用かシステムの印を付ける。リンクには矢印が要る
            HasOwnIcon = (found.Attributes & (found.IsDirectory ? FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.ReparsePoint : FileAttributes.ReparsePoint)) != 0,
        }, options);
        var entries = new List<Entry>();
        foreach (var entry in rows)
        {
            cancel.ThrowIfCancellationRequested();
            entries.Add(entry);
        }
        return entries;
    }

    // 今の更新日時とサイズ。ファイルが無ければ null
    public static (DateTime Modified, long Size)? StampOf(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Update((DateTime Modified, long Size) stamp)
    {
        if (stamp == (ModifiedUtc, Size)) return;
        (ModifiedUtc, Size) = stamp;
        PropertyChanged?.Invoke(this, new(null));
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
        // 新しい順では、最新のファイルを一番上に出す
        if (a.IsFolder != b.IsFolder) return a.IsFolder == (column == "Modified" && descending) ? 1 : -1;
        var order = column switch
        {
            "Modified" => a.ModifiedUtc.CompareTo(b.ModifiedUtc),
            "Location" => StrCmpLogicalW(a.Folder, b.Folder),
            "Type" => StrCmpLogicalW(a.TypeText, b.TypeText),
            "Size" => a.Size.CompareTo(b.Size),
            _ => 0,
        };
        if (order == 0) order = StrCmpLogicalW(a.Name, b.Name);
        if (order == 0) order = string.CompareOrdinal(a.Folder, b.Folder); // 検索では同じ名前が並ぶ
        return descending ? -order : order;
    }
}
