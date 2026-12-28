using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PonExplorer;

public sealed class Settings
{
    public List<string> Bookmarks { get; set; } = [];
    public List<string> Recent { get; set; } = []; // 最近アクセスしたフォルダ。新しい順
    public double SidebarWidth { get; set; } = 230;
    public double Width { get; set; } = 1100;
    public double Height { get; set; } = 700;
    public WindowPlace? Place { get; set; } // 無ければ画面の中央に Width と Height で出す
    public bool Maximized { get; set; }
    public bool Thumbnails { get; set; }
    public bool Compact { get; set; }
    public bool DrivesClosed { get; set; }
    public bool RecentClosed { get; set; }
    public bool ShowHidden { get; set; }
    public double Hue { get; set; } = Palette.DefaultHue;
    public double Vividness { get; set; } = 1;
    public string? Color { get; set; } // "#RRGGBB"。あれば色合いと鮮やかさより優先する
    public string? PanelColor { get; set; } // ブックマークとメイン。無ければ白
    public string? BoxColor { get; set; } // アドレスバー、検索、フィルタ、タイトルバー。無ければ白
    public List<string> Tabs { get; set; } = [];
    public int ActiveTab { get; set; }

    // 旧版はブックマークとメインの色を別々に持っていた。読んだら PanelColor に移し、次に書く時に消える
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SidebarColor { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MainColor { get; set; }

    // 読み書きした時点のファイルの日時。他の窓が書き換えたかを見分ける
    [JsonIgnore]
    public DateTime Stamp { get; set; }
}

static class SettingsStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    const string FileName = "local.settings";

    static string? folder;

    // 規定の保存先は exe の隣。PONEXPLORER_DATA は検証用
    public static string Home { get; } = Path.TrimEndingDirectorySeparator(
        Environment.GetEnvironmentVariable("PONEXPLORER_DATA") is { Length: > 0 } dir ? Path.GetFullPath(dir) : AppContext.BaseDirectory);

    // 選ばれた保存先を書いておくファイル。これだけは、いつも exe の隣に要る。
    // 1 行目が今の保存先(空なら exe の隣)、2 行目からは、キャッシュを引き取り終えていない前の保存先
    static string PointerPath => Path.Combine(Home, "local.folder");

    public static string Folder => folder ??= ReadPointer().Folder;

    // 選ばれた保存先が無い。外付けドライブを外した時など
    public static bool IsMissing => !Same(Folder, Home) && !Directory.Exists(Folder);

    static string FilePath => Path.Combine(Folder, FileName);

    // 別に起動した PonExplorer が保存先を変えることもあるので、毎回確かめる
    public static DateTime Stamp
    {
        get
        {
            folder = ReadPointer().Folder;
            return File.GetLastWriteTimeUtc(FilePath);
        }
    }

    public static bool HasSettings(string dir) => File.Exists(Path.Combine(dir, FileName));

    // 保存先を変える。adopt なら、移った先にある設定を使う。キャッシュは後から ThumbnailCache が引き取る
    public static void MoveTo(string next, bool adopt)
    {
        next = Path.TrimEndingDirectorySeparator(Path.GetFullPath(next));
        using var _ = Lock();
        var (old, waiting) = ReadPointer();
        if (Same(old, next)) return;
        var (from, to) = (Path.Combine(old, FileName), Path.Combine(next, FileName));
        adopt &= File.Exists(to);
        // 書けない場所なら、何も変えないうちにここで止まる
        var probe = to + ".tmp";
        File.WriteAllText(probe, "");
        File.Delete(probe);
        var carry = !adopt && File.Exists(from);
        var aside = !adopt && File.Exists(to);
        waiting.RemoveAll(w => Same(w, next));
        waiting.Add(old);
        if (aside) File.Move(to, to + ".old", true);
        try
        {
            if (carry) File.Copy(from, to);
            WritePointer(next, waiting);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // exe の隣に書けない時など。移った先を元の姿に戻す
            if (carry) File.Delete(to);
            if (aside) File.Move(to + ".old", to, true);
            throw;
        }
        folder = next;
        try { if (carry) File.Delete(from); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 残っても、もう読まない
    }

    public static List<string> Waiting()
    {
        using var _ = Lock();
        return ReadPointer().Waiting;
    }

    public static void Collected(string old)
    {
        using var _ = Lock();
        var (now, waiting) = ReadPointer();
        if (waiting.RemoveAll(w => Same(w, old)) > 0) WritePointer(now, waiting);
    }

    static (string Folder, List<string> Waiting) ReadPointer()
    {
        try
        {
            if (!File.Exists(PointerPath)) return (Home, []);
            var lines = File.ReadAllLines(PointerPath);
            return (lines.FirstOrDefault() is { } chosen && Path.IsPathFullyQualified(chosen) ? chosen : Home, lines.Skip(1).Where(Path.IsPathFullyQualified).ToList());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (folder ?? Home, []); // 別の PonExplorer が書いている最中
        }
    }

    static void WritePointer(string now, List<string> waiting)
    {
        if (Same(now, Home) && waiting.Count == 0)
        {
            File.Delete(PointerPath);
            return;
        }
        File.WriteAllLines(PointerPath + ".tmp", [Same(now, Home) ? "" : now, .. waiting]);
        File.Move(PointerPath + ".tmp", PointerPath, true);
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static Settings Load()
    {
        using var _ = Lock();
        return Read();
    }

    // 窓を複数開いても互いの変更を消さないよう、毎回読み直してから書く
    public static Settings Update(Action<Settings> change)
    {
        using var _ = Lock();
        var settings = Read();
        var before = JsonSerializer.Serialize(settings, Json);
        change(settings);
        var after = JsonSerializer.Serialize(settings, Json);
        if (after == before) return settings;
        if (IsMissing) throw new DirectoryNotFoundException($"保存先が見つからない: {Folder}");
        Directory.CreateDirectory(Folder);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, after);
        File.Move(temp, FilePath, true);
        settings.Stamp = Stamp;
        return settings;
    }

    static Settings Read()
    {
        var stamp = Stamp;
        if (!File.Exists(FilePath)) return new Settings { Stamp = stamp };
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            settings.Bookmarks ??= [];
            settings.Tabs ??= [];
            settings.Recent ??= [];
            settings.PanelColor ??= settings.MainColor ?? settings.SidebarColor;
            settings.MainColor = settings.SidebarColor = null;
            settings.Stamp = stamp;
            return settings;
        }
        catch (JsonException)
        {
            // 壊れた設定は手で直せるように残す
            File.Move(FilePath, FilePath + ".broken", true);
            return new Settings();
        }
    }

    static Releaser Lock()
    {
        var mutex = new Mutex(false, @"Local\PonExplorer.Settings");
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { } // 前の持ち主が落ちただけで、所有権は取れている
        return new Releaser(mutex);
    }

    sealed class Releaser(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
