using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using DeskZones.Native;
using Microsoft.Win32;

namespace DeskZones.Services;

/// <summary>
/// Frosted glass for windows that live on the desktop layer. DWM's blur renders black there,
/// so we blur each monitor's wallpaper ourselves once and every zone shows the slice behind it.
/// Works in physical pixels so monitors with different scaling line up.
/// </summary>
public static class WallpaperGlass
{
    /// <summary>One blurred picture per monitor; 1 image unit = 1 physical pixel of that monitor.</summary>
    private sealed record Slice(Win32.RECT Monitor, BitmapSource Image);

    private static List<Slice> _slices = new();

    public static event Action? Changed;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint action, uint param, StringBuilder buffer, uint winIni);

    static WallpaperGlass()
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General)
                Application.Current?.Dispatcher.BeginInvoke(Rebuild);
        };
        SystemEvents.DisplaySettingsChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Rebuild);
    }

    /// <summary>True once the first blur is in (or failed): zones wait for it before they fade in.</summary>
    public static bool Ready { get; private set; }

    private static int _generation;

    /// <summary>
    /// Starts blurring the wallpaper on a background thread (~0.3 s at 4K, a good part of startup);
    /// <see cref="Changed"/> fires on the UI thread when it is in.
    /// </summary>
    public static void Rebuild()
    {
        var ui = Application.Current?.Dispatcher;
        if (ui == null) return;
        int generation = ++_generation;
        var t = new Thread(() =>
        {
            var slices = Build();
            ui.BeginInvoke(() =>
            {
                if (generation != _generation) return; // a newer wallpaper is on its way
                _slices = slices;
                Ready = true;
                Changed?.Invoke();
            });
        }) { IsBackground = true, Name = "glass" };
        t.SetApartmentState(ApartmentState.STA); // RenderTargetBitmap wants STA
        t.Start();
    }

    private static List<Slice> Build()
    {
        var slices = new List<Slice>();
        try
        {
            var monitors = Monitors.All();
            var (perMonitor, position, background) = ReadWallpaperSettings(monitors);
            var union = Union(monitors.Select(m => m.Bounds));
            foreach (var m in monitors)
            {
                try
                {
                    var path = perMonitor.TryGetValue(m.Handle, out var p) ? p : null;
                    path ??= FallbackPath();
                    if (path == null) continue;
                    slices.Add(new Slice(m.Bounds, Blur(path, m.Bounds, position == 5 ? union : m.Bounds, position, background)));
                }
                catch
                {
                    // unreadable picture: this monitor gets the plain tint
                }
            }
        }
        catch
        {
            // keep whatever we could build
        }
        return slices;
    }

    /// <summary>
    /// Brush for a window whose physical rectangle is <paramref name="screenPx"/>, or null (plain tint).
    /// <paramref name="current"/> is reused when it already shows the right monitor, so moving is cheap.
    /// </summary>
    internal static Brush? BrushFor(Win32.RECT screenPx, Brush? current)
    {
        if (_slices.Count == 0) return null;
        int cx = screenPx.Left + screenPx.Width / 2, cy = screenPx.Top + screenPx.Height / 2;
        var slice = _slices.FirstOrDefault(s => cx >= s.Monitor.Left && cx < s.Monitor.Right && cy >= s.Monitor.Top && cy < s.Monitor.Bottom)
                    ?? _slices[0];
        var view = new Rect(screenPx.Left - slice.Monitor.Left, screenPx.Top - slice.Monitor.Top, screenPx.Width, screenPx.Height);
        if (current is ImageBrush b && b.ImageSource == slice.Image && !b.IsFrozen)
        {
            b.Viewbox = view;
            return b;
        }
        return new ImageBrush(slice.Image)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = view,
            Stretch = Stretch.Fill,
        };
    }

    // ───────────────────────── wallpaper settings ─────────────────────────

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
        uint GetMonitorDevicePathCount();
        Win32.RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
        void SetBackgroundColor(uint color);
        uint GetBackgroundColor();
        void SetPosition(int position);
        int GetPosition();
    }

    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass { }

    /// <returns>picture per monitor handle, position (0 centre, 1 tile, 2 stretch, 3 fit, 4 fill, 5 span), background colour</returns>
    private static (Dictionary<IntPtr, string> PerMonitor, int Position, Color Background) ReadWallpaperSettings(List<Monitors.Info> monitors)
    {
        var map = new Dictionary<IntPtr, string>();
        int position = RegistryPosition();
        var background = Colors.Black;
        try
        {
            var dw = (IDesktopWallpaper)new DesktopWallpaperClass();
            position = dw.GetPosition();
            var c = dw.GetBackgroundColor(); // 0x00BBGGRR
            background = Color.FromRgb((byte)c, (byte)(c >> 8), (byte)(c >> 16));
            uint n = dw.GetMonitorDevicePathCount();
            for (uint i = 0; i < n; i++)
            {
                try
                {
                    var id = dw.GetMonitorDevicePathAt(i);
                    var rect = dw.GetMonitorRECT(id);
                    var path = dw.GetWallpaper(id);
                    var m = monitors.FirstOrDefault(x => x.Bounds.Left == rect.Left && x.Bounds.Top == rect.Top);
                    if (m != null && !string.IsNullOrEmpty(path) && File.Exists(path)) map[m.Handle] = path;
                }
                catch
                {
                    // monitor without a picture (Spotlight, slideshow): falls back below
                }
            }
            Marshal.ReleaseComObject(dw);
        }
        catch
        {
            // pre-Windows 8 style settings only
        }
        return (map, position, background);
    }

    private static int RegistryPosition()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            var style = key?.GetValue("WallpaperStyle") as string ?? "10";
            if ((key?.GetValue("TileWallpaper") as string) == "1") return 1;
            return style switch { "0" => 0, "2" => 2, "6" => 3, "22" => 5, _ => 4 };
        }
        catch
        {
            return 4;
        }
    }

    private static string? FallbackPath()
    {
        var sb = new StringBuilder(520);
        if (SystemParametersInfo(0x0073 /* SPI_GETDESKWALLPAPER */, (uint)sb.Capacity, sb, 0))
        {
            var p = sb.ToString();
            if (File.Exists(p)) return p;
        }
        // Windows keeps a copy of the current picture here, even for Spotlight/slideshow
        var transcoded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        return File.Exists(transcoded) ? transcoded : null;
    }

    // ───────────────────────── rendering ─────────────────────────

    /// <param name="monitor">the monitor this slice is for (physical px)</param>
    /// <param name="canvas">the area the picture is laid out on: the monitor, or all monitors for "span"</param>
    private static BitmapSource Blur(string path, Win32.RECT monitor, Win32.RECT canvas, int position, Color background)
    {
        // Work small: a heavy blur at 1/16 scale upscaled bilinearly looks the same as a full-res blur.
        const double factor = 16;
        int w = Math.Max(16, (int)(monitor.Width / factor));
        int h = Math.Max(16, (int)(monitor.Height / factor));
        double k = w / (double)monitor.Width; // physical px → small bitmap px

        var src = new BitmapImage();
        using (var fs = File.OpenRead(path))
        {
            src.BeginInit();
            src.CacheOption = BitmapCacheOption.OnLoad;
            src.StreamSource = fs;
            src.DecodePixelWidth = Math.Max(32, (int)(canvas.Width * k * 2));
            src.EndInit();
        }
        src.Freeze();

        // natural size in physical px, for "centre"
        var natural = NaturalSize(path) ?? new Size(src.PixelWidth, src.PixelHeight);
        var placed = Place(natural, new Size(canvas.Width, canvas.Height), position);
        // canvas → monitor → small bitmap
        var inBitmap = new Rect(
            (placed.X + canvas.Left - monitor.Left) * k,
            (placed.Y + canvas.Top - monitor.Top) * k,
            placed.Width * k,
            placed.Height * k);

        var visual = new DrawingVisual { Effect = new BlurEffect { Radius = 8, KernelType = KernelType.Gaussian } };
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(background), null, new Rect(-8, -8, w + 16, h + 16));
            if (position == 1)
            {
                // tile: repeat at natural size
                var tile = new ImageBrush(src)
                {
                    TileMode = TileMode.Tile,
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(-monitor.Left * k, -monitor.Top * k, natural.Width * k, natural.Height * k),
                };
                dc.DrawRectangle(tile, null, new Rect(-8, -8, w + 16, h + 16));
            }
            else
            {
                // a little larger than the canvas edge so the blur has no dark rim on filled screens
                bool covers = inBitmap.Left <= 0 && inBitmap.Top <= 0 && inBitmap.Right >= w && inBitmap.Bottom >= h;
                if (covers) inBitmap.Inflate(8, 8);
                dc.DrawImage(src, inBitmap);
            }
        }
        // Render 1:1 (RenderTargetBitmap scales the drawing by its dpi), then re-tag the pixels with a
        // dpi that makes the bitmap's DIP size equal the monitor's physical pixel size.
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var pixels = new byte[w * h * 4];
        rtb.CopyPixels(pixels, w * 4, 0);
        var result = BitmapSource.Create(w, h, 96.0 * w / monitor.Width, 96.0 * h / monitor.Height, PixelFormats.Pbgra32, null, pixels, w * 4);
        result.Freeze();
        return result;
    }

    private static Size? NaturalSize(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return new Size(frame.PixelWidth, frame.PixelHeight);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Where the picture lands on the canvas for the user's fit mode.</summary>
    private static Rect Place(Size img, Size canvas, int position)
    {
        double sx = canvas.Width / img.Width, sy = canvas.Height / img.Height;
        switch (position)
        {
            case 2: // stretch
                return new Rect(0, 0, canvas.Width, canvas.Height);
            case 0: // centre, natural size
                return new Rect((canvas.Width - img.Width) / 2, (canvas.Height - img.Height) / 2, img.Width, img.Height);
            default:
                double scale = position == 3 ? Math.Min(sx, sy) : Math.Max(sx, sy); // fit : fill/span
                double w = img.Width * scale, h = img.Height * scale;
                return new Rect((canvas.Width - w) / 2, (canvas.Height - h) / 2, w, h);
        }
    }

    private static Win32.RECT Union(IEnumerable<Win32.RECT> rects)
    {
        var list = rects.ToList();
        if (list.Count == 0) return new Win32.RECT { Right = 1920, Bottom = 1080 };
        return new Win32.RECT
        {
            Left = list.Min(r => r.Left),
            Top = list.Min(r => r.Top),
            Right = list.Max(r => r.Right),
            Bottom = list.Max(r => r.Bottom),
        };
    }
}
