using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DeskZones.Native;

/// <summary>
/// Keeps a window on the desktop layer: owned by the shell's Progman window so that
/// "show desktop" (Win+D) leaves it visible, always below normal app windows, and
/// out of Alt+Tab and the taskbar.
/// </summary>
internal static class DesktopPinner
{
    private static readonly uint TaskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");
    private static readonly HashSet<IntPtr> Pinned = new();
    private static WinEventProc? _onForeground; // kept alive: the OS holds only a raw pointer

    public static void Pin(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Pin after SourceInitialized");

        Attach(hwnd);
        Pinned.Add(hwnd);
        window.Closed += (_, _) => Pinned.Remove(hwnd);
        WatchForeground();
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

    /// <summary>
    /// Another app can put its window between ours and Progman (WeChat does after
    /// login), which no WM_WINDOWPOSCHANGING of ours ever sees: the zones then cover it.
    /// Watch the desktop's z-order and foreground changes and sink the pinned windows
    /// again whenever an app window has ended up below one of them.
    /// </summary>
    private static void WatchForeground()
    {
        if (_onForeground != null) return;
        _onForeground = (_, evt, hwnd, _, _, _, _) =>
        {
            if (evt == EVENT_SYSTEM_FOREGROUND || hwnd == Win32.GetDesktopWindow()) QueueSink();
        };
        SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _onForeground, 0, 0, WINEVENT_OUTOFCONTEXT);
        SetWinEventHook(EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, IntPtr.Zero,
            _onForeground, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    private static DispatcherTimer? _sinkTimer;
    private static int _sinksThisSecond;
    private static long _sinkSecond;

    private static void QueueSink()
    {
        if (_sinkTimer == null)
        {
            // Coalesce bursts and let the other app finish arranging first.
            _sinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _sinkTimer.Tick += (_, _) => { _sinkTimer.Stop(); SinkIfCovering(); };
        }
        if (!_sinkTimer.IsEnabled) _sinkTimer.Start();
    }

    private static void SinkIfCovering()
    {
        if (!AnyAppWindowBelow()) return;
        // Never fight another program that also wants the bottom: a few tries a second at most.
        var sec = Environment.TickCount64 / 1000;
        if (sec != _sinkSecond) { _sinkSecond = sec; _sinksThisSecond = 0; }
        if (++_sinksThisSecond > 4) return;
        SinkAll();
    }

    public static void SinkAll()
    {
        foreach (var h in Pinned)
            Win32.SetWindowPos(h, Win32.HWND_BOTTOM, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>True when a visible app window sits between a pinned window and Progman.</summary>
    private static bool AnyAppWindowBelow()
    {
        var progman = Win32.FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return false;
        foreach (var pinned in Pinned)
        {
            for (var h = Win32.GetWindow(pinned, GW_HWNDNEXT); h != IntPtr.Zero && h != progman; h = Win32.GetWindow(h, GW_HWNDNEXT))
            {
                if (Pinned.Contains(h) || !Win32.IsWindowVisible(h)) continue;
                var owner = Win32.GetWindow(h, GW_OWNER);
                if (owner == progman) continue; // another desktop-layer window (e.g. a desktop-icon tool)
                var cls = new System.Text.StringBuilder(16);
                Win32.GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() == "WorkerW") continue; // the wallpaper/icons host on older Windows
                return true;
            }
        }
        return false;
    }

    private const uint GW_HWNDNEXT = 2;
    private const uint GW_OWNER = 4;
    private const uint EVENT_OBJECT_REORDER = 0x8004;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod,
        WinEventProc proc, uint idProcess, uint idThread, uint flags);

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
