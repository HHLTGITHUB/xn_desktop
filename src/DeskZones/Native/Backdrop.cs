using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskZones.Native;

/// <summary>
/// Frosted-glass background. Uses the accent-policy blur because, unlike the Win11 system
/// backdrops (Mica/Acrylic), it keeps blurring while the window is inactive, which a desktop
/// zone almost always is.
/// </summary>
internal static class Backdrop
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    public static void Apply(Window window, bool dark, bool blur = true)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!window.AllowsTransparency)
        {
            var source = HwndSource.FromHwnd(hwnd);
            if (source?.CompositionTarget != null)
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }

        int darkMode = dark ? 1 : 0;
        Win32.DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        int corner = DWMWCP_ROUND;
        Win32.DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        int border = DWMWA_COLOR_NONE;
        Win32.DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

        // Layered popups (search, dialogs) get a live blur of whatever is behind them.
        // Desktop-layer windows pass blur:false: DWM blur renders black there (see WallpaperGlass).
        if (blur) SetAccent(hwnd, Win32.AccentState.BlurBehind, 0x01000000, 2);
    }

    private static void SetAccent(IntPtr hwnd, Win32.AccentState state, uint color, int flags)
    {
        var accent = new Win32.AccentPolicy { AccentState = state, AccentFlags = flags, GradientColor = color };
        int size = Marshal.SizeOf(accent);
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new Win32.WindowCompositionAttributeData { Attribute = 19, Data = ptr, SizeOfData = size };
            Win32.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
