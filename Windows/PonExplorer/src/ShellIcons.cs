using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PonExplorer;

// 一覧と左側の欄に出す、Windows に登録されたアイコン。描かれる時に初めて頼む
public sealed class ShellIcon : FrameworkElement
{
    // 中身が変わったら描き直すための目印
    public static readonly DependencyProperty StampProperty = DependencyProperty.Register(nameof(Stamp), typeof(DateTime), typeof(ShellIcon),
        new FrameworkPropertyMetadata(default(DateTime), FrameworkPropertyMetadataOptions.AffectsRender));

    readonly IconRequester icons;

    public ShellIcon()
    {
        icons = new IconRequester(this);
        DataContextChanged += (_, _) => InvalidateVisual();
    }

    public DateTime Stamp
    {
        get => (DateTime)GetValue(StampProperty);
        set => SetValue(StampProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext switch { Entry entry => entry.Icon, Place place => place.Icon, _ => (IconKey?)null } is { } key)
            icons.Draw(dc, key, ActualWidth);
    }
}

// Path が空なら、種類ごとに決まった絵。空でなければ、その物に固有の絵
public readonly record struct IconKey(IconKind Kind, string Extension, string Path = "", DateTime Modified = default, long Size = 0)
{
    // 固有の絵が届くまで出しておく絵
    public IconKey Common() => new(Kind, Extension);
}

public enum IconKind { File, Folder, Drive }

// 画面から外れた部品の分は、順番が来ても読まない
sealed class IconRequester
{
    readonly FrameworkElement owner;
    readonly HashSet<(IconKey, int)> asked = [];
    volatile bool gone;

    public IconRequester(FrameworkElement owner)
    {
        this.owner = owner;
        owner.Unloaded += (_, _) =>
        {
            gone = true;
            asked.Clear();
        };
        owner.Loaded += (_, _) =>
        {
            if (gone) owner.InvalidateVisual();
            gone = false;
        };
    }

    public bool Gone => gone;

    public void Draw(DrawingContext dc, IconKey key, double side)
    {
        var scale = VisualTreeHelper.GetDpi(owner).DpiScaleX;
        var pixels = (int)Math.Round(side * scale);
        if (pixels <= 0) return;
        if (Find(key, pixels) is not { } picture) return;
        double width = picture.PixelWidth / scale, height = picture.PixelHeight / scale;
        dc.DrawImage(picture, new Rect(Snap((owner.ActualWidth - width) / 2), Snap((owner.ActualHeight - height) / 2), width, height));

        // 画素の境目に合わせないと、小さいアイコンがぼやける
        double Snap(double at) => Math.Round(at * scale) / scale;
    }

    BitmapSource? Find(IconKey key, int pixels)
    {
        if (ShellIcons.Get(key, pixels) is { } own) return own;
        var common = key.Common();
        var shown = ShellIcons.Get(common, pixels);
        if (shown is null && asked.Add((common, pixels))) ShellIcons.Ask(common, pixels, this);
        if (key != common && asked.Add((key, pixels))) ShellIcons.Ask(key, pixels, this);
        return shown;
    }

    public System.Windows.Threading.Dispatcher Dispatcher => owner.Dispatcher;

    public void Ready() => owner.InvalidateVisual();
}

// 種類ごとの絵は拡張子につき 1 回だけ取る。exe のように 1 つずつ違う物は、見えている分だけを裏で読む
static class ShellIcons
{
    const int KeepCount = 2000;

    static readonly string[] OwnIcon = [".exe", ".ico", ".lnk", ".url", ".cur", ".ani", ".scr", ".appref-ms", ".website", ".library-ms"];
    static readonly string[] Arrowed = [".lnk", ".url", ".appref-ms", ".website", ".pif"];

    static readonly ConcurrentDictionary<(IconKey, int), BitmapSource> Found = [];
    static readonly ConcurrentDictionary<(int Index, bool Arrow, int Pixels), BitmapSource> Pictures = [];
    static readonly ConcurrentDictionary<string, string> TypeNames = [];

    // つながらない場所を指すショートカットで詰まっても、種類ごとの絵は出るように分ける
    static readonly Lazy<BlockingCollection<Action>> CommonQueue = new(() => Start("Icons")), OwnQueue = new(() => Start("Own icons"));

    public static bool HasOwnIcon(string extension) => OwnIcon.Contains(extension);

    public static BitmapSource? Get(IconKey key, int pixels) => Found.GetValueOrDefault((key, pixels));

    public static void Ask(IconKey key, int pixels, IconRequester by)
    {
        var ui = by.Dispatcher;
        (key.Path.Length == 0 ? CommonQueue : OwnQueue).Value.Add(() =>
        {
            if (by.Gone) return;
            if (Get(key, pixels) is null)
            {
                // 取れなかった事は控えない。次に描く時にもう一度頼む
                if (Read(key, pixels) is not { } picture) return;
                if (Found.Count >= KeepCount)
                {
                    Found.Clear();
                    Pictures.Clear();
                }
                Found[(key, pixels)] = picture;
            }
            ui.BeginInvoke(by.Ready);
        });
    }

    // Windows と同じ種類の名前。登録を引くだけで、ファイルには触らない
    public static string TypeName(string extension, bool folder) => TypeNames.GetOrAdd(folder ? "/" : extension, _ =>
    {
        var info = new FileInfoResult();
        SHGetFileInfo("x" + extension, folder ? FileAttributes.Directory : FileAttributes.Normal, ref info, Marshal.SizeOf<FileInfoResult>(), WantTypeName | ByAttributes);
        return info.TypeName is { Length: > 0 } name ? name : folder ? "ファイル フォルダー" : "ファイル";
    });

    // Windows の側の用意が済む前に別のスレッドから聞くと、失敗が返る
    static readonly Lazy<int?> Prepared = new(() => IndexOf(new IconKey(IconKind.Folder, "")));

    static BlockingCollection<Action> Start(string name)
    {
        var queue = new BlockingCollection<Action>();
        var worker = new Thread(() =>
        {
            _ = Prepared.Value;
            foreach (var job in queue.GetConsumingEnumerable()) job();
        })
        {
            IsBackground = true, Name = name, Priority = ThreadPriority.BelowNormal,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return queue;
    }

    static BitmapSource? Read(IconKey key, int pixels)
    {
        try
        {
            var arrow = Arrowed.Contains(key.Extension) || key.Path.Length > 0 && key.Kind != IconKind.Drive && IsLink(key);
            if (IndexOf(key) is not { } index) return null;
            // ファイルが上書きされると、同じ番号のまま絵だけが入れ替わる
            var changes = key.Kind == IconKind.File && key.Path.Length > 0;
            if (!changes && Pictures.TryGetValue((index, arrow, pixels), out var known)) return known;
            var picture = Picture(index, arrow, pixels);
            if (picture is not null) Pictures[(index, arrow, pixels)] = picture;
            return picture;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            return null;
        }
    }

    static bool IsLink(IconKey key) => (key.Kind == IconKind.Folder ? new DirectoryInfo(key.Path) : (FileSystemInfo)new FileInfo(key.Path)).LinkTarget is not null;

    static int? IndexOf(IconKey key)
    {
        var info = new FileInfoResult();
        var size = Marshal.SizeOf<FileInfoResult>();
        if (key.Path.Length > 0)
        {
            // クラウドにしか無いファイルは、絵のためだけにダウンロードさせない
            if (key.Kind == IconKind.File && (!HasOwnIcon(key.Extension) || IsRemote(File.GetAttributes(key.Path)))) return IndexOf(key.Common());
            return SHGetFileInfo(key.Path, 0, ref info, size, WantIndex) == 0 ? null : info.Index;
        }
        if (key.Kind == IconKind.Drive)
        {
            var stock = new StockIcon { Size = Marshal.SizeOf<StockIcon>() };
            return SHGetStockIconInfo(FixedDrive, WantIndex, ref stock) == 0 ? stock.Index : null;
        }
        var attributes = key.Kind == IconKind.Folder ? FileAttributes.Directory : FileAttributes.Normal;
        return SHGetFileInfo("x" + key.Extension, attributes, ref info, size, WantIndex | ByAttributes) == 0 ? null : info.Index;
    }

    static bool IsRemote(FileAttributes attributes) => (attributes & (FileAttributes.Offline | Thumbnails.RecallOnDataAccess)) != 0;

    static BitmapSource? Picture(int index, bool arrow, int pixels)
    {
        var overlay = arrow ? SHGetIconOverlayIndex(null, LinkOverlay) : 0;
        var flags = overlay > 0 ? overlay << 8 : 0;
        foreach (var list in new[] { SmallList, LargeList, ExtraLargeList })
            if (Draw(list, index, flags) is { } picture && picture.PixelWidth >= pixels) return Shrink(picture, pixels);

        // 256 の絵が無い物は、左上に小さく描かれて返ってくる
        var middle = Draw(ExtraLargeList, index, flags);
        if (Draw(JumboList, index, 0) is not { } plain || middle is null || OnlyCorner(plain, middle.PixelWidth)) return middle;
        return Draw(JumboList, index, flags) is { } jumbo ? Shrink(jumbo, pixels) : middle;
    }

    static BitmapSource? Draw(int size, int index, int flags)
    {
        if (SHGetImageList(size, ImageListId, out var list) != 0) return null;
        try
        {
            // 2 本のスレッドから使う。.NET の COM の包みは、作ったスレッドでしか使えない
            var slot = Marshal.ReadIntPtr(Marshal.ReadIntPtr(list), GetIconSlot * IntPtr.Size);
            var getIcon = Marshal.GetDelegateForFunctionPointer<GetIconMethod>(slot);
            if (getIcon(list, index, flags | Transparent, out var icon) != 0 || icon == IntPtr.Zero) return null;
            try
            {
                var picture = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                picture.Freeze();
                return picture;
            }
            finally
            {
                DestroyIcon(icon);
            }
        }
        finally
        {
            Marshal.Release(list);
        }
    }

    static bool OnlyCorner(BitmapSource picture, int corner)
    {
        int width = picture.PixelWidth, height = picture.PixelHeight;
        var pixels = new byte[width * height * 4];
        new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, width * 4, 0);
        for (var y = 0; y < height; y++)
            for (var x = y < corner ? corner : 0; x < width; x++)
                if (pixels[(y * width + x) * 4 + 3] != 0) return false;
        return true;
    }

    static BitmapSource Shrink(BitmapSource picture, int pixels)
    {
        if (picture.PixelWidth <= pixels) return picture;
        var scale = (double)pixels / picture.PixelWidth;
        var small = new CachedBitmap(new TransformedBitmap(picture, new ScaleTransform(scale, scale)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        small.Freeze();
        return small;
    }

    const int LargeList = 0, SmallList = 1, ExtraLargeList = 2, JumboList = 4;
    const int Transparent = 0x1;
    const int ByAttributes = 0x10, WantTypeName = 0x400, WantIndex = 0x4000;
    const int FixedDrive = 8;
    const int LinkOverlay = 0x0FFFFFFE;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoResult
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StockIcon
    {
        public int Size;
        public IntPtr Icon;
        public int Index;
        public int InFile;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string File;
    }

    // IImageList::GetIcon
    const int GetIconSlot = 10;
    delegate int GetIconMethod(IntPtr list, int index, int flags, out IntPtr icon);
    static readonly Guid ImageListId = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, FileAttributes attributes, ref FileInfoResult info, int size, int flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetStockIconInfo(int id, int flags, ref StockIcon info);

    [DllImport("shell32.dll", EntryPoint = "SHGetIconOverlayIndexW", CharSet = CharSet.Unicode)]
    static extern int SHGetIconOverlayIndex(string? path, int index);

    [DllImport("shell32.dll")]
    static extern int SHGetImageList(int size, in Guid id, out IntPtr list);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);
}
