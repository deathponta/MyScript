using System.Globalization;
using System.IO;

namespace PonExplorer;

static class PathText
{
    // 貼り付けた文字列を絶対パスにする。パスとして読めなければ空文字
    public static string Normalize(string input, string currentFolder)
    {
        var text = input.Split('\r', '\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1].Trim();
        if (text.Length == 0) return "";
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var uri)) text = uri.LocalPath;
        text = Environment.ExpandEnvironmentVariables(text);
        if (text.Length == 2 && char.IsAsciiLetter(text[0]) && text[1] == ':') text += '\\';
        try
        {
            var full = currentFolder.Length > 0 ? Path.GetFullPath(text, currentFolder) : Path.GetFullPath(text);
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 1023.5 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(value < 9.95 ? "0.#" : "0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    // エクスプローラーと同じく、端数は切り上げる
    public static string Kilobytes(long bytes) => ((bytes + 1023) / 1024).ToString("N0") + " KB";

    // path が folder 自身か、その下にある
    public static bool Within(string path, string folder) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path.Length == folder.Length || folder.EndsWith('\\') || path[folder.Length] == '\\');

    public static List<(string Name, string Path)> Crumbs(string folder)
    {
        var crumbs = new List<(string, string)>();
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent) crumbs.Insert(0, (dir.Name, dir.FullName));
        return crumbs;
    }
}
