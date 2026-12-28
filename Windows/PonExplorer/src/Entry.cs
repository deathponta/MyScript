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
    public bool IsHidden { get; init; }

    public string? Drive { get; init; } // ドライブなら "C:\"。名前は「ボリューム名 (C:)」で、パスにはならない
    public string DriveType { get; init; } = "";
    public long Total { get; init; } // ドライブの容量。分からなければ 0。その時の Size は空き容量
    public double Used => Total > 0 ? 1 - (double)Size / Total : 0;
    public string SpaceText => Total > 0 ? $"空き {PathText.FormatSize(Size)} / {PathText.FormatSize(Total)}" : "";
    public string DriveHint => $"{Drive}\n{SpaceText}";

    public string FullPath => Drive ?? Path.Join(Folder, Name);
    public DateTime Modified => ModifiedUtc.ToLocalTime();
    public string Extension => IsFolder ? "" : Path.GetExtension(Name).ToLowerInvariant();
    public string ModifiedText => Drive is null ? Modified.ToString("g") : "";
    public string SizeText => IsFolder ? "" : PathText.Kilobytes(Size);
    public string TypeText => Drive is not null ? DriveType : ShellIcons.TypeName(Extension, IsFolder);
    public IconKey Icon
    {
        get
        {
            if (Drive is not null) return new IconKey(IconKind.Drive, "", Drive);
            var common = new IconKey(IsFolder ? IconKind.Folder : IconKind.File, Extension);
            return HasOwnIcon || ShellIcons.HasOwnIcon(Extension) ? common with { Path = FullPath, Modified = ModifiedUtc, Size = Size } : common;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // フォルダの一覧だけで済ませ、ファイルには 1 つも触らない
    public static List<Entry> Read(string folder, CancellationToken cancel, bool skipLocked = false, bool showHidden = false)
    {
        if (folder == PathText.Computer) return Drives();
        // desktop.ini やごみ箱の実体など、隠しとシステムの両方の印がある物は、標準エクスプローラーと同じくいつも出さない
        const FileAttributes guarded = FileAttributes.Hidden | FileAttributes.System;
        var options = new EnumerationOptions { IgnoreInaccessible = skipLocked, AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden };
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
            IsHidden = found.Attributes.HasFlag(FileAttributes.Hidden),
        }, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry found) => (found.Attributes & guarded) != guarded,
        };
        var entries = new List<Entry>();
        foreach (var entry in rows)
        {
            cancel.ThrowIfCancellationRequested();
            entries.Add(entry);
        }
        return entries;
    }

    // つながらないネットワークドライブや眠っているドライブは待たず、文字だけで出す
    static List<Entry> Drives()
    {
        var drives = DriveInfo.GetDrives();
        var reading = drives.Select(d => Task.Run(() => Describe(d, true))).ToArray();
        Task.WaitAll(reading, 1500);
        return drives.Select((d, i) => reading[i].IsCompletedSuccessfully ? reading[i].Result : Describe(d, false)).ToList();
    }

    static Entry Describe(DriveInfo drive, bool ask)
    {
        var type = drive.DriveType switch
        {
            System.IO.DriveType.Fixed => "ローカル ディスク",
            System.IO.DriveType.Removable => "リムーバブル ディスク",
            System.IO.DriveType.Network => "ネットワーク ドライブ",
            System.IO.DriveType.CDRom => "光学ドライブ",
            _ => "ドライブ",
        };
        var (label, free, total) = ("", 0L, 0L);
        try { if (ask) (label, free, total) = (drive.VolumeLabel, drive.AvailableFreeSpace, drive.TotalSize); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 円盤やカードが入っていない
        return new Entry
        {
            Name = $"{(label.Length > 0 ? label : type)} ({drive.Name.TrimEnd('\\')})",
            Folder = PathText.Computer,
            IsFolder = true,
            ModifiedUtc = default,
            Size = free,
            Total = total,
            Drive = drive.Name,
            DriveType = type,
        };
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
        // ドライブの一覧に出ていない列の順では、逆さに並んで見えるだけになる
        if (a.Drive is not null && column is "Modified" or "Location") return StrCmpLogicalW(a.Drive ?? "", b.Drive ?? "");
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
        if (order == 0) order = StrCmpLogicalW(a.Drive ?? a.Name, b.Drive ?? b.Name);
        if (order == 0) order = string.CompareOrdinal(a.Folder, b.Folder); // 検索では同じ名前が並ぶ
        return descending ? -order : order;
    }
}
