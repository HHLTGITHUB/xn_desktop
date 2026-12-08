using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskZones.Native;

/// <summary>
/// Keeps a window on the desktop layer: owned by the shell's Progman window so that
/// "show desktop" (Win+D) leaves it visible, always below normal app windows, and
/// out of Alt+Tab and the taskbar.
/// </summary>
internal static class DesktopPinner
{
    private static readonly uint TaskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");

    public static void Pin(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Pin after SourceInitialized");

        Attach(hwnd);
        HwndSource.FromHwnd(hwnd)!.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == Win32.WM_WINDOWPOSCHANGING)
            {
                var pos = Marshal.PtrToStructure<Win32.WINDOWPOS>(lParam);
                if ((pos.flags & Win32.SWP_NOZORDER) == 0)
                {
                    pos.hwndInsertAfter = Win32.HWND_BOTTOM;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
            }
            else if (msg == (int)TaskbarCreated)
            {
                // Explorer restarted: the old Progman is gone, attach to the new one.
                Attach(h);
            }
            return IntPtr.Zero;
        });
    }

    private static void Attach(IntPtr hwnd)
    {
        var progman = Win32.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
            Win32.SetWindowLongPtr(hwnd, Win32.GWLP_HWNDPARENT, progman);

        var ex = (long)Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
        ex = (ex | Win32.WS_EX_TOOLWINDOW) & ~Win32.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));

        Win32.SetWindowPos(hwnd, Win32.HWND_BOTTOM, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }
}
