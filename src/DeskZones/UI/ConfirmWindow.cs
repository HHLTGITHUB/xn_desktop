using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>
/// "Delete this?" sheet shown right beside the icon it is about: 直接删除 (gone for good) on the left,
/// 取消 and a red 删除 (recycle bin) on the right.
/// </summary>
internal sealed class ConfirmWindow : SheetWindow
{
    public enum Choice { Cancel, Recycle, Permanent }

    private Choice _choice = Choice.Cancel;
    private readonly Win32.RECT? _anchor;

    private static readonly Brush Red = Frozen(Color.FromRgb(0xFF, 0x3B, 0x30));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private ConfirmWindow(string title, string message, Win32.RECT? anchor) : base(title, 380)
    {
        _anchor = anchor;
        Body.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Theme.Brush(Theme.SubText),
        });

        var permanent = MakeButton("直接删除", false);
        permanent.Foreground = Red;
        permanent.ToolTip = "不进回收站，删了就找不回来";
        var cancel = MakeButton("取消", false);
        var recycle = MakeButton("删除", true);
        recycle.Background = Red;
        permanent.Click += (_, _) => Finish(Choice.Permanent);
        cancel.Click += (_, _) => Close();
        recycle.Click += (_, _) => Finish(Choice.Recycle);

        var right = ButtonRow(cancel, recycle);
        right.Margin = new Thickness(0);
        permanent.MinWidth = 64;
        permanent.Padding = new Thickness(14, 5, 14, 5);
        var row = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        DockPanel.SetDock(permanent, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(permanent);
        row.Children.Add(right);
        Body.Children.Add(row);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Finish(Choice.Recycle);
        };

        if (anchor is { } a)
        {
            // Cloaked (DWM keeps it off screen entirely) until it has been drawn and moved beside the
            // icon, so it never shows up anywhere else first, not even as an empty frame.
            WindowStartupLocation = WindowStartupLocation.Manual;
            SourceInitialized += (_, _) =>
            {
                LayeredFade.Cloak(Handle, true);
                // onto the icon's monitor first, so the sheet takes that monitor's scale
                var work = Monitors.For(a).Work;
                Win32.SetWindowPos(Handle, IntPtr.Zero, work.Left, work.Top, 0, 0,
                    Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            };
            ContentRendered += (_, _) =>
            {
                PlaceBeside(a);
                LayeredFade.Cloak(Handle, false);
            };
        }
        Loaded += (_, _) => Activate();
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    private void Finish(Choice choice)
    {
        _choice = choice;
        Close();
    }

    /// <summary>To the right of the icon (left when there is no room), top edges level, kept on screen.</summary>
    private void PlaceBeside(Win32.RECT icon)
    {
        Win32.GetWindowRect(Handle, out var me);
        var work = Monitors.For(icon).Work;
        const int gap = 12;
        int x = icon.Right + gap;
        if (x + me.Width > work.Right) x = icon.Left - gap - me.Width;
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - me.Width));
        int y = Math.Clamp(icon.Top, work.Top, Math.Max(work.Top, work.Bottom - me.Height));
        Win32.SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    /// <param name="anchor">the icon, in physical screen pixels; null centres the sheet</param>
    public static Choice Ask(string title, string message, Win32.RECT? anchor = null)
    {
        var w = new ConfirmWindow(title, message, anchor);
        w.ShowDialog();
        return w._choice;
    }
}
