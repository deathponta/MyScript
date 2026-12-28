using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using ComData = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace PonExplorer;

// 画面の画素での位置。Windows の POINT と同じ並び
readonly record struct ScreenPoint(int X, int Y);

// ファイルをフォルダへ落とす。移動かコピーかの判断、名前が重なった時の確認、取り込みは、
// エクスプローラーと同じ Windows の処理に任せる。7-Zip のように、落とした後でファイルを作るソフトからも受け取れる
sealed class FolderDrop
{
    const DragDropKeyStates Buttons = DragDropKeyStates.LeftMouseButton | DragDropKeyStates.RightMouseButton | DragDropKeyStates.MiddleMouseButton;

    object? data;
    string? folder;
    string[] paths = [];
    bool? onlyFiles;
    IDropTarget? target;
    DragDropKeyStates button;

    // フォルダを含まない。ディスクを見るのは 1 回のドラッグにつき 1 度だけ
    public bool OnlyFiles(DragEventArgs e)
    {
        Take(e);
        return onlyFiles ??= paths.Length > 0 && !paths.Any(Directory.Exists);
    }

    // そのフォルダへ落とすとどうなるか。受け取れなければ None
    public DragDropEffects Over(DragEventArgs e, string? into, ScreenPoint at)
    {
        button = e.KeyStates & Buttons;
        return Over(e, into, at, e.KeyStates);
    }

    DragDropEffects Over(DragEventArgs e, string? into, ScreenPoint at, DragDropKeyStates keys)
    {
        Take(e);
        var effect = (int)e.AllowedEffects;
        if (into is null or PathText.Computer || !Accepts(into, keys)) into = null;
        if (into != folder)
        {
            Leave();
            if (into is null || Open(into) is not { } opened) return DragDropEffects.None;
            if (opened.DragEnter((ComData)e.Data, (int)keys, at, ref effect) != 0) return DragDropEffects.None;
            (folder, target) = (into, opened);
            effect = (int)e.AllowedEffects;
        }
        if (target is null || target.DragOver((int)keys, at, ref effect) != 0) return DragDropEffects.None;
        // フォルダは自分の中へは入らない。ショートカットなら作れる
        return (DragDropEffects)effect != DragDropEffects.Link && paths.Any(p => PathText.Within(into!, p)) ? DragDropEffects.None : (DragDropEffects)effect;
    }

    // 終わるまで戻らない。渡す側のソフトは、戻った直後に元のファイルを片付けることがある。
    // 元と同じフォルダへのコピーは、付ける名前が Windows と違うので duplicate に任せる
    public DragDropEffects Drop(DragEventArgs e, string? into, ScreenPoint at, Action<string[], string> duplicate)
    {
        // 離した後なので e にはボタンが入っていない。そのまま伝えると、右ボタンのドラッグと見なされてメニューが出る
        var planned = Over(e, into, at, e.KeyStates | button);
        if (planned == DragDropEffects.None) return DragDropEffects.None;
        if (planned == DragDropEffects.Copy && (button & DragDropKeyStates.RightMouseButton) == 0 && paths.Any(p => PathText.IsIn(p, into!)))
        {
            Leave();
            data = null;
            duplicate(paths, into!);
            return DragDropEffects.Copy;
        }
        // 右ボタンでは、移動かコピーかをこの後のメニューで選ぶ
        var step = planned == DragDropEffects.Move || (button & DragDropKeyStates.RightMouseButton) != 0 ? UndoLog.Moved(paths, into!)
            : planned == DragDropEffects.Copy ? UndoLog.Copied : null;
        var effect = (int)e.AllowedEffects;
        var (chosen, given) = (target!, (ComData)e.Data);
        (target, folder, data) = (null, null, null);
        if (chosen.Drop(given, (int)e.KeyStates, at, ref effect) != 0) return DragDropEffects.None;
        UndoLog.Note(step);
        return (DragDropEffects)effect;
    }

    public void Leave()
    {
        target?.DragLeave();
        (target, folder) = (null, null);
    }

    void Take(DragEventArgs e)
    {
        if (ReferenceEquals(data, e.Data)) return;
        Leave();
        (data, onlyFiles) = (e.Data, null);
        paths = e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] ?? [] : [];
    }

    // 元と同じフォルダへ落としても何もしない。Ctrl なら複製、右ボタンならメニューが出る
    bool Accepts(string into, DragDropKeyStates keys) =>
        !paths.Contains(into, StringComparer.OrdinalIgnoreCase)
        && ((keys & (DragDropKeyStates.ControlKey | DragDropKeyStates.RightMouseButton)) != 0
            || paths.Length == 0 || !paths.All(p => PathText.IsIn(p, into)));

    static IDropTarget? Open(string folder)
    {
        try { return (IDropTarget)ShellMenu.Bind(folder, ShellMenu.ForSelection, typeof(IDropTarget).GUID); }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException or InvalidCastException) { return null; }
    }

    [ComImport, Guid("00000122-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropTarget
    {
        [PreserveSig] int DragEnter(ComData data, int keys, ScreenPoint at, ref int effect);
        [PreserveSig] int DragOver(int keys, ScreenPoint at, ref int effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(ComData data, int keys, ScreenPoint at, ref int effect);
    }
}
