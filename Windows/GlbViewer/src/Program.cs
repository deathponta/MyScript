using System.Globalization;
using System.IO.Enumeration;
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
    string[] droppedFolders = [];
    CancellationTokenSource? searching;
    string[]? picked;       // まとめて渡されたファイルと、渡されたフォルダの中のファイル。null なら modelPath のフォルダを一覧にする
    bool saveFailed;
    FileSystemWatcher[] watchers = [];
    readonly HashSet<string> changedIds = []; // 空文字は「どれが変わったか不明」
    readonly System.Windows.Forms.Timer changed = new() { Interval = 500 }; // 書き込みが 0.5 秒止まったら一覧へ知らせる
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x2b, 0x2d, 0x30) };

    public ViewerForm(string[] paths)
    {
        Icon = new Icon(Resource("app.ico")!);
        Text = paths.Length == 0 ? "GLB Viewer" : Path.GetFileName(paths[0]);
        BackColor = view.DefaultBackgroundColor;
        ClientSize = new Size(LogicalToDeviceUnits(1100), LogicalToDeviceUnits(760));
        MinimumSize = new Size(LogicalToDeviceUnits(480), LogicalToDeviceUnits(360));
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(view);
        Load += async (_, _) => await StartAsync(paths);
        FormClosed += (_, _) => { foreach (var w in watchers) w.Dispose(); changed.Stop(); };
        changed.Tick += (_, _) =>
        {
            changed.Stop();
            view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(changedIds));
            changedIds.Clear();
        };
    }

    async Task StartAsync(string[] paths)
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

        core.WebMessageReceived += async (_, e) =>
        {
            var message = JsonSerializer.Deserialize<JsonElement>(e.WebMessageAsJson);
            if (message.ValueKind == JsonValueKind.Object)
            {
                SaveSettings(message);
                return;
            }
            // ファイルを伴わないメッセージでは AdditionalObjects が null になる
            var paths = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(f => f.Path).ToArray() ?? [];
            if (paths.Length > 0) await OpenAsync(paths);
        };
        if (paths.Any(Directory.Exists)) core.Navigate(Origin + "index.html?searching"); // 探し終わるまでの表示
        await OpenAsync(paths);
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

    // 落とされたフォルダは下の階層まで探すので、画面を止めないよう別スレッドで行う
    async Task OpenAsync(string[] paths)
    {
        searching?.Cancel();
        var search = searching = new CancellationTokenSource();
        (string[] Files, string[] Dropped) result = ([], []);
        try
        {
            result = await Task.Run(() => Find(paths, search.Token));
        }
        catch (IOException)
        {
            // 探している間にドライブが外れた。下で「見つからない」と出す
        }
        if (search.IsCancellationRequested || IsDisposed) return; // 次の物が落とされた
        var (files, dropped) = result;
        droppedFolders = dropped;
        picked = files.Length > 1 || dropped.Length > 0 ? files : null;
        modelPath = files.FirstOrDefault() ?? paths.Except(dropped).FirstOrDefault();
        folders = dropped.Concat((picked ?? (modelPath is null ? [] : [modelPath])).Where(f => !dropped.Any(d => IsUnder(d, f))).Select(FolderOf))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ShowModel();
    }

    static (string[] Files, string[] Dropped) Find(string[] paths, CancellationToken cancel)
    {
        var dropped = paths.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var files = paths
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".glb" or ".gltf" && File.Exists(p))
            .OrderBy(Path.GetFileName, NameOrder).ThenBy(p => p, NameOrder);
        return (files.Concat(ModelsUnder(dropped, cancel)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), dropped);
    }

    static IEnumerable<string> ModelsUnder(string[] roots, CancellationToken cancel)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        return roots.SelectMany(root => new FileSystemEnumerable<string>(root, (ref FileSystemEntry e) => e.ToFullPath(), options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && e.FileName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase),
                // リンク先が上の階層だと終わらなくなるので、リンクの中には入らない
                ShouldRecursePredicate = (ref FileSystemEntry e) => !cancel.IsCancellationRequested
                    && !e.FileName.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                    && ((e.Attributes & FileAttributes.ReparsePoint) == 0 || new DirectoryInfo(e.ToFullPath()).LinkTarget is null),
            }
            .OrderBy(FolderOf, NameOrder).ThenBy(Path.GetFileName, NameOrder));
    }

    static bool IsUnder(string folder, string path) =>
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // 「フォルダ番号/そこからの相対パス」
    string IdOf(string path)
    {
        var index = Array.FindIndex(folders, f => IsUnder(f, path));
        return index + "/" + Path.GetRelativePath(folders[index], path).Replace('\\', '/');
    }

    static string FolderOf(string path) => Path.GetDirectoryName(path) ?? path;

    void ShowModel()
    {
        Watch();
        var query = modelPath is not null ? "?model=" + Uri.EscapeDataString(IdOf(modelPath))
            : droppedFolders.Length > 0 ? "?empty=" + Uri.EscapeDataString(droppedFolders[0])
            : "";
        view.CoreWebView2.Navigate(Origin + "index.html" + query);
    }

    void Watch()
    {
        foreach (var old in watchers) old.Dispose();
        changed.Stop();
        changedIds.Clear();
        watchers = folders.Select(WatchFolder).OfType<FileSystemWatcher>().ToArray();
    }

    FileSystemWatcher? WatchFolder(string folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                Filters = { "*.glb", "*.gltf" },
                IncludeSubdirectories = droppedFolders.Contains(folder),
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                SynchronizingObject = this,
            };
            watcher.Changed += (_, e) => NoteChange(IdOf(e.FullPath));
            watcher.Created += (_, e) => NoteChange(IdOf(e.FullPath));
            watcher.Renamed += (_, e) => NoteChange(IdOf(e.FullPath)); // 別名で書いてから置き換えるソフトもある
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
            var body = name == "files" ? await Task.Run(() => ListModels(new Uri(uri).Query == "?rescan"))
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
    MemoryStream ListModels(bool rescan)
    {
        if (rescan && droppedFolders is { Length: > 0 } dropped)
        {
            var kept = picked!.Where(f => !dropped.Any(d => IsUnder(d, f)));
            var latest = kept.Concat(ModelsUnder(dropped, default)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (droppedFolders == dropped) picked = latest;
        }
        IEnumerable<FileInfo> found = picked is not null ? picked.Select(p => new FileInfo(p)).Where(f => f.Exists)
            : folders.Length == 0 ? []
            : new DirectoryInfo(folders[0]).EnumerateFiles("*.glb").OrderBy(f => f.Name, NameOrder);
        var files = found
            .Select(f => new
            {
                id = IdOf(f.FullName),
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
        var full = Path.GetFullPath(Path.Combine(folders[index], id[(slash + 1)..]));
        if (!IsUnder(folders[index], full) || !File.Exists(full)) return null;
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
