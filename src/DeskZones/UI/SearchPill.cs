using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>The always-visible search bar on the desktop. Click to search; drag it in edit mode.</summary>
public sealed class SearchPill : Window
{
    private readonly Border _glass = new() { CornerRadius = new CornerRadius(8) };
    private readonly Border _tint = new() { CornerRadius = new CornerRadius(8) };
    private readonly Border _edge = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly TextBlock _glyph = new()
    {
        Text = "",
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = 14,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(16, 0, 10, 0),
    };
    private readonly TextBlock _label = new() { Text = "搜索程序", FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _keys = new()
    {
        Text = "Ctrl  Ctrl",
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(0, 0, 16, 0),
    };
    private bool _moving;
    private Point _moveStart;
    private Point _downAt;

    public SearchPill()
    {
        Title = "DeskZones Search Bar";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Transparent;
        Width = 300;
        Height = 42;
        FontFamily = (FontFamily)Application.Current.Resources["UiFont"];
        Cursor = Cursors.Hand;
        AllowsTransparency = true;

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_glyph, Dock.Left);
        DockPanel.SetDock(_keys, Dock.Right);
        row.Children.Add(_glyph);
        row.Children.Add(_keys);
        row.Children.Add(_label);
        Content = new Grid { Children = { _glass, _tint, _edge, row } };

        var cfg = ConfigStore.Config;
        var wa = SystemParameters.WorkArea;
        Left = cfg.SearchPillLeft ?? wa.Left + (wa.Width - Width) / 2;
        Top = cfg.SearchPillTop ?? wa.Top + 24;

        SourceInitialized += (_, _) =>
        {
            DesktopPinner.Pin(this);
            Backdrop.Apply(this, Theme.IsDark, blur: false);
        };
        Loaded += (_, _) => UpdateGlass();
        LocationChanged += (_, _) => UpdateGlass();
        WallpaperGlass.Changed += UpdateGlass;
        Theme.Changed += () =>
        {
            Backdrop.Apply(this, Theme.IsDark, blur: false);
            ApplyTheme();
        };
        ApplyTheme();

        MouseEnter += (_, _) => _tint.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        MouseLeave += (_, _) => _tint.BeginAnimation(OpacityProperty, new DoubleAnimation(0.8, TimeSpan.FromMilliseconds(200)));
        _tint.Opacity = 0.8;

        MouseLeftButtonDown += (_, e) =>
        {
            _downAt = e.GetPosition(this);
            if (!AppHost.EditingAll) return;
            _moving = true;
            _moveStart = _downAt;
            CaptureMouse();
        };
        MouseMove += (_, e) =>
        {
            if (!_moving) return;
            var p = e.GetPosition(this);
            Left += p.X - _moveStart.X;
            Top += p.Y - _moveStart.Y;
        };
        MouseLeftButtonUp += (_, e) =>
        {
            if (_moving)
            {
                _moving = false;
                ReleaseMouseCapture();
                ConfigStore.Config.SearchPillLeft = Left;
                ConfigStore.Config.SearchPillTop = Top;
                ConfigStore.SaveSoon();
                return;
            }
            if ((e.GetPosition(this) - _downAt).Length < 6) AppHost.OpenSearch();
        };
        MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu { PlacementTarget = this };
            menu.Items.Add(ZoneWindow.Menu(AppHost.EditMode ? "完成编辑" : "编辑布局（可拖动搜索条）",
                () => AppHost.SetEditMode(!AppHost.EditMode)));
            menu.Items.Add(ZoneWindow.Menu("隐藏搜索条", () =>
            {
                AppHost.SetPillVisible(false);
                ConfigStore.SaveSoon();
            }));
            menu.IsOpen = true;
        };
        AppHost.EditModeChanged += () => Cursor = AppHost.EditingAll ? Cursors.SizeAll : Cursors.Hand;
        Hotkeys.Applied += UpdateKeys;
        UpdateKeys();
    }

    private void UpdateGlass()
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero || !Win32.GetWindowRect(h, out var r)) return;
        var brush = WallpaperGlass.BrushFor(r, _glass.Background);
        if (!ReferenceEquals(brush, _glass.Background)) _glass.Background = brush;
    }

    private void UpdateKeys()
    {
        var g = ConfigStore.Config.SearchHotkey;
        _keys.Text = g == DeskZones.Models.AppConfig.Hotkeys.DoubleCtrl ? "Ctrl  Ctrl" : string.IsNullOrEmpty(g) ? "" : Hotkeys.Display(g);
    }

    private void ApplyTheme()
    {
        _tint.Background = Theme.Brush(Theme.Tint, 0.55);
        _edge.BorderBrush = Theme.Brush(Theme.Hairline);
        _glyph.Foreground = Theme.Brush(Theme.SubText);
        _label.Foreground = Theme.Brush(Theme.SubText);
        _keys.Foreground = Theme.Brush(Theme.SubText);
    }
}
