using System.Globalization;
using System.IO;

namespace PonExplorer;

static class PathText
{
    // ドライブの一覧。他の行き先は全部絶対パスなので、取り違えない
    public const string Computer = "PC";

    // 貼り付けた文字列を絶対パスにする。パスとして読めなければ空文字
    public static string Normalize(string input, string currentFolder)
    {
        var text = input.Split('\r', '\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1].Trim();
        if (text.Length == 0) return "";
        if (text.Equals(Computer, StringComparison.OrdinalIgnoreCase)) return Computer; // 今のフォルダの中にある「PC」へは .\PC で行ける
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var uri)) text = uri.LocalPath;
        text = Environment.ExpandEnvironmentVariables(text);
        if (text.Length == 2 && char.IsAsciiLetter(text[0]) && text[1] == ':') text += '\\';
        try
        {
            if (currentFolder == Computer && !Path.IsPathFullyQualified(text)) return "";
            var full = currentFolder.Length > 0 && currentFolder != Computer ? Path.GetFullPath(text, currentFolder) : Path.GetFullPath(text);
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

    // path が folder のすぐ下にある
    public static bool IsIn(string path, string folder) => string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase);

    // 拡張子の前に「_copy」を付ける。使われていれば「_copy2」から順に空きを探す
    public static string CopyName(string name, bool isFolder, Func<string, bool> taken)
    {
        var stem = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0) stem = name; // .gitignore など
        var extension = name[stem.Length..];
        var copy = $"{stem}_copy{extension}";
        for (var i = 2; taken(copy); i++) copy = $"{stem}_copy{i}{extension}";
        return copy;
    }

    public static List<(string Name, string Path)> Crumbs(string folder)
    {
        if (folder == Computer) return [(Computer, Computer)];
        var crumbs = new List<(string, string)>();
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent) crumbs.Insert(0, (dir.Name, dir.FullName));
        return crumbs;
    }
}
