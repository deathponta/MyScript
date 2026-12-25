using System.IO;
using System.Text.Json;

namespace PonExplorer;

public sealed class Settings
{
    public List<string> Bookmarks { get; set; } = [];
    public double SidebarWidth { get; set; } = 230;
    public double Width { get; set; } = 1100;
    public double Height { get; set; } = 700;
    public bool Maximized { get; set; }
    public List<string> Tabs { get; set; } = [];
    public int ActiveTab { get; set; }
}

static class SettingsStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // 置き場所は exe の隣。PONEXPLORER_DATA は検証用
    static string Folder => Environment.GetEnvironmentVariable("PONEXPLORER_DATA") is { Length: > 0 } dir ? dir : AppContext.BaseDirectory;

    static string FilePath => Path.Combine(Folder, "local.settings");

    static DateTime seen;

    public static bool ChangedElsewhere() => File.GetLastWriteTimeUtc(FilePath) != seen;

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
        seen = File.GetLastWriteTimeUtc(FilePath);
        return settings;
    }

    static Settings Read()
    {
        seen = File.GetLastWriteTimeUtc(FilePath);
        if (!File.Exists(FilePath)) return new Settings();
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            settings.Bookmarks ??= [];
            settings.Tabs ??= [];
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
