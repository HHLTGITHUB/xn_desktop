using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>
/// A short, click-through notice near the top of the screen under the cursor
/// ("工作" · "Ctrl + Alt + 2 切换到这个场景"), like the macOS volume / focus HUD.
/// </summary>
public static class Hud
{
    private static Window? _win;
    private static TextBlock? _title, _sub;
    private static ScaleTransform? _scale;
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(1300) };

    static Hud()
    {
        Timer.Tick += (_, _) =>
        {
            Timer.Stop();
            if (_win == null) return;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (_, _) =>
            {
                if (_win.Content is UIElement { Opacity: 0 }) _win.Hide();
            };
            ((UIElement)_win.Content).BeginAnimation(UIElement.OpacityProperty, fade);
        };
    }

    public static void Show(string title, string? subtitle = null)
    {
        Build();
        _title!.Text = title;
        _sub!.Text = subtitle ?? "";
        _sub.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        ApplyTheme();

        _win!.Show();
        _win.UpdateLayout();
        Position();

        var root = (UIElement)_win.Content;
        root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var pop = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease };
        _scale!.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        Timer.Stop();
        Timer.Start();
    }

    private static void Build()
    {
        if (_win != null) return;
        _title = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        _sub = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        _scale = new ScaleTransform(1, 1);
        var card = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(26, 12, 26, 13),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { _title, _sub } },
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _scale,
            Margin = new Thickness(18),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Direction = 270, Opacity = 0.25 },
        };
        _win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            FontFamily = (FontFamily)Application.Current.Resources["UiFont"],
            Content = card,
            Left = -10000,
            Top = -10000,
        };
        card.Opacity = 0;
        _win.SourceInitialized += (_, _) =>
        {
            // never takes focus or clicks
            var h = new WindowInteropHelper(_win).Handle;
            var ex = (long)Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE);
            ex |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW;
            Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    private static void ApplyTheme()
    {
        var card = (Border)_win!.Content;
        card.Background = Theme.Brush(Theme.IsDark ? Color.FromArgb(0xF0, 0x2C, 0x2C, 0x2E) : Color.FromArgb(0xF2, 0xFA, 0xFA, 0xFC));
        card.BorderBrush = Theme.Brush(Theme.Hairline);
        _title!.Foreground = Theme.Brush(Theme.Text);
        _sub!.Foreground = Theme.Brush(Theme.SubText);
    }

    /// <summary>Centred near the top of the monitor under the cursor (physical pixels).</summary>
    private static void Position()
    {
        var h = new WindowInteropHelper(_win!).Handle;
        Win32.GetCursorPos(out var cur);
        var mon = Monitors.At(cur.X, cur.Y) ?? Monitors.Primary();
        // move first so the window adopts that monitor's scaling, then measure
        Win32.SetWindowPos(h, IntPtr.Zero, mon.Work.Left, mon.Work.Top, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        _win!.UpdateLayout();
        Win32.GetWindowRect(h, out var r);
        int x = mon.Work.Left + (mon.Work.Width - r.Width) / 2;
        int y = mon.Work.Top + (int)(mon.Work.Height * 0.12);
        Win32.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }
}
