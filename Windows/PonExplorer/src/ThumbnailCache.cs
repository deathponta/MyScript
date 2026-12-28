using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PonExplorer;

// 設定と同じ保存先の local.cache に絵を WebP で置く。名前は元ファイルのパス・サイズ・更新日時から決まるので、元が変われば別の名前になる。
// Collect の他は、Thumbnails の作業スレッドだけが触る
static class ThumbnailCache
{
    const float Quality = 70;
    const int KeepFiles = 3000;
    const int DropAtOnce = 300; // 上限に着くたびにフォルダを調べ直さなくて済むよう、まとめて消す

    static readonly string[] Libraries = ["libsharpyuv.dll", "libwebp.dll"]; // 後ろが前を使う

    static string Folder => FolderIn(SettingsStore.Folder);
    static readonly Lazy<bool> Ready = new(LoadLibrary);

    static readonly Lock Collecting = new();

    static volatile int files = -1;

    public static BitmapSource? Load(ThumbnailKey key)
    {
        var path = FileOf(key);
        try
        {
            return File.Exists(path) && Ready.Value ? Decode(File.ReadAllBytes(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(ThumbnailKey key, BitmapSource picture)
    {
        // 保存先を開いている時に絵を足すと、足した絵の絵を作り続ける
        if (key.Path.StartsWith(Folder + @"\", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (!Ready.Value || Encode(picture) is not { } webp) return;
            if (SettingsStore.IsMissing) return;
            if (files < 0) files = !Directory.Exists(Folder) ? 0 : Directory.EnumerateFiles(Folder, "*.webp").Count();
            if (files >= KeepFiles) DropOldest();
            Directory.CreateDirectory(Folder); // 途中で保存先が変わると、まだ無い
            File.WriteAllBytes(FileOf(key), webp);
            files++;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 保存できなくても表示はできる
    }

    public static void Drop(ThumbnailKey key)
    {
        var path = FileOf(key);
        try
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            files = Math.Max(files - 1, -1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 残っても、いずれ古い順に消える
    }

    static void DropOldest()
    {
        var all = new DirectoryInfo(Folder).GetFiles("*.webp");
        foreach (var file in all.OrderBy(f => f.LastWriteTimeUtc).Take(all.Length - KeepFiles + DropAtOnce)) file.Delete();
        files = Math.Min(all.Length, KeepFiles - DropAtOnce);
    }

    static string FolderIn(string place) => Path.Combine(place, "local.cache");

    // 前の保存先に残っている絵を、今の保存先へ移す。使用中の libwebp は消せないので、残った時は次の起動でまた試す
    public static void Collect()
    {
        // 続けて保存先を変えた時、移している途中の場所を空と見なさないよう、1 回ずつ行う
        using var _ = Collecting.EnterScope();
        foreach (var place in SettingsStore.Waiting())
        {
            if (SettingsStore.IsMissing) return;
            var (from, to) = (FolderIn(place), Folder);
            // 外してあるドライブは、次につないだ時に片付ける
            if (!Directory.Exists(Path.GetPathRoot(place))) continue;
            try
            {
                if (Directory.Exists(from) && !from.Equals(to, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(to);
                    foreach (var path in Directory.GetFiles(from, "*.webp")) File.Move(path, Path.Combine(to, Path.GetFileName(path)), true);
                    foreach (var name in Libraries) File.Delete(Path.Combine(from, name));
                    if (!Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
                }
                SettingsStore.Collected(place);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            files = -1; // 数え直す
        }
    }

    static string FileOf(ThumbnailKey key) => Path.Combine(Folder,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{key.Path}|{key.Size}|{key.Modified.Ticks}"))) + ".webp");

    static byte[]? Encode(BitmapSource picture)
    {
        int width = picture.PixelWidth, height = picture.PixelHeight;
        var pixels = new byte[width * height * 4];
        new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, width * 4, 0);
        var size = WebPEncodeBGRA(pixels, width, height, width * 4, Quality, out var output);
        if (size == 0) return null;
        try
        {
            var webp = new byte[size];
            Marshal.Copy(output, webp, 0, webp.Length);
            return webp;
        }
        finally
        {
            WebPFree(output);
        }
    }

    // 壊れていれば null。呼び出し側が作り直す
    static BitmapSource? Decode(byte[] webp)
    {
        var output = WebPDecodeBGRA(webp, (nuint)webp.Length, out var width, out var height);
        if (output == IntPtr.Zero) return null;
        try
        {
            var picture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, output, width * height * 4, width * 4);
            picture.Freeze();
            return picture;
        }
        finally
        {
            WebPFree(output);
        }
    }

    // exe に埋め込んだ libwebp を local.cache へ置いて読み込む。2 回目からは、中身が同じなら書かない
    static bool LoadLibrary()
    {
        try
        {
            if (SettingsStore.IsMissing) return false;
            Directory.CreateDirectory(Folder);
            foreach (var name in Libraries)
            {
                using var embedded = typeof(ThumbnailCache).Assembly.GetManifestResourceStream(name)!;
                var bytes = new byte[embedded.Length];
                embedded.ReadExactly(bytes);
                var path = Path.Combine(Folder, name);
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) File.WriteAllBytes(path, bytes);
                NativeLibrary.Load(path);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    [DllImport("libwebp.dll")]
    static extern nuint WebPEncodeBGRA(byte[] pixels, int width, int height, int stride, float quality, out IntPtr output);

    [DllImport("libwebp.dll")]
    static extern IntPtr WebPDecodeBGRA(byte[] data, nuint size, out int width, out int height);

    [DllImport("libwebp.dll")]
    static extern void WebPFree(IntPtr memory);
}
