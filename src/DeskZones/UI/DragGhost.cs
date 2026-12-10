using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using DeskZones.Native;

namespace DeskZones.UI;

/// <summary>
/// A floating picture of an icon that follows the cursor while it is dragged, so the icon can leave
/// its zone smoothly instead of being cut off at the zone's edge. Click-through, so drop targets
/// under it still get the drop.
/// </summary>
internal sealed class DragGhost
{
    private const double Pad = 14; // room for the shadow
    private readonly Window _win;
    private readonly Point _grab; // where the icon was grabbed, in its own DIPs
    private IntPtr _hwnd;

    private DragGhost(ImageSource picture, Size size, Point grab, int count)
    {
        _grab = grab;
        var image = new Image
        {
            Source = picture,
            Width = size.Width,
            Height = size.Height,
            Margin = new Thickness(Pad),
            RenderTransformOrigin = new Point(grab.X / size.Width, grab.Y / size.Height),
            RenderTransform = new ScaleTransform(1.06, 1.06), // lifted a little, like the edit-mode drag
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.28 },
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
            Content = count > 1 ? WithCount(image, count) : image,
            Left = -10000,
            Top = -10000,
        };
        _win.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(_win).Handle;
            var ex = (long)Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE);
            ex |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW;
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    /// <summary>Several icons travel together: the grabbed one, with how many in a badge.</summary>
    private static UIElement WithCount(Image image, int count)
    {
        var badge = new Border
        {
            MinWidth = 22,
            Height = 22,
            Padding = new Thickness(6, 0, 6, 0),
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, Pad - 4, Pad + 8, 0),
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Direction = 270, Opacity = 0.3 },
            Child = new TextBlock
            {
                Text = count.ToString(),
                Foreground = Brushes.White,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        return new Grid { Children = { image, badge } };
    }

    /// <summary>Snapshots <paramref name="view"/> as it looks now and shows it under the cursor.</summary>
    public static DragGhost Start(FrameworkElement view, Point grabInView, int count = 1)
    {
        var dpi = VisualTreeHelper.GetDpi(view);
        // everything the view draws (icon, name, hover tile), in its own coordinates
        var bounds = VisualTreeHelper.GetDescendantBounds(view);
        if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) bounds = new Rect(0, 0, view.ActualWidth, view.ActualHeight);
        var size = bounds.Size;
        grabInView -= (Vector)bounds.TopLeft;
        // draw through a brush: rendering the view itself would include its position in the zone
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(view) { Stretch = Stretch.Fill }, null, new Rect(size));
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(size.Width * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(size.Height * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();

        var ghost = new DragGhost(bmp, size, grabInView, count);
        ghost._win.Show();
        ghost.Follow();
        return ghost;
    }

    /// <summary>Keeps the grabbed point under the cursor (physical pixels, any monitor).</summary>
    public void Follow()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32.GetCursorPos(out var cur);
        double s = VisualTreeHelper.GetDpi(_win).DpiScaleX;
        Win32.SetWindowPos(_hwnd, IntPtr.Zero,
            cur.X - (int)Math.Round((Pad + _grab.X) * s), cur.Y - (int)Math.Round((Pad + _grab.Y) * s), 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    /// <summary>
    /// The button was let go: gone at once. The drop target (the desktop) may take most of a second to
    /// answer and our thread waits for it meanwhile, so this has to be a plain window call, not an animation.
    /// </summary>
    public void Release()
    {
        if (_released || _hwnd == IntPtr.Zero) return;
        _released = true;
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    private const uint SWP_HIDEWINDOW = 0x0080;

    private bool _released;

    public void Close() => _win.Close();
}
