using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PonExplorer;

// サムネイル表示の絵。初めて描かれる時に頼み、画面から外れたら取り消す
public sealed class Thumbnail : FrameworkElement
{
    const double IconSize = 76;

    static readonly DependencyProperty FrameProperty = DependencyProperty.Register("Frame", typeof(Brush), typeof(Thumbnail),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    CancellationTokenSource? asking;
    BitmapSource? picture;
    Entry? watched;

    public Thumbnail()
    {
        SetResourceReference(FrameProperty, "Soda");
        Unloaded += (_, _) =>
        {
            asking?.Cancel();
            asking = null;
            if (watched is not null) watched.PropertyChanged -= Entry_Changed;
            watched = null;
        };
    }

    void Ask(Entry entry)
    {
        asking?.Cancel();
        asking = new CancellationTokenSource();
        var key = new ThumbnailKey(entry.FullPath, entry.ModifiedUtc, entry.Size);
        Thumbnails.Ask(key, asking.Token, found =>
        {
            picture = found;
            InvalidateVisual();
        }, () => (Window.GetWindow(this) as MainWindow)?.NoteChange(key.Path), out picture);
    }

    // ファイルの中身が変わった。新しい絵ができるまで古い絵を出しておく
    void Entry_Changed(object? sender, PropertyChangedEventArgs e)
    {
        Ask((Entry)sender!);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not Entry entry) return;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (asking is null && !entry.IsFolder)
        {
            watched = entry;
            entry.PropertyChanged += Entry_Changed;
            Ask(entry);
        }
        if (picture is null)
        {
            dc.DrawImage(entry.Icon, Centered(IconSize, IconSize));
            return;
        }
        var fit = Math.Min(1, Math.Min(ActualWidth * scale / picture.PixelWidth, ActualHeight * scale / picture.PixelHeight));
        var box = Centered(picture.PixelWidth * fit / scale, picture.PixelHeight * fit / scale);
        dc.PushClip(new RectangleGeometry(box, 7, 7));
        dc.DrawImage(picture, box);
        dc.Pop();
        dc.DrawRoundedRectangle(null, new Pen((Brush)GetValue(FrameProperty), 1), box, 7, 7);
    }

    Rect Centered(double width, double height) => new((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
}

readonly record struct ThumbnailKey(string Path, DateTime Modified, long Size);

// 1 枚ずつ順番に絵を取る。一度作った絵は local.cache から出し、元のファイルを読み直さない
static class Thumbnails
{
    const int KeepCount = 400;
    const int LongestSide = 224;

    // Old は、同じファイルの変更前の絵
    sealed record Request(ThumbnailKey Key, ThumbnailKey? Old, CancellationToken Cancel, Action<BitmapSource?> Done, Action Stale);

    static readonly BlockingCollection<Request> Waiting = [];
    // null は「絵が無い」と分かったファイル。UI スレッドだけが触る
    static readonly Dictionary<ThumbnailKey, BitmapSource?> Kept = [];
    static readonly Queue<ThumbnailKey> KeptOrder = new();
    static readonly Dictionary<string, ThumbnailKey> Newest = new(StringComparer.OrdinalIgnoreCase);
    static Thread? worker;

    // 手元の絵を shown で即座に返す。無いか古ければ、後で done を UI スレッドで呼ぶ。
    // key を作った後でファイルが変わっていたら、絵は捨てて stale を呼ぶ
    public static void Ask(ThumbnailKey key, CancellationToken cancel, Action<BitmapSource?> done, Action stale, out BitmapSource? shown)
    {
        if (Kept.TryGetValue(key, out shown)) return;
        ThumbnailKey? old = Newest.TryGetValue(key.Path, out var newest) && newest != key ? newest : null;
        if (old is { } before) Kept.TryGetValue(before, out shown);
        if (worker is null)
        {
            var ui = Application.Current.Dispatcher;
            worker = new Thread(() => Work(ui)) { IsBackground = true, Name = "Thumbnails", Priority = ThreadPriority.BelowNormal };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        Waiting.Add(new Request(key, old, cancel, done, stale));
    }

    static void Work(System.Windows.Threading.Dispatcher ui)
    {
        foreach (var request in Waiting.GetConsumingEnumerable())
        {
            if (request.Cancel.IsCancellationRequested) continue;
            var fresh = TryMake(request.Key, out var picture);
            if (fresh && request.Old is { } old) ThumbnailCache.Drop(old);
            ui.BeginInvoke(() =>
            {
                if (fresh) Keep(request.Key, picture);
                if (request.Cancel.IsCancellationRequested) return;
                if (fresh) request.Done(picture);
                else request.Stale();
            });
        }
    }

    // 作る前か作っている間にファイルが変わっていたら false
    static bool TryMake(ThumbnailKey key, out BitmapSource? picture)
    {
        picture = null;
        if (Entry.StampOf(key.Path) is not { } before) return true; // 消えたファイル
        if (before != (key.Modified, key.Size)) return false;
        picture = ThumbnailCache.Load(key);
        if (picture is not null) return true;
        picture = Extract(key.Path);
        if (Entry.StampOf(key.Path) is { } after && after != before) return false;
        if (picture is not null) ThumbnailCache.Save(key, picture);
        return true;
    }

    static void Keep(ThumbnailKey key, BitmapSource? picture)
    {
        if (Newest.TryGetValue(key.Path, out var old) && old != key) Kept.Remove(old);
        Newest[key.Path] = key;
        if (!Kept.TryAdd(key, picture)) return;
        KeptOrder.Enqueue(key);
        if (KeptOrder.Count <= KeepCount) return;
        var dropped = KeptOrder.Dequeue();
        Kept.Remove(dropped);
        if (Newest.TryGetValue(dropped.Path, out var newest) && newest == dropped) Newest.Remove(dropped.Path);
    }

    const int InCacheOnly = 0x1;
    const int DoNotCache = 0x20;
    const int FitToSize = 0x40;
    const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    // Windows のキャッシュにあれば貰い、無ければ作らせる。Windows の側には保存させない
    static BitmapSource? Extract(string path)
    {
        IShellItem? item = null;
        IThumbnailCache? cache = null;
        ISharedBitmap? shared = null;
        try
        {
            // クラウドにしか無いファイルは、絵のためだけにダウンロードさせない
            var remote = (File.GetAttributes(path) & (FileAttributes.Offline | RecallOnDataAccess)) != 0;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem).GUID, out item) != 0 || item is null) return null;
            cache = (IThumbnailCache)Activator.CreateInstance(Type.GetTypeFromCLSID(LocalThumbnailCache)!)!;
            var got = cache.GetThumbnail(item, LongestSide, InCacheOnly | FitToSize, out shared, IntPtr.Zero, IntPtr.Zero);
            if (got != 0 && !remote) got = cache.GetThumbnail(item, LongestSide, DoNotCache | FitToSize, out shared, IntPtr.Zero, IntPtr.Zero);
            if (got != 0 || shared is null) return null;
            // 画素の持ち主は shared なので、ここでは解放しない
            return shared.GetSharedBitmap(out var bitmap) == 0 ? Shrink(Convert(bitmap)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            return null;
        }
        finally
        {
            foreach (var used in new object?[] { shared, cache, item })
                if (used is not null) Marshal.ReleaseComObject(used);
        }
    }

    // 頼んだ大きさより大きく返ってきた時だけ縮める
    static BitmapSource? Shrink(BitmapSource? picture)
    {
        if (picture is null) return null;
        var side = Math.Max(picture.PixelWidth, picture.PixelHeight);
        if (side <= LongestSide) return picture;
        var scale = (double)LongestSide / side;
        var small = new CachedBitmap(new TransformedBitmap(picture, new ScaleTransform(scale, scale)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        small.Freeze();
        return small;
    }

    // WPF 標準の CreateBitmapSourceFromHBitmap は透明度を捨てるので、画素を直接取り出す
    static BitmapSource? Convert(IntPtr bitmap)
    {
        if (GetObject(bitmap, Marshal.SizeOf<NativeBitmap>(), out var info) == 0) return null;
        int width = info.Width, height = Math.Abs(info.Height);
        var pixels = new byte[width * height * 4];
        var header = new BitmapHeader { Size = Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, bitmap, 0, height, pixels, ref header, 0) == 0) return null;
        }
        finally
        {
            _ = ReleaseDC(IntPtr.Zero, dc);
        }
        var result = BitmapSource.Create(width, height, 96, 96, FormatOf(pixels), null, pixels, width * 4);
        result.Freeze();
        return result;
    }

    // 透明度の持ち方は絵を作った側で違い、教えてもらえないので画素から見分ける
    static PixelFormat FormatOf(byte[] pixels)
    {
        bool transparent = false, straight = false;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            transparent |= alpha != 0;
            straight |= pixels[i] > alpha || pixels[i + 1] > alpha || pixels[i + 2] > alpha;
        }
        return !transparent ? PixelFormats.Bgr32 : straight ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public short Planes, BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPerMeter, YPerMeter, Used, Important;
    }

    static readonly Guid LocalThumbnailCache = new("50ef4544-ac9f-4a8e-b21b-8a26180db13f");

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem;

    [ComImport, Guid("f676c15d-596a-4ce2-8234-33996f445db1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailCache
    {
        [PreserveSig]
        int GetThumbnail(IShellItem item, int size, int flags, out ISharedBitmap? bitmap, IntPtr cacheFlags, IntPtr id);
    }

    [ComImport, Guid("091162a4-bc96-411f-aae8-c5122cd03363"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISharedBitmap
    {
        [PreserveSig]
        int GetSharedBitmap(out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid id, out IShellItem? item);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    static extern int GetObject(IntPtr handle, int size, out NativeBitmap info);

    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines, [Out] byte[] bits, ref BitmapHeader header, int usage);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr window, IntPtr dc);
}
