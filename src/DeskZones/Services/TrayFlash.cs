using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using DeskZones.Models;

namespace DeskZones.Services;

/// <summary>
/// Notices tray icons that are blinking (WeChat, QQ and the like do so on a new message).
/// Windows has no API for watching another program's tray icon, so: for each program in the zones that
/// is running, its tray icon is located from its own windows (Shell_NotifyIconGetRect, every 20 s),
/// and its pixels are sampled three times a second. An icon that keeps switching between two pictures
/// (or between a picture and nothing) is blinking. Icons hidden behind ^ can't be seen.
/// </summary>
public static class TrayFlash
{
    /// <summary>The zone items whose program's tray icon is blinking now.</summary>
    public static IReadOnlyCollection<ZoneItem> Flashing => _flashing;

    /// <summary>Fires on the UI thread when <see cref="Flashing"/> changes.</summary>
    public static event Action? Changed;

    private static HashSet<ZoneItem> _flashing = new();
    private static Thread? _thread;
    private static volatile bool _run;
    /// <summary>exe file name → the zone items that start it; refreshed from the UI thread.</summary>
    private static volatile Dictionary<string, List<ZoneItem>> _watched = new();
    private static System.Windows.Threading.DispatcherTimer? _watchTimer;
    private static readonly Dictionary<string, string?> TargetCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Icon
    {
        public IntPtr Hwnd;
        public int Id;
        public Win32Rect Bounds;
        public required List<ZoneItem> Items;
        public readonly List<int[]> Samples = new(); // recent pictures, oldest first
    }

    public static void Start()
    {
        if (_thread != null) return;
        _run = true;
        var ui = Application.Current.Dispatcher;
        UpdateWatched();
        _watchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchTimer.Tick += (_, _) => UpdateWatched();
        _watchTimer.Start();
        _thread = new Thread(() => Loop(ui)) { IsBackground = true, Name = "tray-flash", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public static void Stop()
    {
        _run = false;
        _thread = null;
        _watchTimer?.Stop();
        _watchTimer = null;
        if (_flashing.Count == 0) return;
        _flashing = new();
        Changed?.Invoke();
    }

    private static void UpdateWatched()
    {
        var map = new Dictionary<string, List<ZoneItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in AppHost.Zones.SelectMany(z => z.Zone.Items))
        {
            var exe = ExeOf(item.Path);
            if (exe == null) continue;
            var key = Path.GetFileName(exe);
            if (!map.TryGetValue(key, out var list)) map[key] = list = new();
            list.Add(item);
        }
        _watched = map;
    }

    /// <summary>The program a zone item starts: the exe itself, or a shortcut's target.</summary>
    private static string? ExeOf(string path)
    {
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return path;
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        if (TargetCache.TryGetValue(path, out var cached)) return cached;
        string? target = null;
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(path, 0);
            var sb = new StringBuilder(520);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var t = sb.ToString();
            if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) target = t;
        }
        catch
        {
            // not a readable shortcut
        }
        TargetCache[path] = target;
        return target;
    }

    private static void Loop(System.Windows.Threading.Dispatcher ui)
    {
        var icons = new List<Icon>();
        var lastScan = DateTime.MinValue;
        var shown = new HashSet<ZoneItem>();
        while (_run)
        {
            try
            {
                var watched = _watched;
                if (DateTime.UtcNow - lastScan > TimeSpan.FromSeconds(20))
                {
                    lastScan = DateTime.UtcNow;
                    icons = Scan(watched, icons);
                }
                var now = new HashSet<ZoneItem>();
                if (icons.Count > 0)
                {
                    using var strip = Capture(icons.Select(i => i.Bounds), out var origin);
                    foreach (var icon in icons)
                    {
                        icon.Samples.Add(Sample(strip, origin, icon.Bounds));
                        if (icon.Samples.Count > 10) icon.Samples.RemoveAt(0); // ~3 s
                        if (Blinks(icon.Samples))
                            foreach (var item in icon.Items) now.Add(item);
                    }
                }
                if (!now.SetEquals(shown))
                {
                    shown = now;
                    var copy = new HashSet<ZoneItem>(now);
                    ui.BeginInvoke(() =>
                    {
                        if (!_run) return;
                        _flashing = copy;
                        Changed?.Invoke();
                    });
                }
            }
            catch
            {
                lastScan = DateTime.MinValue; // the taskbar restarting and the like: look again
            }
            Thread.Sleep(300);
        }
    }

    // ───────────────────────── finding the icons ─────────────────────────

    /// <summary>Tray icons of the watched programs that are running and shown on a taskbar.</summary>
    private static List<Icon> Scan(Dictionary<string, List<ZoneItem>> watched, List<Icon> previous)
    {
        var result = new List<Icon>();
        if (watched.Count == 0) return result;
        var bars = TaskbarRects();
        var pids = new Dictionary<int, List<ZoneItem>>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            using (p)
            {
                if (watched.TryGetValue(p.ProcessName + ".exe", out var items)) pids[p.Id] = items;
            }
        }
        if (pids.Count == 0) return result;
        foreach (var (hwnd, pid) in WindowsOf(pids.Keys.ToHashSet()))
        {
            // the id that worked last time first: a full probe is 30 calls into Explorer
            var old = previous.FirstOrDefault(i => i.Hwnd == hwnd);
            var ids = old != null ? new[] { old.Id }.Concat(Enumerable.Range(0, 30).Where(i => i != old.Id)) : Enumerable.Range(0, 30);
            foreach (var id in ids)
            {
                var nii = new NOTIFYICONIDENTIFIER { cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = hwnd, uID = id };
                if (Shell_NotifyIconGetRect(ref nii, out var r) != 0) continue;
                if (r.Right - r.Left < 8 || !bars.Any(b => r.Left >= b.Left && r.Right <= b.Right && r.Top >= b.Top && r.Bottom <= b.Bottom))
                    break; // behind ^ (in the hidden flyout): can't be seen
                var icon = old != null && old.Id == id && old.Bounds.Equals(r) ? old : new Icon { Hwnd = hwnd, Id = id, Bounds = r, Items = pids[pid] };
                icon.Items = pids[pid];
                result.Add(icon);
                break;
            }
        }
        return result;
    }

    private static List<Win32Rect> TaskbarRects()
    {
        var list = new List<Win32Rect>();
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            IntPtr h = IntPtr.Zero;
            while ((h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero)
                if (GetWindowRect(h, out var r)) list.Add(r);
        }
        return list;
    }

    private static List<(IntPtr Hwnd, int Pid)> WindowsOf(HashSet<int> pids)
    {
        var list = new List<(IntPtr, int)>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            if (pids.Contains(p)) list.Add((h, p));
            return true;
        }, IntPtr.Zero);
        var m = IntPtr.Zero;
        while ((m = FindWindowEx(new IntPtr(-3), m, null, null)) != IntPtr.Zero) // message-only windows
        {
            GetWindowThreadProcessId(m, out var p);
            if (pids.Contains(p)) list.Add((m, p));
        }
        return list;
    }

    // ───────────────────────── pixels ─────────────────────────

    /// <summary>One screenshot covering every watched icon (they sit in a row, so a thin strip).</summary>
    private static System.Drawing.Bitmap Capture(IEnumerable<Win32Rect> rects, out System.Drawing.Point origin)
    {
        var all = rects.ToList();
        int l = all.Min(r => r.Left), t = all.Min(r => r.Top);
        int w = all.Max(r => r.Right) - l, h = all.Max(r => r.Bottom) - t;
        var bmp = new System.Drawing.Bitmap(Math.Max(1, w), Math.Max(1, h));
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(l, t, 0, 0, bmp.Size);
        origin = new System.Drawing.Point(l, t);
        return bmp;
    }

    /// <summary>A 6×6 grid of colours over the middle of the icon.</summary>
    private static int[] Sample(System.Drawing.Bitmap strip, System.Drawing.Point origin, Win32Rect r)
    {
        int cx = (r.Left + r.Right) / 2 - origin.X, cy = (r.Top + r.Bottom) / 2 - origin.Y;
        int half = (int)(Math.Min(r.Right - r.Left, r.Bottom - r.Top) * 0.25);
        var s = new int[36];
        int k = 0;
        for (int gy = 0; gy < 6; gy++)
            for (int gx = 0; gx < 6; gx++)
            {
                int x = Math.Clamp(cx - half + gx * 2 * half / 5, 0, strip.Width - 1);
                int y = Math.Clamp(cy - half + gy * 2 * half / 5, 0, strip.Height - 1);
                s[k++] = strip.GetPixel(x, y).ToArgb();
            }
        return s;
    }

    private static bool Same(int[] a, int[] b)
    {
        int differ = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int p = a[i], q = b[i];
            int d = Math.Abs((p & 0xFF) - (q & 0xFF)) + Math.Abs(((p >> 8) & 0xFF) - ((q >> 8) & 0xFF)) +
                    Math.Abs(((p >> 16) & 0xFF) - ((q >> 16) & 0xFF));
            if (d > 60) differ++;
        }
        return differ <= 2;
    }

    /// <summary>
    /// Blinking: the picture changed at least three times in the last few samples, and it keeps coming
    /// back to a picture seen before (A B A B…), unlike a counter or a progress icon that moves on.
    /// A mouse passing over the icon changes it only twice.
    /// </summary>
    private static bool Blinks(List<int[]> s)
    {
        int switches = 0, returns = 0;
        for (int i = 1; i < s.Count; i++)
        {
            if (Same(s[i], s[i - 1])) continue;
            switches++;
            for (int j = 0; j < i - 1; j++)
                if (Same(s[i], s[j]))
                {
                    returns++;
                    break;
                }
        }
        return switches >= 3 && returns >= 2;
    }

    // ───────────────────────── interop ─────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out Win32Rect rect);
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect rect);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, int flags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, int mode);
    }
}
