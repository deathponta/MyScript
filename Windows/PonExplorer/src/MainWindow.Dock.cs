using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;

namespace PonExplorer;

// 別の窓へ渡すタブの中身。X と Y は落とした場所(画面の画素)
public sealed record TabParcel(string Folder, string[] Back, string[] Forward, string? Extension, string Search,
    string[] Selection, double Offset, int X, int Y);

// タブを別の窓のタブ列へ入れる。窓は別々に起動した PonExplorer のこともあるので、ウィンドウメッセージで渡す
public partial class MainWindow
{
    const int CopyData = 0x4A, ClipboardChanged = 0x31D, DeviceChange = 0x219, DeviceArrived = 0x8000, DeviceGone = 0x8004;
    const uint RootWindow = 2, AbortIfHung = 2;
    const uint HoverWait = 100, DropWait = 3000;

    // 使い方: wParam が 1 なら「ここへ入れられるか」(lParam は画面の座標)、0 なら「離れた」
    static readonly uint DockMessage = RegisterWindowMessage("PonExplorer.DockTab.1");

    IntPtr dockTarget; // 今ポインターの下にあり、タブを受け取れる窓

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(Handle)!.AddHook(DockHook);
        AddClipboardFormatListener(Handle);
        PaintTitle();
    }

    IntPtr Handle => new WindowInteropHelper(this).Handle;

    // ---- 送る側 ----

    void FindDock(Point screen)
    {
        var under = GetAncestor(WindowFromPoint(new ScreenPoint((int)screen.X, (int)screen.Y)), RootWindow);
        if (under == Handle || !IsWpfWindow(under) || !Ask(under, 1, screen)) under = IntPtr.Zero;
        if (under != dockTarget) LeaveDock();
        dockTarget = under;
    }

    void LeaveDock()
    {
        if (dockTarget != IntPtr.Zero) Ask(dockTarget, 0, default);
        dockTarget = IntPtr.Zero;
    }

    static bool Ask(IntPtr window, int hover, Point screen)
    {
        var at = (int)screen.Y << 16 | (int)screen.X & 0xFFFF;
        return SendMessageTimeout(window, DockMessage, hover, at, AbortIfHung, HoverWait, out var answer) != 0 && answer != 0;
    }

    // 受け取られた時だけ、こちらのタブを消す
    bool DockInto(IntPtr window, Tab target, Point screen)
    {
        if (target == tab)
        {
            (target.Selection, var offset) = KeptPlace();
            target.Offset = offset ?? 0;
        }
        var parcel = new TabParcel(target.Folder, [.. target.Back], [.. target.Forward], target.Extension, target.Search,
            [.. target.Selection], target.Offset, (int)screen.X, (int)screen.Y);
        if (!Send(window, JsonSerializer.SerializeToUtf8Bytes(parcel))) return false;
        if (tabs.Count == 1) Close();
        else RemoveTab(target);
        return true;
    }

    static bool Send(IntPtr window, byte[] bytes)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var data = new CopyDataStruct { Kind = (IntPtr)DockMessage, Size = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            return SendCopyData(window, CopyData, 0, ref data, AbortIfHung, DropWait, out var answer) != 0 && answer != 0;
        }
        finally
        {
            pinned.Free();
        }
    }

    // 関係の無いソフトの窓には何も送らない
    static bool IsWpfWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        return name.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal);
    }

    // ---- 受け取る側 ----

    IntPtr DockHook(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == (int)DockMessage)
        {
            handled = true;
            var at = (int)(long)lParam;
            var slot = wParam == 1 ? DockSlot(new Point((short)at, (short)(at >> 16))) : null;
            ShowDockLine(slot);
            return slot is null ? 0 : 1;
        }
        if (message == ClipboardChanged)
        {
            CutFiles.DropStale();
            FileList.ShowCut();
        }
        if (message == DeviceChange && wParam is DeviceArrived or DeviceGone && AtComputer) ScheduleReload();
        if (message != CopyData) return 0;
        var data = Marshal.PtrToStructure<CopyDataStruct>(lParam);
        if (data.Kind != (IntPtr)DockMessage || data.Size <= 0) return 0;
        handled = true;
        ShowDockLine(null);
        var bytes = new byte[data.Size];
        Marshal.Copy(data.Data, bytes, 0, bytes.Length);
        if (ReadParcel(bytes) is not { } parcel || DockSlot(new Point(parcel.X, parcel.Y)) is not { } index) return 0;
        // 送り手を待たせたまま画面を作り替えない
        Dispatcher.BeginInvoke(() => Adopt(parcel, index));
        return 1;
    }

    static TabParcel? ReadParcel(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<TabParcel>(bytes) is
                { Folder.Length: > 0, Back: not null, Forward: not null, Search: not null, Selection: not null } parcel ? parcel : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // タブ列の高さなら、フィルタの上でもタイトルバーの上でも受け取る。入る位置は一番近いタブの境目
    int? DockSlot(Point screen)
    {
        if (tabs.Count == 0) return null;
        var y = TabBar.PointFromScreen(screen).Y;
        if (y < -TearDistance || y > TabBar.ActualHeight) return null;
        return TabSlot(TabStrip.PointFromScreen(screen).X);
    }

    int TabSlot(double x) => Math.Clamp((int)Math.Round(x / (TabStrip.ActualWidth / tabs.Count)), 0, tabs.Count);

    void ShowDockLine(int? slot)
    {
        TabDockLine.Visibility = slot is null ? Visibility.Collapsed : Visibility.Visible;
        if (slot is { } index) TabDockLine.Margin = new Thickness(Math.Max(0, index * TabStrip.ActualWidth / tabs.Count - TabDockLine.Width / 2), 2, 0, 2);
    }

    async void Adopt(TabParcel parcel, int index)
    {
        // Stack は列挙すると逆順になるので、元の順へ戻す
        var added = new Tab(parcel.Folder)
        {
            Back = new(parcel.Back.Reverse()),
            Forward = new(parcel.Forward.Reverse()),
            Extension = parcel.Extension,
            Search = parcel.Search,
            Selection = parcel.Selection,
            Offset = parcel.Offset,
        };
        tabs.Insert(Math.Min(index, tabs.Count), added);
        // 選択、フィルタ、スクロール位置は、一覧が無いと戻せない
        try { added.Entries = await Task.Run(() => Entry.Read(added.Folder, CancellationToken.None, showHidden: showHidden)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { } // 表に出した時に理由を出す
        if (tabs.Contains(added)) TabStrip.SelectedItem = added;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CopyDataStruct
    {
        public IntPtr Kind;
        public int Size;
        public IntPtr Data;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(ScreenPoint point);

    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr window, uint kind);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, StringBuilder name, int size);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint wait, out IntPtr answer);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendCopyData(IntPtr window, uint message, IntPtr wParam, ref CopyDataStruct data, uint flags, uint wait, out IntPtr answer);
}
