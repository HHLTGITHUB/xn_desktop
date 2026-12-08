using System.Windows.Media;
using Microsoft.Win32;

namespace DeskZones.Services;

/// <summary>Follows the Windows light/dark app setting.</summary>
public static class Theme
{
    public static bool IsDark { get; private set; } = Read();

    public static Color Tint => IsDark ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Color.FromRgb(0xF5, 0xF5, 0xF7);
    public static Color Text => IsDark ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0x1C, 0x1C, 0x1E);
    public static Color SubText => IsDark ? Color.FromArgb(0x99, 0xF5, 0xF5, 0xF7) : Color.FromArgb(0x99, 0x1C, 0x1C, 0x1E);
    public static Color Hover => IsDark ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
    public static Color Hairline => IsDark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00);
    public static Color Accent => Color.FromRgb(0x0A, 0x84, 0xFF);

    public static event Action? Changed;

    static Theme()
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            var dark = Read();
            if (dark == IsDark) return;
            IsDark = dark;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
        };
    }

    public static SolidColorBrush Brush(Color c, double opacity = 1)
    {
        var b = new SolidColorBrush(c) { Opacity = opacity };
        b.Freeze();
        return b;
    }

    private static bool Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return true;
        }
    }
}
