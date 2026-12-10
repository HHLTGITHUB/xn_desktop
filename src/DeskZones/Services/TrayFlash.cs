using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace DeskZones.Services;

/// <summary>
/// Notices tray icons that are flashing (WeChat, QQ and the like blink theirs on a new message).
/// Windows has no API for another program's tray icon, so this reads where the icons sit and what they
/// are called through UI Automation (every few seconds), and samples their pixels a few times a second:
/// an icon that keeps switching between drawn and empty is flashing. Icons hidden behind ^ can't be seen.
/// </summary>
public static class TrayFlash
{
    /// <summary>Names (as the tray shows them, first word) of the icons flashing now.</summary>
    public static IReadOnlyCollection<string> Flashing => _flashing;

    /// <summary>Fires on the UI thread when <see cref="Flashing"/> changes.</summary>
    public static event Action? Changed;

    private static HashSet<string> _flashing = new();
    /// <summary>Keys of the programs in the current zones: only their tray icons are sampled.</summary>
    private static volatile HashSet<string> _watched = new(StringComparer.OrdinalIgnoreCase);
    private static System.Windows.Threading.DispatcherTimer? _watchTimer;
    private static Thread? _thread;
    private static volatile bool _run;

    private sealed class Icon
    {
        public required string Name;
        public Rect Bounds;
        public readonly List<bool> Drawn = new(); // recent samples, oldest first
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

    private static void UpdateWatched() =>
        _watched = new HashSet<string>(AppHost.Zones.SelectMany(z => z.Zone.Items).Select(i => Key(i.Name)),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>The part of a tray tooltip that names the program: "QQ: 昵称(123)" → "QQ".</summary>
    public static string Key(string trayName)
    {
        var line = trayName.Split('\n', '\r')[0].Trim();
        int cut = line.IndexOfAny(new[] { ':', '：', ' ', '-', '·', '(', '（', '|' });
        return (cut > 0 ? line[..cut] : line).Trim();
    }

    private static void Loop(System.Windows.Threading.Dispatcher ui)
    {
        var icons = new Dictionary<string, Icon>();
        var lastScan = DateTime.MinValue;
        var shown = new HashSet<string>();
        while (_run)
        {
            try
            {
                if (DateTime.UtcNow - lastScan > TimeSpan.FromSeconds(20))
                {
                    lastScan = DateTime.UtcNow;
                    Scan(icons);
                }
                var now = new HashSet<string>();
                var watched = _watched;
                var sample = icons.Values.Where(i => watched.Contains(i.Name)).ToList();
                if (sample.Count > 0)
                {
                    using var strip = Capture(sample.Select(i => i.Bounds), out var origin);
                    foreach (var icon in sample)
                    {
                        icon.Drawn.Add(IsDrawn(strip, origin, icon.Bounds));
                        if (icon.Drawn.Count > 10) icon.Drawn.RemoveAt(0); // ~3 s
                        if (Blinks(icon.Drawn)) now.Add(icon.Name);
                    }
                }
                if (!now.SetEquals(shown))
                {
                    shown = now;
                    var copy = new HashSet<string>(now);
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
                // the taskbar restarting and the like: try again next round
                lastScan = DateTime.MinValue;
            }
            Thread.Sleep(300);
        }
    }

    /// <summary>At least two switches between drawn and empty within the last few samples.</summary>
    private static bool Blinks(List<bool> s)
    {
        int switches = 0;
        for (int i = 1; i < s.Count; i++)
            if (s[i] != s[i - 1]) switches++;
        return switches >= 2;
    }

    private static void Scan(Dictionary<string, Icon> icons)
    {
        var seen = new HashSet<string>();
        var root = AutomationElement.RootElement;
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            var bar = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, cls));
            if (bar == null) continue;
            var found = bar.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon")));
            foreach (AutomationElement b in found)
            {
                var name = Key(b.Current.Name ?? "");
                var r = b.Current.BoundingRectangle;
                if (name.Length == 0 || r.IsEmpty || r.Width < 8 || r.Width > 200) continue; // 200: skip wide text items
                seen.Add(name);
                if (!icons.TryGetValue(name, out var icon)) icons[name] = icon = new Icon { Name = name };
                if (icon.Bounds != r) icon.Drawn.Clear();
                icon.Bounds = r;
            }
        }
        foreach (var gone in icons.Keys.Where(k => !seen.Contains(k)).ToList()) icons.Remove(gone);
    }

    // ───────────────────────── pixels ─────────────────────────

    /// <summary>One screenshot covering every tray icon (they sit in a row, so this is a thin strip).</summary>
    private static System.Drawing.Bitmap Capture(IEnumerable<Rect> rects, out System.Drawing.Point origin)
    {
        var all = rects.ToList();
        int l = (int)all.Min(r => r.Left), t = (int)all.Min(r => r.Top);
        int w = (int)all.Max(r => r.Right) - l, h = (int)all.Max(r => r.Bottom) - t;
        var bmp = new System.Drawing.Bitmap(Math.Max(1, w), Math.Max(1, h));
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(l, t, 0, 0, bmp.Size);
        origin = new System.Drawing.Point(l, t);
        return bmp;
    }

    /// <summary>
    /// Whether an icon is drawn in the middle of its button: a grid of points compared with the button's
    /// own background at its edge. An empty (blinked-off) icon leaves only background.
    /// </summary>
    private static bool IsDrawn(System.Drawing.Bitmap strip, System.Drawing.Point origin, Rect r)
    {
        System.Drawing.Color At(int x, int y) =>
            strip.GetPixel(Math.Clamp(x - origin.X, 0, strip.Width - 1), Math.Clamp(y - origin.Y, 0, strip.Height - 1));
        var bg = At((int)r.Left + 3, (int)(r.Top + r.Height / 2));
        int cx = (int)(r.Left + r.Width / 2), cy = (int)(r.Top + r.Height / 2);
        int half = (int)(Math.Min(r.Width, r.Height) * 0.22);
        int step = Math.Max(1, half / 3), differ = 0;
        for (int dy = -half; dy <= half; dy += step)
            for (int dx = -half; dx <= half; dx += step)
            {
                var c = At(cx + dx, cy + dy);
                if (Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) > 40) differ++;
            }
        return differ >= 3;
    }
}
