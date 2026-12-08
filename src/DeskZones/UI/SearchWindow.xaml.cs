using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskZones.Models;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>Spotlight-style launcher: installed programs + hand-added ones, pinyin aware.</summary>
public partial class SearchWindow : Window
{
    private List<SearchEntry> _results = new();
    private readonly List<Border> _rows = new();
    private int _selected;
    private bool _menuOpen;
    private bool _hiding;

    public SearchWindow()
    {
        InitializeComponent();
        new WindowInteropHelper(this).EnsureHandle();
        SourceInitialized += (_, _) => Backdrop.Apply(this, Theme.IsDark);
        ApplyTheme();
        Theme.Changed += () =>
        {
            Backdrop.Apply(this, Theme.IsDark);
            ApplyTheme();
            Refresh();
        };

        Query.TextChanged += (_, _) => Refresh();
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) =>
        {
            if (!_menuOpen) HideAnimated();
        };
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            foreach (var f in files) AddManual(f);
            Query.Text = Path.GetFileNameWithoutExtension(files[0]);
            Refresh();
        };
    }

    private void ApplyTheme()
    {
        Tint.Background = Theme.Brush(Theme.Tint, 0.92); // near-opaque: DWM blur is not available on every machine
        Edge.BorderBrush = Theme.Brush(Theme.Hairline);
        Divider.Background = Theme.Brush(Theme.Hairline);
        Query.Foreground = Theme.Brush(Theme.Text);
        Query.CaretBrush = Theme.Brush(Theme.Accent);
        Glyph.Foreground = Theme.Brush(Theme.SubText);
        Placeholder.Foreground = Theme.Brush(Theme.SubText);
        Footer.Foreground = Theme.Brush(Theme.SubText);
    }

    public void Toggle()
    {
        if (IsVisible && IsActive && !_hiding) HideAnimated();
        else ShowAnimated();
    }

    public void ShowAnimated()
    {
        _hiding = false;
        ProgramIndex.RefreshIfStale();
        PositionOnCursorScreen();
        Query.Text = "";
        Refresh();
        Root.Opacity = 0;
        Show();
        ForceForeground();
        Query.Focus();

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        var scale = new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    public void HideAnimated()
    {
        if (!IsVisible || _hiding) return;
        _hiding = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110));
        fade.Completed += (_, _) =>
        {
            if (_hiding) Hide();
            _hiding = false;
        };
        Root.BeginAnimation(OpacityProperty, fade);
    }

    private void PositionOnCursorScreen()
    {
        Win32.GetCursorPos(out var cur);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cur.X, cur.Y)).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = (screen.Left + (screen.Width - Width * dpi.DpiScaleX) / 2) / dpi.DpiScaleX;
        Top = (screen.Top + screen.Height * 0.22) / dpi.DpiScaleY;
    }

    private void ForceForeground()
    {
        // The double-Ctrl hook does not grant foreground rights; borrow them from the current foreground thread.
        var hwnd = new WindowInteropHelper(this).Handle;
        var fgThread = Win32.GetWindowThreadProcessId(Win32.GetForegroundWindow(), IntPtr.Zero);
        var me = Win32.GetCurrentThreadId();
        if (fgThread != me && fgThread != 0)
        {
            Win32.AttachThreadInput(me, fgThread, true);
            Win32.SetForegroundWindow(hwnd);
            Win32.BringWindowToTop(hwnd);
            Win32.AttachThreadInput(me, fgThread, false);
        }
        else
        {
            Win32.SetForegroundWindow(hwnd);
        }
        Activate();
    }

    private void Refresh()
    {
        var q = Query.Text;
        Placeholder.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _results = q.Trim().Length == 0 ? ProgramIndex.Frequent(6) : ProgramIndex.Search(q);
        if (q.Trim().Length > 0) _results.InsertRange(0, SceneMatches(q.Trim()));

        Results.Children.Clear();
        _rows.Clear();
        for (int i = 0; i < _results.Count; i++)
        {
            var row = BuildRow(_results[i], i);
            _rows.Add(row);
            Results.Children.Add(row);
        }
        bool any = _results.Count > 0;
        Divider.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        Results.Margin = any ? new Thickness(8, 6, 8, 4) : new Thickness(0);
        _selected = 0;
        UpdateSelection();

        if (ProgramIndex.IsBuilding && q.Length > 0)
            ProgramIndex.RebuildAsync().ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible) Refresh();
            }));
    }

    private const string ScenePrefix = "deskzones:scene:";

    /// <summary>Typing a scene's name (or "场景" / "cj") offers switching to it.</summary>
    private static List<SearchEntry> SceneMatches(string q)
    {
        var cfg = ConfigStore.Config;
        if (cfg.Scenes.Count < 2) return new();
        bool all = "场景".Contains(q) || q.Equals("cj", StringComparison.OrdinalIgnoreCase) || q.Equals("changjing", StringComparison.OrdinalIgnoreCase);
        return cfg.Scenes
            .Where(s => s.Id != cfg.ActiveSceneId && (all || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Take(4)
            .Select(s => new SearchEntry
            {
                Name = $"切换到场景「{s.Name}」",
                Path = ScenePrefix + s.Id,
                Subtitle = string.IsNullOrEmpty(s.Hotkey) ? "场景" : $"场景 · {Hotkeys.Display(s.Hotkey)}",
            })
            .ToList();
    }

    private Border BuildRow(SearchEntry e, int index)
    {
        FrameworkElement icon;
        if (e.Path.StartsWith(ScenePrefix))
            icon = new TextBlock
            {
                Text = "\uE7C4", // task view
                FontFamily = (FontFamily)Application.Current.Resources["IconFont"],
                FontSize = 24,
                Width = 32,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush(Theme.Accent),
                Margin = new Thickness(0, 0, 12, 0),
            };
        else
        {
            icon = new Image { Width = 32, Height = 32, Source = IconLoader.Get(e.Path), Margin = new Thickness(0, 0, 12, 0) };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        }
        var name = new TextBlock { Text = e.Name, FontSize = 15, Foreground = Theme.Brush(Theme.Text), TextTrimming = TextTrimming.CharacterEllipsis };
        var sub = new TextBlock { Text = e.Subtitle, FontSize = 11, Foreground = Theme.Brush(Theme.SubText), Margin = new Thickness(0, 1, 0, 0) };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, sub } };
        var grid = new DockPanel { Children = { icon, text } };
        DockPanel.SetDock(icon, Dock.Left);

        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 7, 12, 7),
            Background = Brushes.Transparent,
            Child = grid,
            Tag = index,
        };
        row.MouseEnter += (_, _) =>
        {
            _selected = index;
            UpdateSelection();
        };
        row.MouseLeftButtonUp += (_, _) => Launch(e, false);
        row.MouseRightButtonUp += (_, ev) =>
        {
            ev.Handled = true;
            ShowEntryMenu(e, row);
        };
        return row;
    }

    private void UpdateSelection()
    {
        for (int i = 0; i < _rows.Count; i++)
            _rows[i].Background = i == _selected ? Theme.Brush(Theme.Accent, 0.85) : Brushes.Transparent;
        for (int i = 0; i < _rows.Count; i++)
        {
            var white = i == _selected;
            var panel = (StackPanel)((DockPanel)_rows[i].Child).Children[1];
            ((TextBlock)panel.Children[0]).Foreground = white ? Brushes.White : Theme.Brush(Theme.Text);
            ((TextBlock)panel.Children[1]).Foreground = white ? Theme.Brush(Colors.White, 0.75) : Theme.Brush(Theme.SubText);
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        switch (e.Key)
        {
            case Key.Escape:
                HideAnimated();
                e.Handled = true;
                break;
            case Key.Down:
                if (_results.Count > 0) _selected = (_selected + 1) % _results.Count;
                UpdateSelection();
                e.Handled = true;
                break;
            case Key.Up:
                if (_results.Count > 0) _selected = (_selected - 1 + _results.Count) % _results.Count;
                UpdateSelection();
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                if (_selected >= _results.Count) return;
                var entry = _results[_selected];
                if (mods.HasFlag(ModifierKeys.Shift) && !entry.Path.StartsWith(ScenePrefix))
                {
                    HideAnimated();
                    Launcher.OpenLocation(entry.Path);
                }
                else
                {
                    Launch(entry, mods.HasFlag(ModifierKeys.Control));
                }
                break;
        }
    }

    private void Launch(SearchEntry e, bool admin)
    {
        HideAnimated();
        if (e.Path.StartsWith(ScenePrefix))
        {
            AppHost.SwitchScene(e.Path[ScenePrefix.Length..]);
            return;
        }
        Launcher.Launch(e.Path, admin && Launcher.CanRunAsAdmin(e.Path));
    }

    private void ShowEntryMenu(SearchEntry e, FrameworkElement anchor)
    {
        if (e.Path.StartsWith(ScenePrefix)) return;
        var menu = new ContextMenu();
        var add = new MenuItem { Header = "添加到分区" };
        foreach (var zone in AppHost.Zones.ToList())
        {
            var z = zone;
            add.Items.Add(ZoneWindow.Menu(z.Zone.Name, () => z.AddItem(e.Name, e.Path)));
        }
        add.IsEnabled = add.Items.Count > 0;
        menu.Items.Add(add);
        menu.Items.Add(new Separator());
        menu.Items.Add(ZoneWindow.Menu("打开", () => Launch(e, false)));
        if (Launcher.CanRunAsAdmin(e.Path))
            menu.Items.Add(ZoneWindow.Menu("以管理员身份运行", () => Launch(e, true)));
        menu.Items.Add(ZoneWindow.Menu("打开所在位置", () =>
        {
            HideAnimated();
            Launcher.OpenLocation(e.Path);
        }));
        if (e.Manual)
            menu.Items.Add(ZoneWindow.Menu("从搜索中移除", () =>
            {
                ConfigStore.Config.ManualPrograms.RemoveAll(m => string.Equals(m.Path, e.Path, StringComparison.OrdinalIgnoreCase));
                ConfigStore.SaveSoon();
                Refresh();
            }));

        _menuOpen = true;
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            if (IsVisible) Activate();
        };
        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    public static void AddManual(string path)
    {
        var (name, launchPath) = ShortcutStore.Import(path);
        var list = ConfigStore.Config.ManualPrograms;
        if (list.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(Path.GetExtension(m.Path), Path.GetExtension(launchPath), StringComparison.OrdinalIgnoreCase)))
            return;
        list.Add(new ManualProgram { Name = name, Path = launchPath });
        ConfigStore.SaveNow(); // the index child process reads it from disk
        _ = ProgramIndex.RebuildAsync();
    }
}
