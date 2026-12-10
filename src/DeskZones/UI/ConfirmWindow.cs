using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>"Are you sure?" sheet with a red action button, for things that touch real files.</summary>
public sealed class ConfirmWindow : SheetWindow
{
    private bool _ok;

    private ConfirmWindow(string title, string message, string action) : base(title, 360)
    {
        Body.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Theme.Brush(Theme.SubText),
        });
        var cancel = MakeButton("取消", false);
        var ok = MakeButton(action, true);
        ok.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
        ok.Click += (_, _) =>
        {
            _ok = true;
            Close();
        };
        cancel.Click += (_, _) => Close();
        Body.Children.Add(ButtonRow(cancel, ok));
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            _ok = true;
            Close();
        };
        Loaded += (_, _) => Activate();
    }

    public static bool Ask(string title, string message, string action = "删除")
    {
        var w = new ConfirmWindow(title, message, action);
        w.ShowDialog();
        return w._ok;
    }
}
