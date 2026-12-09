using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskZones.Native;

/// <summary>
/// The real Explorer right-click menu for a file, folder, shortcut or Store app, with WinRAR,
/// "发送到", "打开方式" and the rest. Extra items of our own can be put on top.
/// </summary>
internal static class ShellContextMenu
{
    public sealed record Extra(string Text, Action Action);

    private const uint CMF_NORMAL = 0x0, CMF_EXTENDEDVERBS = 0x100;
    private const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 0x2;
    private const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800, MF_BYPOSITION = 0x400;
    private const int FirstShellId = 1, LastShellId = 0x7FFF, FirstExtraId = 0x8000;
    private const int WM_INITMENUPOPUP = 0x117, WM_DRAWITEM = 0x2B, WM_MEASUREITEM = 0x2C, WM_MENUCHAR = 0x120;

    private static IContextMenu2? _cm2;
    private static IContextMenu3? _cm3;

    /// <summary>Shows the menu at the cursor. Returns false if the shell has no menu for this path.</summary>
    public static bool Show(Window owner, string path, IReadOnlyList<Extra> extras) =>
        Show(owner, new[] { path }, extras);

    /// <summary>
    /// The menu for several items at once (复制、剪切、删除、压缩、发送到…). They should share a folder,
    /// as in Explorer. Returns false if the shell has no menu for them.
    /// </summary>
    public static bool Show(Window owner, IReadOnlyList<string> paths, IReadOnlyList<Extra> extras)
    {
        var hwnd = new WindowInteropHelper(owner).Handle;
        IContextMenu? menu;
        try
        {
            menu = paths.Count == 1 ? Create(paths[0]) : CreateMany(paths);
        }
        catch
        {
            return false;
        }
        if (menu == null) return false;

        var hmenu = CreatePopupMenu();
        var source = HwndSource.FromHwnd(hwnd);
        HwndSourceHook hook = Hook;
        try
        {
            bool shift = (GetKeyState(0x10) & 0x8000) != 0;
            menu.QueryContextMenu(hmenu, 0, FirstShellId, LastShellId, CMF_NORMAL | (shift ? CMF_EXTENDEDVERBS : 0));

            if (extras.Count > 0)
            {
                for (int i = extras.Count - 1; i >= 0; i--)
                    InsertMenu(hmenu, 0, MF_BYPOSITION | MF_STRING, (UIntPtr)(uint)(FirstExtraId + i), extras[i].Text);
                InsertMenu(hmenu, (uint)extras.Count, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);
            }

            _cm2 = menu as IContextMenu2;
            _cm3 = menu as IContextMenu3;
            source?.AddHook(hook); // submenus such as "打开方式" draw themselves through these messages

            Win32.GetCursorPos(out var pt);
            Win32.SetForegroundWindow(hwnd); // so a click elsewhere dismisses the menu
            int cmd = (int)TrackPopupMenuEx(hmenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, IntPtr.Zero);

            if (cmd >= FirstExtraId && cmd < FirstExtraId + extras.Count)
            {
                extras[cmd - FirstExtraId].Action();
            }
            else if (cmd >= FirstShellId && cmd <= LastShellId)
            {
                var info = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = (uint)Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = 0x4000 /* UNICODE */ | 0x20000000 /* PTINVOKE */,
                    hwnd = hwnd,
                    lpVerb = (IntPtr)(cmd - FirstShellId),
                    lpVerbW = (IntPtr)(cmd - FirstShellId),
                    nShow = 1,
                    ptInvoke = pt,
                };
                menu.InvokeCommand(ref info);
            }
            return true;
        }
        finally
        {
            source?.RemoveHook(hook);
            _cm2 = null;
            _cm3 = null;
            DestroyMenu(hmenu);
            Marshal.ReleaseComObject(menu);
        }
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is not (WM_INITMENUPOPUP or WM_DRAWITEM or WM_MEASUREITEM or WM_MENUCHAR)) return IntPtr.Zero;
        try
        {
            if (_cm3 != null)
            {
                if (_cm3.HandleMenuMsg2((uint)msg, wParam, lParam, out var result) == 0)
                {
                    handled = true;
                    return result;
                }
            }
            else if (_cm2 != null && _cm2.HandleMenuMsg((uint)msg, wParam, lParam) == 0)
            {
                handled = true;
            }
        }
        catch
        {
            // a misbehaving shell extension must not take the app down
        }
        return IntPtr.Zero;
    }

    private static IContextMenu? Create(string path)
    {
        var itemIid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"); // IShellItem
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref itemIid, out var item);
        var bhid = new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5"); // BHID_SFUIObject
        var cmIid = typeof(IContextMenu).GUID;
        item.BindToHandler(IntPtr.Zero, ref bhid, ref cmIid, out var ppv);
        Marshal.ReleaseComObject(item);
        if (ppv == IntPtr.Zero) return null;
        try
        {
            return (IContextMenu)Marshal.GetObjectForIUnknown(ppv);
        }
        finally
        {
            Marshal.Release(ppv);
        }
    }

    private static IContextMenu? CreateMany(IReadOnlyList<string> paths)
    {
        var pidls = new IntPtr[paths.Count];
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                if (SHParseDisplayName(paths[i], IntPtr.Zero, out pidls[i], 0, out _) != 0 || pidls[i] == IntPtr.Zero)
                    return null;
            }
            SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out var array);
            try
            {
                var bhid = new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5"); // BHID_SFUIObject
                var cmIid = typeof(IContextMenu).GUID;
                array.BindToHandler(IntPtr.Zero, ref bhid, ref cmIid, out var ppv);
                if (ppv == IntPtr.Zero) return null;
                try
                {
                    return (IContextMenu)Marshal.GetObjectForIUnknown(ppv);
                }
                finally
                {
                    Marshal.Release(ppv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(array);
            }
        }
        finally
        {
            foreach (var p in pidls)
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    // ───────────── interop ─────────────

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        // the rest of the interface is not needed
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateShellItemArrayFromIDLists(uint count, IntPtr[] pidls,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemArray array);

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public uint cbSize, fMask;
        public IntPtr hwnd, lpVerb, lpParameters, lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon, lpTitle, lpVerbW, lpParametersW, lpDirectoryW, lpTitleW;
        public Win32.POINT ptInvoke;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, int idCmdFirst, int idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, int idCmdFirst, int idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, int idCmdFirst, int idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool InsertMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
}
