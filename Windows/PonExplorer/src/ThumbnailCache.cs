using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PonExplorer;

// exe の隣の local.cache に絵を WebP で置く。名前は元ファイルのパス・サイズ・更新日時から決まるので、元が変われば別の名前になる。
// Thumbnails の作業スレッドだけが触る
static class ThumbnailCache
{
    const float Quality = 70;
    const int KeepFiles = 3000;
    const int DropAtOnce = 300; // 上限に着くたびにフォルダを調べ直さなくて済むよう、まとめて消す

    static readonly string Folder = Path.Combine(SettingsStore.Folder, "local.cache");
    static readonly Lazy<bool> Ready = new(LoadLibrary);

    static int files = -1;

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
            if (files < 0) files = Directory.EnumerateFiles(Folder, "*.webp").Count();
            if (files >= KeepFiles) DropOldest();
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
            Directory.CreateDirectory(Folder);
            foreach (var name in new[] { "libsharpyuv.dll", "libwebp.dll" }) // 後ろが前を使う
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
