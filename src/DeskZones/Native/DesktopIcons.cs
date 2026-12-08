namespace DeskZones.Native;

/// <summary>
/// The system "Show desktop icons" switch (desktop right-click → View). Only flips that switch;
/// the files on the desktop are never touched.
/// </summary>
internal static class DesktopIcons
{
    private const int WM_COMMAND = 0x0111;
    private const int ToggleIconsCommand = 0x7402;

    /// <summary>null when the desktop window cannot be found (Explorer not running).</summary>
    public static bool? AreVisible
    {
        get
        {
            var view = FindDefView();
            if (view == IntPtr.Zero) return null;
            var list = Win32.FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
            return list != IntPtr.Zero && Win32.IsWindowVisible(list);
        }
    }

    public static void SetVisible(bool visible)
    {
        var now = AreVisible;
        if (now == null || now == visible) return;
        Win32.SendMessage(FindDefView(), WM_COMMAND, new IntPtr(ToggleIconsCommand), IntPtr.Zero);
    }

    /// <summary>SHELLDLL_DefView lives under Progman, or under a WorkerW once a wallpaper animation ran.</summary>
    private static IntPtr FindDefView()
    {
        var progman = Win32.FindWindow("Progman", null);
        var view = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (view != IntPtr.Zero) return view;
        Win32.EnumWindows((h, _) =>
        {
            var v = Win32.FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (v == IntPtr.Zero) return true;
            view = v;
            return false;
        }, IntPtr.Zero);
        return view;
    }
}
