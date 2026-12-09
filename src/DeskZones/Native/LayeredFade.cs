using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DeskZones.Native;

/// <summary>
/// Fades whole windows in the compositor instead of in WPF. The zones are big layered windows
/// drawn in software: animating their content redraws every pixel of every zone for every frame,
/// which stutters with a few zones on a 4K screen. Changing the window's own alpha costs nothing.
/// WPF puts the alpha back to opaque whenever it redraws the window, so the content must be
/// drawn first (while the window is cloaked) and stay still during the fade.
/// </summary>
internal static class LayeredFade
{
    private const int DWMWA_CLOAK = 13;
    private const int ULW_ALPHA = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, IntPtr psize,
        IntPtr hdcSrc, IntPtr pptSrc, int crKey, ref BLENDFUNCTION blend, int flags);

    /// <summary>Overall opacity of a layered window, keeping what WPF last drew.</summary>
    public static void SetAlpha(IntPtr hwnd, double opacity)
    {
        var blend = new BLENDFUNCTION
        {
            SourceConstantAlpha = (byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255),
            AlphaFormat = 1, // AC_SRC_ALPHA: per-pixel alpha as drawn
        };
        UpdateLayeredWindow(hwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, ULW_ALPHA);
    }

    /// <summary>Cloaked windows are drawn but not shown on screen.</summary>
    public static void Cloak(IntPtr hwnd, bool on)
    {
        int value = on ? 1 : 0;
        Win32.DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref value, sizeof(int));
    }

    /// <summary>Fades the windows together, ease-out. Returns a function that stops the fade.</summary>
    public static Action Run(IReadOnlyList<IntPtr> hwnds, double from, double to, int ms, Action? done = null)
    {
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
        void Step()
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
            double eased = 1 - Math.Pow(1 - t, 3);
            foreach (var h in hwnds) SetAlpha(h, from + (to - from) * eased);
            if (t < 1) return;
            timer.Stop();
            done?.Invoke();
        }
        timer.Tick += (_, _) => Step();
        Step();
        if (ms > 0) timer.Start();
        return timer.Stop;
    }
}
