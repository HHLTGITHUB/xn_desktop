using System.Runtime.InteropServices;

namespace DeskZones.Native;

/// <summary>
/// Where Explorer shows each file on the desktop, read and set through the desktop's own shell view
/// (IShellWindows → IShellBrowser → IFolderView). Used to put a file back where it was after
/// 撤销 收纳: Explorer would otherwise treat it as new and drop it in the next free slot.
/// All calls are best effort and must run on an STA thread (the UI thread).
/// </summary>
public static class DesktopIconPositions
{
    public readonly record struct Pos(int X, int Y);

    private const uint SVGIO_ALLVIEW = 2;
    private const uint SHGDN_FORPARSING = 0x8000;
    private const uint SVSI_POSITIONITEM = 0x80;

    /// <summary>Desktop positions of the files shown on the desktop, by full path.</summary>
    public static Dictionary<string, Pos> All()
    {
        var result = new Dictionary<string, Pos>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var view = DesktopView();
            if (view == null) return result;
            ForEachItem(view, (path, pidl) =>
            {
                if (view.GetItemPosition(pidl, out var pt) == 0) result[path] = new Pos(pt.X, pt.Y);
                return false;
            });
        }
        catch
        {
            // Explorer not running or busy: nothing to remember
        }
        return result;
    }

    /// <summary>Moves the desktop icon of <paramref name="path"/> to <paramref name="pos"/>.
    /// False when the desktop does not show the file (yet).</summary>
    public static bool TryPlace(string path, Pos pos)
    {
        try
        {
            var view = DesktopView();
            if (view == null) return false;
            bool placed = false;
            ForEachItem(view, (p, pidl) =>
            {
                if (!string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return false;
                placed = view.SelectAndPositionItems(1, new[] { pidl }, new[] { new POINT { X = pos.X, Y = pos.Y } }, SVSI_POSITIONITEM) == 0;
                return true;
            });
            return placed;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Calls <paramref name="visit"/> with each item's parsing path and child pidl; stop by returning true.</summary>
    private static void ForEachItem(IFolderView view, Func<string, IntPtr, bool> visit)
    {
        var iidFolder = typeof(IShellFolder).GUID;
        view.GetFolder(ref iidFolder, out var folderObj);
        var folder = (IShellFolder)folderObj;
        view.ItemCount(SVGIO_ALLVIEW, out int count);
        for (int i = 0; i < count; i++)
        {
            if (view.Item(i, out var pidl) != 0 || pidl == IntPtr.Zero) continue;
            try
            {
                if (folder.GetDisplayNameOf(pidl, SHGDN_FORPARSING, out var sr) != 0) continue;
                if (StrRetToBSTR(ref sr, pidl, out var path) != 0 || string.IsNullOrEmpty(path)) continue;
                if (visit(path, pidl)) return;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
    }

    private static IFolderView? DesktopView()
    {
        var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")); // ShellWindows
        if (type == null) return null;
        var windows = (IShellWindows)Activator.CreateInstance(type)!;
        object loc = 0 /* CSIDL_DESKTOP */, root = Type.Missing;
        var disp = windows.FindWindowSW(ref loc, ref root, 8 /* SWC_DESKTOP */, out _, 1 /* SWFO_NEEDDISPATCH */);
        if (disp is not IServiceProvider sp) return null;
        var sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
        var iid = typeof(IShellBrowser).GUID;
        sp.QueryService(ref sid, ref iid, out var browserObj);
        ((IShellBrowser)browserObj).QueryActiveShellView(out var shellView);
        return shellView as IFolderView;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Explicit, Size = 272)]
    private struct STRRET { [FieldOffset(0)] public uint uType; }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrRetToBSTR(ref STRRET pstr, IntPtr pidl, [MarshalAs(UnmanagedType.BStr)] out string pbstr);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item(object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
        void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int cookie);
        void RegisterPending(int threadId, ref object loc, ref object root, int swClass, out int cookie);
        void Revoke(int cookie);
        void OnNavigate(int cookie, ref object loc);
        void OnActivated(int cookie, bool active);
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW(ref object loc, ref object root, int swClass, out int hwnd, int options);
        void OnCreated(int cookie, [MarshalAs(UnmanagedType.IUnknown)] object punk);
        void ProcessAttachDetach(bool attach);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        void QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object obj);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(out IntPtr hwnd);
        void ContextSensitiveHelp(bool enter);
        void InsertMenusSB(IntPtr menu, IntPtr widths);
        void SetMenuSB(IntPtr menu, IntPtr olemenu, IntPtr active);
        void RemoveMenusSB(IntPtr menu);
        void SetStatusTextSB(IntPtr text);
        void EnableModelessSB(bool enable);
        void TranslateAcceleratorSB(IntPtr msg, short id);
        void BrowseObject(IntPtr pidl, uint flags);
        void GetViewStateStream(uint mode, out IntPtr stream);
        void GetControlWindow(uint id, out IntPtr hwnd);
        void SendControlMsg(uint id, uint msg, IntPtr wp, IntPtr lp, out IntPtr result);
        void QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object view);
        void OnViewWindowActive(IntPtr view);
        void SetToolbarItems(IntPtr buttons, uint count, uint flags);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        void GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object folder);
        [PreserveSig] int Item(int index, out IntPtr pidl);
        void ItemCount(uint flags, out int count);
        [PreserveSig] int Items(uint flags, ref Guid riid, out IntPtr items);
        [PreserveSig] int GetSelectionMarkedItem(out int item);
        [PreserveSig] int GetFocusedItem(out int item);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT pt);
        [PreserveSig] int GetSpacing(out POINT pt);
        [PreserveSig] int GetDefaultSpacing(out POINT pt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int item, uint flags);
        [PreserveSig] int SelectAndPositionItems(uint count, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] pidls,
            [MarshalAs(UnmanagedType.LPArray)] POINT[] points, uint flags);
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bindCtx, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eaten, out IntPtr pidl, IntPtr attributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr enumList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bindCtx, ref Guid riid, out IntPtr obj);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bindCtx, ref Guid riid, out IntPtr obj);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, out IntPtr obj);
        [PreserveSig] int GetAttributesOf(uint count, IntPtr pidls, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint count, IntPtr pidls, ref Guid riid, IntPtr reserved, out IntPtr obj);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, out STRRET name);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr pidlOut);
    }
}
