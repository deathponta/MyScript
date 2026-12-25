using System.Reflection;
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
        Application.Run(new ViewerForm(args.Length > 0 ? Path.GetFullPath(args[0]) : null));
    }
}

sealed class ViewerForm : Form
{
    const string Origin = "https://glbviewer.invalid/";
    const string ModelPrefix = "model/";

    readonly string? modelPath;
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x2b, 0x2d, 0x30) };

    public ViewerForm(string? path)
    {
        modelPath = path;
        Text = path is null ? "GLB Viewer" : Path.GetFileName(path);
        BackColor = view.DefaultBackgroundColor;
        ClientSize = new Size(LogicalToDeviceUnits(1100), LogicalToDeviceUnits(760));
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
        core.WebResourceRequested += (_, e) => e.Response = Respond(core.Environment, e.Request.Uri);
        core.DocumentTitleChanged += (_, _) => Text = core.DocumentTitle;
        core.WindowCloseRequested += (_, _) => Close();
        core.NewWindowRequested += (_, e) => e.Handled = true;

        var query = modelPath is null ? "" : "?model=" + Uri.EscapeDataString(Path.GetFileName(modelPath));
        core.Navigate(Origin + "index.html" + query);
        view.Focus();
    }

    CoreWebView2WebResourceResponse Respond(CoreWebView2Environment env, string uri)
    {
        var name = Uri.UnescapeDataString(new Uri(uri).AbsolutePath).TrimStart('/');
        try
        {
            var body = name.StartsWith(ModelPrefix, StringComparison.Ordinal)
                ? OpenModelFile(name[ModelPrefix.Length..])
                : Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (body is not null)
                return env.CreateWebResourceResponse(body, 200, "OK", $"Content-Type: {MimeType(name)}\nCache-Control: no-store");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return env.CreateWebResourceResponse(null, 500, "Read Error", "");
        }
        return env.CreateWebResourceResponse(null, 404, "Not Found", "");
    }

    // .gltf が参照する .bin と画像も読むため、モデルと同じフォルダ以下だけを開ける
    FileStream? OpenModelFile(string relative)
    {
        if (modelPath is null) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(modelPath)!);
        var full = Path.GetFullPath(Path.Combine(root, relative));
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
