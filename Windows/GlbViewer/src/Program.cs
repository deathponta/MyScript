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

    static readonly StringComparer NameOrder = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    string? modelPath;
    string[] folders = [];  // 読んでよいフォルダ。URL の model/<番号>/ がこの順番を指す
    string[]? picked;       // まとめて渡されたファイル。null なら modelPath のフォルダを一覧にする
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
    }

    async Task StartAsync()
    {
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlbViewer");
            await view.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, dataDir));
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
            var paths = e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).ToArray();
            if (paths.Length == 0) return;
            Select(paths);
            ShowModel();
        };
        ShowModel();
        view.Focus();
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
        var query = modelPath is null ? "" : "?model=" + Uri.EscapeDataString("0/" + Path.GetFileName(modelPath));
        view.CoreWebView2.Navigate(Origin + "index.html" + query);
    }

    static Stream? Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name);

    async Task<CoreWebView2WebResourceResponse> RespondAsync(CoreWebView2Environment env, string uri)
    {
        var name = Uri.UnescapeDataString(new Uri(uri).AbsolutePath).TrimStart('/');
        try
        {
            var body = name == "files" ? await Task.Run(ListModels)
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
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
