using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace PonExplorer;

// Windows のエクスプローラーと同じ右クリックメニュー。中身は Windows と、PC に入っているソフトが出す
sealed class ShellMenu : IDisposable
{
    public const uint CanRename = 0x10;
    const uint ItemMenu = 0x80, ExtendedVerbs = 0x100;
    const int ShellFirst = 0x100, ShellLast = 0x7FFF;

    readonly IntPtr window;
    readonly List<Action?> own = [];
    readonly List<IntPtr> ids = []; // メニューが後から見に来るので、閉じるまで残す
    IContextMenu? shell;

    ShellMenu(IntPtr window) => this.window = window;

    public IntPtr Handle { get; } = CreatePopupMenu();

    // 選んだ物のメニュー。別々のフォルダの物が混ざっていてもよい
    public static ShellMenu ForItems(IntPtr window, IReadOnlyList<string> paths, uint flags = 0)
    {
        var menu = new ShellMenu(window);
        return menu.Fill(() => menu.ItemsMenu(paths), flags | ItemMenu);
    }

    // フォルダの余白のメニュー
    public static ShellMenu ForFolder(IntPtr window, string folder) => new ShellMenu(window).Fill(() => FolderMenu(folder), 0);

    // 消えたフォルダのブックマークなど、Windows に聞けない物は自前の項目だけになる
    public static ShellMenu Empty(IntPtr window) => new(window);

    ShellMenu Fill(Func<IContextMenu> open, uint flags)
    {
        try
        {
            shell = open();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) flags |= ExtendedVerbs;
            Marshal.ThrowExceptionForHR(shell.QueryContextMenu(Handle, 0, ShellFirst, ShellLast, flags));
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException or InvalidCastException) { }
        return this;
    }

    IContextMenu ItemsMenu(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var id, 0, out _));
            ids.Add(id);
        }
        IntPtr[] list = [.. ids];
        if (paths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1) return MixedMenu(list);
        Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists(list.Length, list, out var items));
        return (IContextMenu)items.BindToHandler(IntPtr.Zero, ForSelection, typeof(IContextMenu).GUID);
    }

    // 親フォルダが違う物は、デスクトップを共通の親として 1 つのメニューにする
    IContextMenu MixedMenu(IntPtr[] list)
    {
        var pinned = GCHandle.Alloc(list, GCHandleType.Pinned);
        var desktop = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(SHGetDesktopFolder(out desktop));
            var request = new MenuRequest { Window = window, Folder = desktop, Count = list.Length, Items = pinned.AddrOfPinnedObject() };
            Marshal.ThrowExceptionForHR(SHCreateDefaultContextMenu(ref request, typeof(IContextMenu).GUID, out var menu));
            return menu;
        }
        finally
        {
            pinned.Free();
            if (desktop != IntPtr.Zero) Marshal.Release(desktop);
        }
    }

    static IContextMenu FolderMenu(string folder) => (IContextMenu)Bind(folder, ForBackground, typeof(IContextMenu).GUID);

    public static object Bind(string path, Guid handler, Guid kind) => Item(path).BindToHandler(IntPtr.Zero, handler, kind);

    static IShellItem Item(string path)
    {
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem).GUID, out var item));
        return item;
    }

    // PonExplorer の項目は、太字の「開く」のすぐ下に入れる。それが無いメニューでは一番上。
    // 動作が null の項目は、薄く出して押せなくする
    public void Add(params (string Text, Action? Run)[] commands)
    {
        if (commands.Length == 0) return;
        var at = GetMenuDefaultItem(Handle, true, 0) + 1;
        foreach (var (text, run) in commands)
        {
            own.Add(run);
            InsertMenu(Handle, at++, ByPosition | (run is null ? Grayed : 0), own.Count, text);
        }
        if (at < GetMenuItemCount(Handle)) InsertMenu(Handle, at, ByPosition | Separator, 0, null);
        TrimSeparators();
    }

    public void Remove(params string[] verbs)
    {
        for (var at = GetMenuItemCount(Handle) - 1; at >= 0; at--)
            if (verbs.Contains(Verb(GetMenuItemID(Handle, at)))) DeleteMenu(Handle, at, ByPosition);
        TrimSeparators();
    }

    void TrimSeparators()
    {
        var last = true;
        for (var at = GetMenuItemCount(Handle) - 1; at >= 0; at--)
        {
            var separator = IsSeparator(at);
            if (separator && (last || at == 0)) DeleteMenu(Handle, at, ByPosition);
            last = separator;
        }
    }

    bool IsSeparator(int at)
    {
        var info = new MenuItemInfo { Size = Marshal.SizeOf<MenuItemInfo>(), Mask = 0x100 };
        return GetMenuItemInfo(Handle, at, true, ref info) && (info.Type & Separator) != 0;
    }

    // 選ばれた項目の番号。何も選ばずに閉じたら 0
    public int Track(int x, int y)
    {
        var source = HwndSource.FromHwnd(window)!;
        source.AddHook(Hook);
        try { return TrackPopupMenuEx(Handle, ReturnCommand | RightButton, x, y, window, IntPtr.Zero); }
        finally { source.RemoveHook(Hook); }
    }

    // 「送る」や「新規作成」の中身は、開かれた時にソフト側が作る
    IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is not (InitMenuPopup or DrawItem or MeasureItem or MenuChar)) return 0;
        IntPtr result = message is DrawItem or MeasureItem ? 1 : 0;
        if (shell is IContextMenu3 newer) handled = newer.HandleMenuMsg2(message, wParam, lParam, out result) == 0;
        else if (shell is IContextMenu2 older && message != MenuChar) handled = older.HandleMenuMsg(message, wParam, lParam) == 0;
        return result;
    }

    // PonExplorer の項目なら、その動作
    public Action? Own(int id) => id > 0 && id <= own.Count ? own[id - 1] : null;

    // その動作の項目の番号。無ければ 0
    public int Find(string verb)
    {
        for (var at = 0; at < GetMenuItemCount(Handle); at++)
            if (GetMenuItemID(Handle, at) is var id && Verb(id) == verb) return id;
        return 0;
    }

    // 言語に左右されない項目の名前。"open" など。付けていないソフトもある
    public string Verb(int id)
    {
        if (shell is null || id is < ShellFirst or > ShellLast) return "";
        const int size = 260;
        var buffer = Marshal.AllocCoTaskMem(size * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            return shell.GetCommandString(id - ShellFirst, UnicodeVerb, IntPtr.Zero, buffer, size) == 0 ? Marshal.PtrToStringUni(buffer) ?? "" : "";
        }
        catch (Exception e) when (e is COMException or NotImplementedException or ArgumentException or InvalidCastException)
        {
            return "";
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    // wait なら、終わるまで戻らない
    public void Invoke(int id, string folder, int x, int y, bool wait = false)
    {
        var ansi = Marshal.StringToCoTaskMemAnsi(folder);
        var unicode = Marshal.StringToCoTaskMemUni(folder);
        try
        {
            var command = new InvokeInfo
            {
                Size = Marshal.SizeOf<InvokeInfo>(),
                Mask = UnicodeInfo | HasPoint | (wait ? 0 : MayRunLater)
                    | (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? ShiftDown : 0) | (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? ControlDown : 0),
                Window = window,
                Verb = id - ShellFirst,
                VerbW = id - ShellFirst,
                Directory = ansi,
                DirectoryW = unicode,
                Show = 1,
                X = x,
                Y = y,
            };
            var result = shell!.InvokeCommand(ref command);
            if (!Cancelled(result)) Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ansi);
            Marshal.FreeCoTaskMem(unicode);
        }
    }

    // 同じ名前がある時や権限が要る時の確認は Windows が出す。エクスプローラーの Ctrl+Z で戻せる
    public static void Rename(IntPtr window, string path, string name) => Work(window, 0, work => work.RenameItem(Item(path), name, IntPtr.Zero));

    // ごみ箱へ送る。ごみ箱の無い場所では、完全に消してよいか Windows が聞く
    // 削除が長い間続く時に進み具合を出す Windows の画面は、別スレッドで動かす。
    // UI スレッドで待つと、画面の入力がその間受け付けなくなる
    public static Task RecycleAsync(IntPtr window, IEnumerable<string> paths) => WorkAsync(window, RecycleOnDelete | WarnIfPermanent, work =>
    {
        foreach (var path in paths) work.DeleteItem(Item(path), IntPtr.Zero);
    });

    // 動いた物を、元のフォルダの元の名前へ戻す。先に別の物がある時は Windows が聞く
    public static Task RestoreAsync(IntPtr window, IEnumerable<Change> changes) => WorkAsync(window, 0, work =>
    {
        foreach (var (from, to, _) in changes)
        {
            var (folder, name) = (Path.GetDirectoryName(from)!, Path.GetFileName(from));
            if (string.Equals(folder, Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase)) work.RenameItem(Item(to), name, IntPtr.Zero);
            else work.MoveItem(Item(to), Item(folder), name, IntPtr.Zero);
        }
    });

    // into にある物は「_copy」を付けて複製し、他の場所の物は同じ名前でコピーする。できる物のパスを返す
    public static async Task<List<string>> CopyAsync(IntPtr window, IEnumerable<string> paths, string into)
    {
        var plan = new List<(string From, string Name)>();
        foreach (var path in paths)
            plan.Add((path, PathText.IsIn(path, into)
                ? PathText.CopyName(Path.GetFileName(path), Directory.Exists(path), name => Path.Exists(Path.Combine(into, name)) || plan.Exists(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                : Path.GetFileName(path)));
        await WorkAsync(window, 0, work =>
        {
            foreach (var (from, name) in plan) work.CopyItem(Item(from), Item(into), name, IntPtr.Zero);
        });
        return plan.ConvertAll(p => Path.Combine(into, p.Name));
    }

    static void Work(IntPtr window, uint flags, Action<IFileOperation> plan)
    {
        var work = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
        work.SetOwnerWindow(window);
        work.SetOperationFlags(AllowUndo | AddUndoRecord | ShowElevation | flags);
        plan(work);
        var result = work.PerformOperations();
        if (!Cancelled(result)) Marshal.ThrowExceptionForHR(result);
    }

    // PerformOperations は呼び出し側で終わるまで戻らない。進み具合の画面が出る間は
    // UI スレッドを止めないよう、STA スレッドで動かし、終わるまで待たずに返す
    static Task WorkAsync(IntPtr window, uint flags, Action<IFileOperation> plan)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { Work(window, flags, plan); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    public static bool ShowProperties(IntPtr window, string path) => SHObjectProperties(window, FilePath, path, null);

    // ユーザーが確認画面で取り消した
    static bool Cancelled(int result) => result is unchecked((int)0x800704C7) or unchecked((int)0x80270000);

    public void Dispose()
    {
        DestroyMenu(Handle);
        if (shell is not null) Marshal.ReleaseComObject(shell);
        shell = null;
        ids.ForEach(Marshal.FreeCoTaskMem);
        ids.Clear();
    }

    // ---- Windows との境目 ----

    const int InitMenuPopup = 0x117, DrawItem = 0x2B, MeasureItem = 0x2C, MenuChar = 0x120;
    const uint ByPosition = 0x400, Grayed = 0x1,Separator = 0x800, ReturnCommand = 0x100, RightButton = 0x2, UnicodeVerb = 4, FilePath = 2;
    const int UnicodeInfo = 0x4000, MayRunLater = 0x100000, ShiftDown = 0x10000000, HasPoint = 0x20000000, ControlDown = 0x40000000;
    const uint AllowUndo = 0x40, ShowElevation = 0x40000, AddUndoRecord = 0x20000000, RecycleOnDelete = 0x80000, WarnIfPermanent = 0x4000;

    public static readonly Guid ForSelection = new("3981e225-f559-11d3-8e3a-00c04f6837d5");
    static readonly Guid ForBackground = new("3981e226-f559-11d3-8e3a-00c04f6837d5");

    [StructLayout(LayoutKind.Sequential)]
    struct InvokeInfo
    {
        public int Size, Mask;
        public IntPtr Window, Verb, Parameters, Directory;
        public int Show, HotKey;
        public IntPtr Icon, Title, VerbW, ParametersW, DirectoryW, TitleW;
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MenuRequest
    {
        public IntPtr Window, Callback, FolderId, Folder;
        public int Count;
        public IntPtr Items, Association;
        public int KeyCount;
        public IntPtr Keys;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MenuItemInfo
    {
        public int Size;
        public uint Mask, Type, State;
        public int Id;
        public IntPtr SubMenu, Checked, Unchecked, Data, Text;
        public int TextLength;
        public IntPtr Bitmap;
    }

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, int at, int first, int last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(IntPtr id, uint kind, IntPtr reserved, IntPtr text, int size);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu2
    {
        void Skip1();
        void Skip2();
        void Skip3();
        [PreserveSig] int HandleMenuMsg(int message, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu3
    {
        void Skip1();
        void Skip2();
        void Skip3();
        void Skip4();
        [PreserveSig] int HandleMenuMsg2(int message, IntPtr wParam, IntPtr lParam, out IntPtr result);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object BindToHandler(IntPtr context, in Guid handler, in Guid id);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemArray
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object BindToHandler(IntPtr context, in Guid handler, in Guid id);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow(IntPtr window);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void RenameItems();
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void MoveItems();
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void CopyItems();
        void DeleteItem(IShellItem item, IntPtr sink);
        void DeleteItems();
        void NewItem();
        [PreserveSig] int PerformOperations();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string path, IntPtr context, out IntPtr id, uint ask, out uint answer);

    [DllImport("shell32.dll")]
    static extern int SHGetDesktopFolder(out IntPtr folder);

    [DllImport("shell32.dll")]
    static extern int SHCreateDefaultContextMenu(ref MenuRequest request, in Guid id, out IContextMenu menu);

    [DllImport("shell32.dll")]
    static extern int SHCreateShellItemArrayFromIDLists(int count, IntPtr[] ids, out IShellItemArray items);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid id, out IShellItem item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool SHObjectProperties(IntPtr window, uint kind, string path, string? page);

    [DllImport("user32.dll")]
    static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    static extern int GetMenuItemCount(IntPtr menu);

    [DllImport("user32.dll")]
    static extern int GetMenuItemID(IntPtr menu, int at);

    [DllImport("user32.dll")]
    static extern int GetMenuDefaultItem(IntPtr menu, bool byPosition, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMenuItemInfoW")]
    static extern bool GetMenuItemInfo(IntPtr menu, int at, bool byPosition, ref MenuItemInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool InsertMenu(IntPtr menu, int at, uint flags, IntPtr id, string? text);

    [DllImport("user32.dll")]
    static extern bool DeleteMenu(IntPtr menu, int at, uint flags);

    [DllImport("user32.dll")]
    static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr area);
}
