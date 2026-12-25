using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GlbViewer;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Dark);
        Application.Run(new ViewerForm(args.Select(Path.GetFullPath).ToArray()));
    }
}

sealed class ViewerForm : Form
{
    const string Origin = "https://glbviewer.invalid/";
    const string ModelPrefix = "model/";

    // 書き込みは exe のフォルダの中だけにする
    static readonly string CachePath = Path.Combine(AppContext.BaseDirectory, "local.cache");
    static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "local.settings");
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static readonly StringComparer NameOrder = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    string? modelPath;
    string[] folders = [];  // 読んでよいフォルダ。URL の model/<番号>/ がこの順番を指す
    string[]? picked;       // まとめて渡されたファイル。null なら modelPath のフォルダを一覧にする
    bool saveFailed;
    FileSystemWatcher[] watchers = [];
    readonly HashSet<string> changedIds = []; // 空文字は「どれが変わったか不明」
    readonly System.Windows.Forms.Timer changed = new() { Interval = 500 }; // 書き込みが 0.5 秒止まったら一覧へ知らせる
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x2b, 0x2d, 0x30) };

    public ViewerForm(string[] paths)
    {
        Select(paths);
        Icon = new Icon(Resource("app.ico")!);
        Text = modelPath is null ? "GLB Viewer" : Path.GetFileName(modelPath);
        BackColor = view.DefaultBackgroundColor;
        ClientSize = new Size(LogicalToDeviceUnits(1100), LogicalToDeviceUnits(760));
        MinimumSize = new Size(LogicalToDeviceUnits(480), LogicalToDeviceUnits(360));
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(view);
        Load += async (_, _) => await StartAsync();
        FormClosed += (_, _) => { foreach (var w in watchers) w.Dispose(); changed.Stop(); };
        changed.Tick += (_, _) =>
        {
            changed.Stop();
            view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(changedIds));
            changedIds.Clear();
        };
    }

    async Task StartAsync()
    {
        try
        {
            ExtractLoader();
            await view.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, CachePath));
        }
        catch (Exception e) when (!IsDisposed)
        {
            MessageBox.Show(this, "WebView2 を起動できない。\n\n" + e.Message, "GLB Viewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }
        catch (Exception)
        {
            return; // 初期化の途中でウィンドウが閉じられた
        }

        var core = view.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += async (_, e) =>
        {
            using var deferral = e.GetDeferral();
            e.Response = await RespondAsync(core.Environment, e.Request.Uri);
        };
        core.DocumentTitleChanged += (_, _) => Text = core.DocumentTitle;
        core.WindowCloseRequested += (_, _) => Close();
        core.NewWindowRequested += (_, e) => e.Handled = true;

        core.WebMessageReceived += (_, e) =>
        {
            var message = JsonSerializer.Deserialize<JsonElement>(e.WebMessageAsJson);
            if (message.ValueKind == JsonValueKind.Object)
            {
                SaveSettings(message);
                return;
            }
            // ファイルを伴わないメッセージでは AdditionalObjects が null になる
            var paths = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(f => f.Path).ToArray() ?? [];
            if (paths.Length == 0) return;
            Select(paths);
            ShowModel();
        };
        ShowModel();
        view.Focus();
    }

    static void ExtractLoader()
    {
        using var dll = Resource("WebView2Loader.dll")!;
        var file = new FileInfo(Path.Combine(CachePath, "WebView2Loader.dll"));
        if (!file.Exists || file.Length != dll.Length)
        {
            Directory.CreateDirectory(CachePath);
            using var output = file.Create();
            dll.CopyTo(output);
        }
        CoreWebView2Environment.SetLoaderDllFolderPath(CachePath);
    }

    void Select(string[] paths)
    {
        var models = paths
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".glb" or ".gltf" && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Path.GetFileName, NameOrder).ThenBy(p => p, NameOrder)
            .ToArray();
        picked = models.Length > 1 ? models : null;
        modelPath = models.FirstOrDefault() ?? paths.FirstOrDefault();
        folders = (picked ?? (modelPath is null ? [] : [modelPath]))
            .Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static string FolderOf(string path) => Path.GetDirectoryName(path) ?? path;

    void ShowModel()
    {
        Watch();
        var query = modelPath is null ? "" : "?model=" + Uri.EscapeDataString("0/" + Path.GetFileName(modelPath));
        view.CoreWebView2.Navigate(Origin + "index.html" + query);
    }

    void Watch()
    {
        foreach (var old in watchers) old.Dispose();
        changed.Stop();
        changedIds.Clear();
        watchers = folders.Select((folder, index) => WatchFolder(folder, index + "/")).OfType<FileSystemWatcher>().ToArray();
    }

    FileSystemWatcher? WatchFolder(string folder, string idPrefix)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                Filters = { "*.glb", "*.gltf" },
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                SynchronizingObject = this,
            };
            watcher.Changed += (_, e) => NoteChange(idPrefix + e.Name);
            watcher.Created += (_, e) => NoteChange(idPrefix + e.Name);
            watcher.Renamed += (_, e) => NoteChange(idPrefix + e.Name); // 別名で書いてから置き換えるソフトもある
            watcher.Error += (_, _) => NoteChange("");   // 変更が多すぎて取りこぼした時
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // 監視できない場所でも表示はできる。F5 で更新する
        }
    }

    void NoteChange(string id)
    {
        changedIds.Add(id);
        changed.Stop();
        changed.Start();
    }

    void SaveSettings(JsonElement settings)
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Indented));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (saveFailed) return; // 知らせるのは 1 回だけ
            saveFailed = true;
            MessageBox.Show(this, "設定を保存できない。\n\n" + e.Message, "GLB Viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    static Stream? Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name);

    async Task<CoreWebView2WebResourceResponse> RespondAsync(CoreWebView2Environment env, string uri)
    {
        var name = Uri.UnescapeDataString(new Uri(uri).AbsolutePath).TrimStart('/');
        try
        {
            var body = name == "files" ? await Task.Run(ListModels)
                : name == "settings" ? (File.Exists(SettingsPath) ? File.OpenRead(SettingsPath) : null)
                : name.StartsWith(ModelPrefix, StringComparison.Ordinal) ? OpenModelFile(name[ModelPrefix.Length..])
                : Resource(name);
            if (body is not null)
                return env.CreateWebResourceResponse(body, 200, "OK", $"Content-Type: {MimeType(name)}\nCache-Control: no-store");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return env.CreateWebResourceResponse(null, 500, "Read Error", "");
        }
        return env.CreateWebResourceResponse(null, 404, "Not Found", "");
    }

    // key はサムネイルのキャッシュ用。ファイルが更新されると変わる
    MemoryStream ListModels()
    {
        IEnumerable<FileInfo> found = picked is not null ? picked.Select(p => new FileInfo(p)).Where(f => f.Exists)
            : folders.Length == 0 ? []
            : new DirectoryInfo(folders[0]).EnumerateFiles("*.glb").OrderBy(f => f.Name, NameOrder);
        var files = found
            .Select(f => new
            {
                id = Array.FindIndex(folders, d => d.Equals(f.DirectoryName, StringComparison.OrdinalIgnoreCase)) + "/" + f.Name,
                name = f.Name,
                path = f.FullName,
                size = f.Length,
                key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}"))),
            })
            .ToArray();
        return new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(files));
    }

    // .gltf が参照する .bin と画像も読むため、モデルと同じフォルダ以下だけを開ける
    FileStream? OpenModelFile(string id)
    {
        var slash = id.IndexOf('/');
        if (slash < 0 || !int.TryParse(id.AsSpan(0, slash), NumberStyles.None, null, out var index) || index >= folders.Length) return null;
        var root = Path.TrimEndingDirectorySeparator(folders[index]);
        var full = Path.GetFullPath(Path.Combine(root, id[(slash + 1)..]));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
        return new ModelStream(full);
    }

    static string MimeType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".wasm" => "application/wasm",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "application/octet-stream",
    };
}

// WebView2 は渡したストリームを閉じない。掴んだままだと他のソフトがファイルを置き換えられないので、読み終えたら自分で閉じる
sealed class ModelStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
{
    bool finished;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (finished) return 0;
        var read = base.Read(buffer, offset, count);
        if (read == 0 || Position >= Length)
        {
            finished = true;
            Dispose();
        }
        return read;
    }
}
