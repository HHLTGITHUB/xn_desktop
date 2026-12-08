using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>Small frosted dialog base used for one-line input and the zone appearance panel.</summary>
public class SheetWindow : Window
{
    protected readonly StackPanel Body = new() { Margin = new Thickness(20, 18, 20, 18) };

    public SheetWindow(string title, double width)
    {
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = width;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = (FontFamily)Application.Current.Resources["UiFont"];
        AllowsTransparency = true;
        SourceInitialized += (_, _) => Backdrop.Apply(this, Theme.IsDark);

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Brush(Theme.Text),
            Margin = new Thickness(0, 0, 0, 14),
        };
        Body.Children.Add(heading);
        Content = new Grid
        {
            Children =
            {
                new Border { CornerRadius = new CornerRadius(8), Background = Theme.Brush(Theme.Tint, 0.94) },
                new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Theme.Brush(Theme.Hairline) },
                Body,
            },
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not TextBox && e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    protected TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Theme.Brush(Theme.SubText),
        Margin = new Thickness(0, 10, 0, 6),
    };

    protected StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(8, 0, 0, 0);
            b.MinWidth = 64;
            b.Padding = new Thickness(14, 5, 14, 5);
            row.Children.Add(b);
        }
        return row;
    }

    protected static Button MakeButton(string text, bool primary) => new()
    {
        Content = text,
        Style = (Style)Application.Current.Resources[primary ? "PillButton" : "SubtleButton"],
    };
}

public sealed class PromptWindow : SheetWindow
{
    private readonly TextBox _box;
    private bool _ok;

    private PromptWindow(string title, string value) : base(title, 340)
    {
        _box = new TextBox { Text = value, Style = (Style)Application.Current.Resources["Field"] };
        Body.Children.Add(_box);
        var ok = MakeButton("确定", true);
        var cancel = MakeButton("取消", false);
        ok.Click += (_, _) =>
        {
            _ok = true;
            Close();
        };
        cancel.Click += (_, _) => Close();
        Body.Children.Add(ButtonRow(cancel, ok));
        _box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            _ok = true;
            Close();
        };
        Loaded += (_, _) =>
        {
            Activate();
            _box.Focus();
            _box.SelectAll();
        };
    }

    public static string? Ask(string title, string value)
    {
        var w = new PromptWindow(title, value);
        w.ShowDialog();
        return w._ok ? w._box.Text : null;
    }
}
