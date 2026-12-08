using System.Runtime.InteropServices;

namespace DeskZones.Native;

/// <summary>
/// Monitors in physical pixels (the app is per-monitor DPI aware), so positions are unambiguous
/// when screens use different scaling.
/// </summary>
internal static class Monitors
{
    public sealed record Info(IntPtr Handle, Win32.RECT Bounds, Win32.RECT Work, double Scale, bool Primary)
    {
        public bool Contains(int x, int y) => x >= Bounds.Left && x < Bounds.Right && y >= Bounds.Top && y < Bounds.Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public Win32.RECT rcMonitor, rcWork;
        public int dwFlags;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Win32.RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);

    public static List<Info> All()
    {
        var list = new List<Info>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(h, ref mi)) return true;
            double scale = 1;
            if (GetDpiForMonitor(h, 0, out var dx, out _) == 0 && dx > 0) scale = dx / 96.0;
            list.Add(new Info(h, mi.rcMonitor, mi.rcWork, scale, (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static Info Primary(List<Info>? all = null)
    {
        all ??= All();
        return all.FirstOrDefault(m => m.Primary) ?? all.FirstOrDefault()
            ?? new Info(IntPtr.Zero, new Win32.RECT { Right = 1920, Bottom = 1080 }, new Win32.RECT { Right = 1920, Bottom = 1040 }, 1, true);
    }

    /// <summary>The monitor containing the point, else null.</summary>
    public static Info? At(int x, int y, List<Info>? all = null) => (all ?? All()).FirstOrDefault(m => m.Contains(x, y));

    /// <summary>The monitor holding the centre of the rectangle, else the one nearest to it.</summary>
    public static Info For(Win32.RECT r, List<Info>? all = null)
    {
        all ??= All();
        int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
        return At(cx, cy, all) ?? all.OrderBy(m => Distance(m.Bounds, cx, cy)).FirstOrDefault() ?? Primary(all);
    }

    private static double Distance(Win32.RECT b, int x, int y)
    {
        double dx = Math.Max(Math.Max(b.Left - x, 0), x - b.Right);
        double dy = Math.Max(Math.Max(b.Top - y, 0), y - b.Bottom);
        return dx * dx + dy * dy;
    }
}
