using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskZones.Native;

namespace DeskZones.Services;

/// <summary>High-resolution shell icons (or thumbnails for pictures), cached per path.</summary>
public static class IconLoader
{
    private static readonly Dictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Failures are remembered only briefly: the file may not exist yet (an entry whose file is being
    /// copied in, a drive that is still waking up), and a cached failure would leave its icon blank for good.
    /// </summary>
    private static readonly Dictionary<string, DateTime> Failed = new(StringComparer.OrdinalIgnoreCase);
    private static Guid _factoryIid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    public static ImageSource? Get(string path, int size = 96)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out var hit)) return hit;
        if (Failed.TryGetValue(path, out var when) && DateTime.UtcNow - when < TimeSpan.FromSeconds(1)) return null;
        var image = Load(path, size);
        if (image != null)
        {
            Cache[path] = image;
            Failed.Remove(path);
        }
        else
        {
            Failed[path] = DateTime.UtcNow;
        }
        return image;
    }

    public static void Forget(string path)
    {
        Cache.Remove(path);
        Failed.Remove(path);
    }

    private static ImageSource? Load(string path, int size)
    {
        IntPtr hbm = IntPtr.Zero;
        try
        {
            Win32.SHCreateItemFromParsingName(path, IntPtr.Zero, ref _factoryIid, out var factory);
            // 0 = resize to fit, thumbnail for images, icon otherwise
            if (factory.GetImage(new Win32.SIZE { cx = size, cy = size }, 0, out hbm) != 0 || hbm == IntPtr.Zero)
                return null;
            return ToBitmapSource(hbm);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbm != IntPtr.Zero) Win32.DeleteObject(hbm);
        }
    }

    private static BitmapSource? ToBitmapSource(IntPtr hbm)
    {
        if (Win32.GetObject(hbm, System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAP>(), out var bm) == 0)
            return null;
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
        var header = new Win32.BITMAPINFOHEADER
        {
            biSize = 40,
            biWidth = w,
            biHeight = -h, // top-down rows
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[w * h * 4];
        var hdc = Win32.GetDC(IntPtr.Zero);
        try
        {
            if (Win32.GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref header, 0) == 0) return null;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, hdc);
        }

        // Old 24-bit icons come back with an all-zero alpha channel: treat them as opaque.
        bool hasAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { hasAlpha = true; break; }
        }
        if (!hasAlpha)
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        source.Freeze();
        return source;
    }
}
