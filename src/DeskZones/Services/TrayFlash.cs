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
    /// <summary>Whether this item's program has its tray icon blinking now. UI thread only.</summary>
    public static bool IsFlashing(ZoneItem item) =>
        _flashing.Count > 0 && ExeOf(item.Path) is { } exe && _flashing.Contains(Path.GetFileName(exe));

    /// <summary>Fires on the UI thread when what <see cref="IsFlashing"/> says may have changed:
    /// an icon started or stopped blinking, or items were added, removed or moved between zones.</summary>
    public static event Action? Changed;

    /// <summary>exe file names whose tray icon is blinking. The state belongs to the program, not to a zone
    /// item, so an item moved to another zone carries the dot along at once.</summary>
    private static HashSet<string> _flashing = new(StringComparer.OrdinalIgnoreCase);
    private static Thread? _thread;
    private static volatile bool _run;
    /// <summary>exe file names of the programs in the zones; refreshed from the UI thread.</summary>
    private static volatile HashSet<string> _watched = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Set when a program joins the zones, so its tray icon is looked for now and not in 20 s.</summary>
    private static volatile bool _rescan;
    private static bool _refreshQueued;
    private static System.Windows.Threading.DispatcherTimer? _watchTimer;
    private static readonly Dictionary<string, string?> TargetCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Icon
    {
        public IntPtr Hwnd;
        public int Id;
        public Win32Rect Bounds;
        public required string Exe;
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
        ConfigStore.Changed += QueueRefresh;
        _thread = new Thread(() => Loop(ui)) { IsBackground = true, Name = "tray-flash", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public static void Stop()
    {
        _run = false;
        _thread = null;
        _watchTimer?.Stop();
        _watchTimer = null;
        ConfigStore.Changed -= QueueRefresh;
        if (_flashing.Count == 0) return;
        _flashing = new(StringComparer.OrdinalIgnoreCase);
        Changed?.Invoke();
    }

    /// <summary>Zones changed (an item added, removed, moved…): once the burst is over, let the dots follow.</summary>
    private static void QueueRefresh()
    {
        if (_refreshQueued || !_run) return;
        _refreshQueued = true;
        Application.Current.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _refreshQueued = false;
            if (!_run) return;
            UpdateWatched();
            Changed?.Invoke();
        });
    }

    private static void UpdateWatched()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in AppHost.Zones.SelectMany(z => z.Zone.Items))
            if (ExeOf(item.Path) is { } exe) set.Add(Path.GetFileName(exe));
        if (!set.IsSubsetOf(_watched)) _rescan = true;
        _watched = set;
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
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (_run)
        {
            try
            {
                var watched = _watched;
                if (_rescan || DateTime.UtcNow - lastScan > TimeSpan.FromSeconds(20))
                {
                    _rescan = false;
                    lastScan = DateTime.UtcNow;
                    icons = Scan(watched, icons);
                }
                var now = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (icons.Count > 0)
                {
                    var strip = Capture(icons.Select(i => i.Bounds));
                    foreach (var icon in icons)
                    {
                        icon.Samples.Add(Sample(strip, icon.Bounds));
                        if (icon.Samples.Count > 10) icon.Samples.RemoveAt(0); // ~3 s
                        if (Blinks(icon.Samples)) now.Add(icon.Exe);
                    }
                }
                if (!now.SetEquals(shown))
                {
                    shown = now;
                    var copy = new HashSet<string>(now, StringComparer.OrdinalIgnoreCase);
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
    private static List<Icon> Scan(HashSet<string> watched, List<Icon> previous)
    {
        var result = new List<Icon>();
        if (watched.Count == 0) return result;
        var bars = TaskbarRects();
        var pids = new Dictionary<int, string>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            using (p)
            {
                if (watched.TryGetValue(p.ProcessName + ".exe", out var exe)) pids[p.Id] = exe;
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
                var icon = old != null && old.Id == id && old.Bounds.Equals(r) ? old : new Icon { Hwnd = hwnd, Id = id, Bounds = r, Exe = pids[pid] };
                icon.Exe = pids[pid];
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
    private static Native.ScreenGrab Capture(IEnumerable<Win32Rect> rects)
    {
        var all = rects.ToList();
        int l = all.Min(r => r.Left), t = all.Min(r => r.Top);
        return new Native.ScreenGrab(l, t, all.Max(r => r.Right) - l, all.Max(r => r.Bottom) - t);
    }

    /// <summary>A 6×6 grid of colours over the middle of the icon.</summary>
    private static int[] Sample(Native.ScreenGrab strip, Win32Rect r)
    {
        int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
        int half = (int)(Math.Min(r.Right - r.Left, r.Bottom - r.Top) * 0.25);
        var s = new int[36];
        int k = 0;
        for (int gy = 0; gy < 6; gy++)
            for (int gx = 0; gx < 6; gx++)
            {
                s[k++] = strip.At(cx - half + gx * 2 * half / 5, cy - half + gy * 2 * half / 5);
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
