using System.IO;
using System.Runtime.InteropServices;

namespace PonExplorer;

// Shell.Application のごみ箱 (Namespace 10)。元の場所と名前で探し、undelete で元の場所へ戻す
static class RecycleBin
{
    public static List<string> Restore(IEnumerable<string> paths)
    {
        var wanted = paths.ToList();
        var restored = new List<string>();
        if (wanted.Count == 0) return restored;

        dynamic? shell = null, bin = null, items = null;
        var found = new List<(dynamic Item, string Original)>();
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            if (shell is null) return restored;
            bin = shell.Namespace(10);
            items = bin.Items();
            for (var i = 0; i < (int)items.Count; i++)
            {
                dynamic item = items.Item(i);
                var kept = false;
                try
                {
                    var folder = bin.GetDetailsOf(item, 1) as string;
                    var name = item.Name as string;
                    if (folder is null || name is null) continue;
                    var original = Path.Combine(folder, name);
                    if (wanted.Exists(p => string.Equals(p, original, StringComparison.OrdinalIgnoreCase)))
                    {
                        found.Add((item, original));
                        kept = true;
                    }
                }
                catch (Exception e) when (e is COMException or InvalidOperationException or InvalidCastException) { }
                finally
                {
                    if (!kept) Marshal.FinalReleaseComObject(item);
                }
            }
            foreach (var (item, original) in found)
            {
                try
                {
                    item.InvokeVerb("undelete");
                    restored.Add(original);
                }
                catch (Exception e) when (e is COMException or InvalidOperationException or InvalidCastException) { }
                finally { Marshal.FinalReleaseComObject(item); }
            }
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or InvalidCastException)
        {
            // ごみ箱が見えない時は、戻せた分だけ返す
        }
        finally
        {
            if (items is not null) Marshal.FinalReleaseComObject(items);
            if (bin is not null) Marshal.FinalReleaseComObject(bin);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
        }
        return restored;
    }
}
