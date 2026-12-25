using System.Collections.Concurrent;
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

    public Thumbnail()
    {
        SetResourceReference(FrameProperty, "Soda");
        Unloaded += (_, _) =>
        {
            asking?.Cancel();
            asking = null;
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not Entry entry) return;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (asking is null && !entry.IsFolder)
        {
            asking = new CancellationTokenSource();
            var key = new ThumbnailKey(entry.FullPath, entry.Modified, entry.Size, (int)Math.Round(ActualWidth * scale));
            Thumbnails.Ask(key, asking.Token, found =>
            {
                picture = found;
                InvalidateVisual();
            }, out picture);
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

readonly record struct ThumbnailKey(string Path, DateTime Modified, long Size, int Pixels);

// Windows のサムネイルキャッシュを使い、1 枚ずつ順番に取る。一度作られた絵は元のファイルを読み直さない
static class Thumbnails
{
    const int KeepCount = 400;

    sealed record Request(ThumbnailKey Key, CancellationToken Cancel, Action<BitmapSource> Done);

    static readonly BlockingCollection<Request> Waiting = [];
    // null は「絵が無い」と分かったファイル。UI スレッドだけが触る
    static readonly Dictionary<ThumbnailKey, BitmapSource?> Kept = [];
    static readonly Queue<ThumbnailKey> KeptOrder = new();
    static Thread? worker;

    // 手元にあれば ready で即座に返し、無ければ後で done を UI スレッドで呼ぶ
    public static void Ask(ThumbnailKey key, CancellationToken cancel, Action<BitmapSource> done, out BitmapSource? ready)
    {
        if (Kept.TryGetValue(key, out ready)) return;
        if (worker is null)
        {
            var ui = Application.Current.Dispatcher;
            worker = new Thread(() => Work(ui)) { IsBackground = true, Name = "Thumbnails", Priority = ThreadPriority.BelowNormal };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        Waiting.Add(new Request(key, cancel, done));
    }

    static void Work(System.Windows.Threading.Dispatcher ui)
    {
        foreach (var request in Waiting.GetConsumingEnumerable())
        {
            if (request.Cancel.IsCancellationRequested) continue;
            var picture = Extract(request.Key.Path, request.Key.Pixels);
            ui.BeginInvoke(() =>
            {
                Keep(request.Key, picture);
                if (picture is not null && !request.Cancel.IsCancellationRequested) request.Done(picture);
            });
        }
    }

    static void Keep(ThumbnailKey key, BitmapSource? picture)
    {
        if (!Kept.TryAdd(key, picture)) return;
        KeptOrder.Enqueue(key);
        if (KeptOrder.Count > KeepCount) Kept.Remove(KeptOrder.Dequeue());
    }

    const int ThumbnailOnly = 0x8;
    const int InCacheOnly = 0x10;
    const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    static BitmapSource? Extract(string path, int pixels)
    {
        IShellItemImageFactory? item = null;
        var bitmap = IntPtr.Zero;
        try
        {
            // クラウドにしか無いファイルは、絵のためだけにダウンロードさせない
            var remote = (File.GetAttributes(path) & (FileAttributes.Offline | RecallOnDataAccess)) != 0;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out item) != 0 || item is null) return null;
            var size = new NativeSize { Width = pixels, Height = pixels };
            return item.GetImage(size, remote ? ThumbnailOnly | InCacheOnly : ThumbnailOnly, out bitmap) == 0 ? Convert(bitmap) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            return null;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (item is not null) Marshal.ReleaseComObject(item);
        }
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
    struct NativeSize
    {
        public int Width, Height;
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

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid id, out IShellItemImageFactory? item);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    static extern int GetObject(IntPtr handle, int size, out NativeBitmap info);

    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines, [Out] byte[] bits, ref BitmapHeader header, int usage);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr window, IntPtr dc);
}
