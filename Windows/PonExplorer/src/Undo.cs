using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace PonExplorer;

// From にあった物が To へ動いた。Taken は、先に同じ名前の物があったので、To が動かした物とは言い切れない印
sealed record Change(string From, string To, bool Taken)
{
    public bool CanRevert => !Taken && Path.Exists(To) && (!Path.Exists(From) || string.Equals(From, To, StringComparison.OrdinalIgnoreCase));
}

// Changes が空でも、DeletedPaths があればごみ箱から戻せる作業
sealed record Step(string Name, List<Change> Changes, string[] DeletedPaths);

// Ctrl+Z で戻す作業。戻せるのは名前の変更と移動だけ。間にコピーや削除があった時に、
// 気付かないままもっと前の作業を戻さないよう、それらも覚えておく
static class UndoLog
{
    const int Limit = 50;
    static readonly List<Step> steps = [];

    public static Step Copied => new("コピー", [], []);
    public static Step Deleted(IEnumerable<string> paths) => new("削除", [], [.. paths]);

    public static void Note(Step? step)
    {
        if (step is null) return;
        steps.Add(step);
        if (steps.Count > Limit) steps.RemoveAt(0);
    }

    public static Step? Take()
    {
        if (steps.Count == 0) return null;
        var last = steps[^1];
        steps.RemoveAt(steps.Count - 1);
        return last;
    }

    // 動かす前に呼ぶ。実際に動いたかどうかは、戻す時にファイルを見て決める
    public static Step Renamed(string from, string to) => new("名前の変更", [Plan(from, to)], []);

    public static Step Moved(IEnumerable<string> paths, string into) => new("移動", paths
        .Where(p => Path.GetFileName(p).Length > 0 && !string.Equals(Path.GetDirectoryName(p), into, StringComparison.OrdinalIgnoreCase))
        .Select(p => Plan(p, Path.Combine(into, Path.GetFileName(p)))).ToList(), []);

    // 直前の作業で folder が動いた先。動いていなければ null
    public static string? MovedTo(string folder) => steps.LastOrDefault()?.Changes
        .Find(c => !c.Taken && string.Equals(c.From, folder, StringComparison.OrdinalIgnoreCase) && Directory.Exists(c.To))?.To;

    // クリップボードの中身を into へ貼り付ける時の記録
    public static Step? Pasted(IDataObject? data, string into) =>
        data?.GetData(DataFormats.FileDrop) is string[] paths && CutFiles.IsCut(data) ? Moved(paths, into) : Copied;

    static Change Plan(string from, string to) =>
        new(from, to, Path.Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase));
}

// 切り取ったまま、まだ貼り付けていないファイル。クリップボードが別の物に変わるまで絵を薄く出す
static class CutFiles
{
    const string Effect = "Preferred DropEffect"; // 切り取りかコピーかを、貼り付ける側へ伝える Windows の決まり
    static readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    static uint stamp;

    public static bool Has(string path) => paths.Contains(path);

    public static void Tag(DataObject data) => data.SetData(Effect, new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Move)));

    public static bool IsCut(IDataObject data) =>
        data.GetData(Effect) is MemoryStream { Length: >= 4 } bytes && (bytes.ToArray()[0] & (int)DragDropEffects.Move) != 0;

    public static void Mark(IEnumerable<string> cut)
    {
        paths.Clear();
        paths.UnionWith(cut);
        stamp = GetClipboardSequenceNumber();
    }

    public static void DropStale()
    {
        if (paths.Count > 0 && GetClipboardSequenceNumber() != stamp) paths.Clear();
    }

    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();
}
