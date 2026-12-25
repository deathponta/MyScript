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
    public bool Maximized { get; set; }
    public bool Thumbnails { get; set; }
    public bool Compact { get; set; }
    public bool DrivesClosed { get; set; }
    public bool RecentClosed { get; set; }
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

    // 置き場所は exe の隣。PONEXPLORER_DATA は検証用
    public static string Folder => Environment.GetEnvironmentVariable("PONEXPLORER_DATA") is { Length: > 0 } dir ? dir : AppContext.BaseDirectory;

    static string FilePath => Path.Combine(Folder, "local.settings");

    public static DateTime Stamp => File.GetLastWriteTimeUtc(FilePath);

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
