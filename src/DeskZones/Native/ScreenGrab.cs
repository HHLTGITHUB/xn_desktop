using System.Runtime.InteropServices;

namespace DeskZones.Native;

/// <summary>A rectangle of the screen as 32-bit pixels (0xAARRGGBB), read with plain GDI.</summary>
internal sealed class ScreenGrab
{
    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    private readonly int[] _pixels;

    public ScreenGrab(int left, int top, int width, int height)
    {
        (Left, Top, Width, Height) = (left, top, Math.Max(1, width), Math.Max(1, height));
        _pixels = new int[Width * Height];
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var info = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = Width,
            biHeight = -Height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        var dib = CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            var old = SelectObject(mem, dib);
            BitBlt(mem, 0, 0, Width, Height, screen, left, top, 0x00CC0020 /* SRCCOPY */);
            SelectObject(mem, old);
            Marshal.Copy(bits, _pixels, 0, _pixels.Length);
        }
        finally
        {
            DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>The pixel at a screen position (clamped to the grabbed rectangle).</summary>
    public int At(int screenX, int screenY)
    {
        int x = Math.Clamp(screenX - Left, 0, Width - 1), y = Math.Clamp(screenY - Top, 0, Height - 1);
        return _pixels[y * Width + x];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, int usage, out IntPtr bits, IntPtr section, int offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
}
