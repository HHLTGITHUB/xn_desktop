using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskZones.Models;
using DeskZones.Native;
using DeskZones.Services;

namespace DeskZones.UI;

public enum SortMode { Name, Type, Usage, Modified, Size }

/// <summary>
/// One zone on the desktop. Two kinds:
/// shortcut zone (Zone.FolderPath == null): a container of launch entries, files stay where they are;
/// folder zone: a live view of a real folder; dropping files in moves/copies them into it.
/// </summary>
public partial class ZoneWindow : Window
{
    private const double HeaderHeight = 37; // header + hairline
    private const double PadTop = 4;
    private const double MinW = 180, MinH = 120;
    private const int MaxFolderItems = 500;

    public ZoneConfig Zone { get; }
    public bool IsFolder => Zone.FolderPath != null;

    private DispatcherTimer? _flashBlink;

    /// <summary>
    /// The red dot after the title blinks while a program in this zone blinks its tray icon. It is
    /// switched twice a second rather than animated: each change redraws the whole zone on the CPU.
    /// </summary>
    private void UpdateFlashDot()
    {
        var names = Zone.Items.Where(TrayFlash.IsFlashing).Select(i => i.Name).Distinct().ToList();
        if (names.Count == 0)
        {
            _flashBlink?.Stop();
            FlashDot.Visibility = Visibility.Collapsed;
            return;
        }
        FlashDot.ToolTip = string.Join("、", names) + " 有新消息";
        FlashDot.Visibility = Visibility.Visible;
        FlashDot.Opacity = 1;
        if (_flashBlink == null)
        {
            _flashBlink = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _flashBlink.Tick += (_, _) => FlashDot.Opacity = FlashDot.Opacity > 0.5 ? 0.2 : 1;
        }
        _flashBlink.Start();
    }

    /// <summary>In edit mode: every zone from the tray, or just this one from its own menu.</summary>
    private bool Editing => AppHost.IsEditing(this);

    private readonly List<ItemView> _views = new();

    // edit-mode item drag (rearrange / move between zones)
    private ItemView? _dragView;
    private Point _dragStart;
    private Point _dragOrigin;
    private bool _dragging;

    // locked-mode press, which may turn into a drag out to other apps
    private ItemView? _pressView;
    private Point _pressPoint;
    private Point _pressInView; // where on the icon it was grabbed

    // An icon of ours being dragged (OLE, so it can also go to other apps). Drops on our own zones move it.
    private static (ZoneWindow Zone, ItemView View, List<ItemView> Group)? _outgoing;

    // selection (rubber band, Ctrl+click): what drag-out, Delete and the right-click menu act on
    private readonly HashSet<ItemView> _selection = new();
    private System.Windows.Shapes.Rectangle? _band;
    private Point _bandStart;
    private bool _banding;
    private HashSet<ItemView>? _bandBase;
    private bool _pressWasSelected; // pressed an icon that was already selected: a plain click narrows to it

    // window move state
    private bool _moving;
    private bool _headerHover;
    private Win32.POINT _resizeCursor;
    private Win32.RECT _resizeRect;
    private Win32.POINT _moveCursor;
    private Win32.RECT _moveRect;
    private bool _displaced; // parked on the primary screen because its monitor is gone
    private bool _closing;

    // appearing: drawn while cloaked, then faded in by the compositor together with the zones opened with it
    private bool _drawn, _revealed;
    private Action? _stopFade;
    /// <summary>Set while a whole scene is being opened, so its zones appear together.</summary>
    internal static bool HoldReveal;
    private static Action? _onReveal;

    // folder zone
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _syncTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<string, Point> _pendingPlacement = new(StringComparer.OrdinalIgnoreCase);
    private bool _folderMissing;

    // toast
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private Action? _toastUndo;

    public ZoneWindow(ZoneConfig zone)
    {
        InitializeComponent();
        Zone = zone;
        Left = zone.Left;
        Top = zone.Top;
        Width = Math.Max(MinW, zone.Width);
        Height = zone.Collapsed ? HeaderHeight : Math.Max(MinH, zone.Height);

        SourceInitialized += (_, _) =>
        {
            LayeredFade.Cloak(Handle, true); // shown only once drawn, see RevealWhenReady
            DesktopPinner.Pin(this);
            Backdrop.Apply(this, Theme.IsDark, blur: false);
            PlaceOnScreen(AppHost.Zones.Count(z => z.IsDisplaced));
        };
        Loaded += (_, _) =>
        {
            Layout(false);
            UpdateGlass();
            // in case the first frame never reports in
            var fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            fallback.Tick += (_, _) =>
            {
                fallback.Stop();
                MarkDrawn();
            };
            fallback.Start();
        };
        ContentRendered += (_, _) => MarkDrawn();
        SizeChanged += (_, _) =>
        {
            Layout(true);
            UpdateGlass();
        };
        LocationChanged += (_, _) => UpdateGlass();
        Theme.Changed += OnThemeChanged;
        AppHost.EditModeChanged += OnEditModeChanged;
        TrayFlash.Changed += UpdateFlashDot;
        WallpaperGlass.Changed += UpdateGlass;
        Closed += (_, _) =>
        {
            _closing = true; // a fade that ends later must not close it again
            Theme.Changed -= OnThemeChanged;
            AppHost.EditModeChanged -= OnEditModeChanged;
            TrayFlash.Changed -= UpdateFlashDot;
            _flashBlink?.Stop();
            if (AppHost.EditOnly == this) AppHost.SetEditMode(false);
            WallpaperGlass.Changed -= UpdateGlass;
            _watcher?.Dispose();
            _syncTimer.Stop();
            _toastTimer.Stop();
        };

        if (IsFolder) SyncFolder(initial: true);
        foreach (var item in zone.Items) AddView(item);
        if (IsFolder) StartWatching();
        else
        {
            // entries whose file was moved or deleted while we run turn grey (and back, if it returns)
            var missingCheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            missingCheck.Tick += (_, _) =>
            {
                foreach (var v in _views.ToList()) v.CheckMissing();
            };
            missingCheck.Start();
            Closed += (_, _) => missingCheck.Stop();
        }

        _syncTimer.Tick += (_, _) =>
        {
            _syncTimer.Stop();
            SyncFolder(initial: false);
        };
        _toastTimer.Tick += (_, _) => HideToast();
        ToastUndo.Click += (_, _) =>
        {
            var undo = _toastUndo;
            HideToast();
            undo?.Invoke();
        };

        Header.MouseLeftButtonDown += Header_MouseLeftButtonDown;
        Header.MouseMove += Header_MouseMove;
        Header.MouseLeftButtonUp += Header_MouseLeftButtonUp;
        Header.MouseEnter += (_, _) =>
        {
            _headerHover = true;
            FadeTo(CollapseGlyph, Editing ? 0 : 0.55, 150);
            UpdateLockButton();
        };
        Header.MouseLeave += (_, _) =>
        {
            _headerHover = false;
            FadeTo(CollapseGlyph, 0, 250);
            UpdateLockButton();
        };
        LockButton.MouseLeftButtonDown += (_, e) => e.Handled = true; // not the start of a move
        LockButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleLocked();
        };
        LockButton.MouseEnter += (_, _) => LockButton.Background = Theme.Brush(Theme.Text, 0.08);
        LockButton.MouseLeave += (_, _) => LockButton.Background = Brushes.Transparent;
        DoneButton.Click += (_, _) => AppHost.SetEditMode(false);
        TitleEditor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) EndRename(true);
            else if (e.Key == Key.Escape) EndRename(false);
        };
        TitleEditor.LostKeyboardFocus += (_, _) => EndRename(true);

        // rubber band: press on an empty spot and drag; items handle their own presses
        Scroller.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(Band_MouseDown), true);
        Scroller.MouseMove += Band_MouseMove;
        Scroller.MouseLeftButtonUp += (_, _) => EndBand();
        Scroller.LostMouseCapture += (_, _) => EndBand();
        KeyDown += OnKeyDown;

        foreach (var corner in new[] { CornerTL, CornerTR, CornerBL, CornerBR })
        {
            corner.DragStarted += Corner_DragStarted;
            corner.DragDelta += Corner_DragDelta;
            corner.DragCompleted += Corner_DragCompleted;
        }

        MouseRightButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            ShowZoneMenu();
        };

        DragEnter += (s, e) =>
        {
            _refuseHintShown = false;
            OnDragOver(s, e);
        };
        DragOver += OnDragOver;
        DragLeave += (_, _) =>
        {
            FadeTo(DropHint, 0, 150);
        };
        Drop += OnDrop;

        ApplyAppearance();
        OnEditModeChanged();
    }

    // ───────────────────────── appearance ─────────────────────────

    public void ApplyAppearance()
    {
        Tint.Background = Theme.Brush(Theme.Tint, Zone.TintOpacity);
        Edge.BorderBrush = Theme.Brush(Theme.Hairline);
        HeaderLine.Background = Theme.Brush(Theme.Hairline);
        TitleText.Text = Zone.Name;
        TitleText.Foreground = Theme.Brush(Theme.Text);
        FolderGlyph.Foreground = Theme.Brush(Theme.Text);
        FolderGlyph.Visibility = IsFolder ? Visibility.Visible : Visibility.Collapsed;
        TitleRow.ToolTip = IsFolder ? Zone.FolderPath : null;
        CollapseGlyph.Foreground = Theme.Brush(Theme.Text);
        CollapseGlyph.Text = Zone.Collapsed ? "" : "";
        EmptyHint.Foreground = Theme.Brush(Theme.SubText);
        DropHint.BorderBrush = Theme.Brush(Theme.Accent);
        DropHint.Background = Theme.Brush(Theme.Accent, 0.08);
        EditOutline.Stroke = Theme.Brush(Theme.Accent, 0.9);
        Toast.Background = Theme.Brush(Color.FromArgb(0xEB, 0x2C, 0x2C, 0x2E));

        ImageLayer.Background = null;
        if (!string.IsNullOrEmpty(Zone.BackgroundImage))
        {
            var path = Zone.BackgroundImage;
            var decoding = DecodeImage(path);
            if (decoding.IsCompleted) SetImage(decoding.Result);
            else decoding.ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                if (Zone.BackgroundImage == path) SetImage(t.Result);
            }));
        }
        ImageLayer.Opacity = Zone.ImageOpacity;
        UpdateEmptyHint();
    }

    private void SetImage(BitmapSource? bmp) =>
        ImageLayer.Background = bmp == null ? null : new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };

    /// <summary>Zone pictures, decoded once per file on a background thread (two zones often share one).</summary>
    private static readonly Dictionary<string, Task<BitmapSource?>> Images = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts decoding the pictures of these zones before their windows are built.</summary>
    internal static void PrefetchImages(IEnumerable<ZoneConfig> zones)
    {
        foreach (var z in zones)
            if (!string.IsNullOrEmpty(z.BackgroundImage)) DecodeImage(z.BackgroundImage);
    }

    private static Task<BitmapSource?> DecodeImage(string path)
    {
        if (Images.TryGetValue(path, out var task) && (!task.IsCompleted || task.Result != null)) return task;
        task = Task.Run<BitmapSource?>(() =>
        {
            try
            {
                if (!File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path);
                bmp.CacheOption = BitmapCacheOption.OnLoad; // do not lock the file
                bmp.DecodePixelWidth = 1600;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null; // unreadable picture: just no background
            }
        });
        Images[path] = task;
        return task;
    }

    private void UpdateGlass()
    {
        if (Handle == IntPtr.Zero) return;
        var brush = WallpaperGlass.BrushFor(ScreenRect, Glass.Background);
        if (!ReferenceEquals(brush, Glass.Background)) Glass.Background = brush;
    }


    private void OnThemeChanged()
    {
        Backdrop.Apply(this, Theme.IsDark, blur: false);
        ApplyAppearance();
        foreach (var v in _views) v.ApplyTheme();
    }

    private void MarkDrawn()
    {
        if (_drawn) return;
        _drawn = true;
        RevealWhenReady();
    }

    /// <summary>
    /// Fades in every zone that is drawn and not yet on screen, all at once, when none is still
    /// being drawn. <paramref name="alongside"/> runs at that moment (a scene switch fades the old zones out).
    /// </summary>
    internal bool IsRevealed => _revealed;

    private static bool _glassWaitArmed, _glassWaitOver;

    internal static void RevealWhenReady(Action? alongside = null)
    {
        if (alongside != null) _onReveal = alongside;
        if (HoldReveal) return;
        var waiting = AppHost.Zones.Where(z => !z._closing && !z._revealed).ToList();
        if (waiting.Any(z => !z._drawn)) return;
        if (!WallpaperGlass.Ready && !_glassWaitOver)
        {
            // the blurred wallpaper is still being made: show the zones with it, not before
            if (_glassWaitArmed) return;
            _glassWaitArmed = true;
            void Go()
            {
                if (_glassWaitOver) return;
                _glassWaitOver = true;
                WallpaperGlass.Changed -= Go;
                RevealWhenReady();
            }
            WallpaperGlass.Changed += Go;
            var giveUp = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            giveUp.Tick += (_, _) =>
            {
                giveUp.Stop();
                Go();
            };
            giveUp.Start();
            return;
        }
        // a moment for the last frame to reach the window while it is still cloaked
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(waiting.Count > 0 ? 40 : 0) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var go = waiting.Where(z => !z._closing && !z._revealed).ToList();
            var handles = new List<IntPtr>();
            foreach (var z in go)
            {
                z._revealed = true;
                LayeredFade.SetAlpha(z.Handle, 0);
                LayeredFade.Cloak(z.Handle, false);
                handles.Add(z.Handle);
            }
            var stop = handles.Count > 0 ? LayeredFade.Run(handles, 0, 1, 280) : null;
            foreach (var z in go) z._stopFade = stop;
            var along = _onReveal;
            _onReveal = null;
            along?.Invoke();
        };
        t.Start();
    }

    public void CloseAnimated()
    {
        if (_closing) return;
        _closing = true;
        _stopFade?.Invoke();
        if (!_revealed)
        {
            Close(); // never shown: nothing to fade
            return;
        }
        LayeredFade.Run(new[] { Handle }, 1, 0, 180, () =>
        {
            // out of sight now; tearing the window down can wait until the other zones finish fading in
            LayeredFade.Cloak(Handle, true);
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Close);
        });
    }

    /// <summary>For "hide all zones": fade out and hide, keeping the window.</summary>
    public void HideAnimated()
    {
        _stopFade?.Invoke();
        _stopFade = LayeredFade.Run(new[] { Handle }, 1, 0, 180, () =>
        {
            if (AppHost.ZonesHidden) Hide();
            else LayeredFade.SetAlpha(Handle, 1); // shown again meanwhile
        });
    }

    public void ShowAnimated()
    {
        if (_closing) return;
        _stopFade?.Invoke();
        if (IsVisible)
        {
            _stopFade = LayeredFade.Run(new[] { Handle }, 0, 1, 280);
            return;
        }
        LayeredFade.Cloak(Handle, true);
        Show();
        // let WPF put its frame up while cloaked, then fade in from transparent
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_closing || AppHost.ZonesHidden) return; // hidden again meanwhile
            LayeredFade.SetAlpha(Handle, 0);
            LayeredFade.Cloak(Handle, false);
            _stopFade = LayeredFade.Run(new[] { Handle }, 0, 1, 280);
        };
        t.Start();
    }

    private void OnEditModeChanged()
    {
        bool on = Editing;
        EditOutline.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateLockButton();
        foreach (var v in _views) ApplyEditMode(v);
        if (!on) EndRename(true);
    }

    private void UpdateEmptyHint()
    {
        if (IsFolder)
            EmptyHint.Text = _folderMissing
                ? $"找不到文件夹\n{Zone.FolderPath}"
                : "文件夹是空的\n拖进来的文件会放进这个文件夹";
        else
            EmptyHint.Text = "把程序或文件拖到这里\n或双击 Ctrl 搜索，右键结果添加";
        EmptyHint.Visibility = Zone.Items.Count == 0 && !Zone.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───────────────────────── toast ─────────────────────────

    /// <summary>A small pill at the bottom of the zone, e.g. "已按名称排序 · 撤销".</summary>
    public void ShowToast(string text, Action? undo)
    {
        ToastText.Text = text;
        _toastUndo = undo;
        ToastUndo.Visibility = undo != null ? Visibility.Visible : Visibility.Collapsed;
        Toast.Visibility = Visibility.Visible;
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        ToastShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        _toastUndo = null;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) =>
        {
            if (_toastUndo == null) Toast.Visibility = Visibility.Collapsed;
        };
        Toast.BeginAnimation(OpacityProperty, fade);
    }

    // ───────────────────────── grid layout ─────────────────────────

    private double AvailableWidth => Math.Max(ItemView.CellW, (Scroller.ActualWidth > 0 ? Scroller.ActualWidth : Width) - 8);
    private int Cols => Math.Max(1, (int)(AvailableWidth / ItemView.CellW));
    private double OffsetX => 4 + (AvailableWidth - Cols * ItemView.CellW) / 2;

    private Point CellPos(int col, int row) => new(OffsetX + col * ItemView.CellW, PadTop + row * ItemView.CellH);

    /// <summary>
    /// The zone got wider or narrower: re-flow the icons in reading order, so a wider zone fills
    /// its rows and a narrower one wraps them. Positions keep their order (and any gaps) as an
    /// index, so narrowing and widening again gives back the same layout.
    /// </summary>
    private void SyncGrid()
    {
        int cols = Cols;
        int old = Zone.GridCols ?? (Zone.Items.Count == 0 ? cols : Zone.Items.Max(i => i.Col) + 1);
        if (old > 0 && old != cols)
        {
            foreach (var it in Zone.Items)
            {
                if (it.Col < 0 || it.Row < 0) continue; // not placed yet
                int index = it.Row * old + Math.Min(it.Col, old - 1);
                (it.Col, it.Row) = (index % cols, index / cols);
            }
        }
        if (Zone.GridCols != cols)
        {
            Zone.GridCols = cols;
            ConfigStore.SaveSoon();
        }
    }

    /// <summary>Keeps every item on its own cell inside the current column count.</summary>
    private void Normalize()
    {
        SyncGrid();
        int cols = Cols;
        var taken = new HashSet<(int, int)>();
        var misplaced = new List<ZoneItem>();
        foreach (var it in Zone.Items)
        {
            if (it.Col >= 0 && it.Col < cols && it.Row >= 0 && taken.Add((it.Col, it.Row))) continue;
            misplaced.Add(it);
        }
        foreach (var it in misplaced)
        {
            var (c, r) = FirstFree(taken, cols);
            it.Col = c;
            it.Row = r;
            taken.Add((c, r));
        }
    }

    private static (int, int) FirstFree(HashSet<(int, int)> taken, int cols)
    {
        for (int r = 0; ; r++)
            for (int c = 0; c < cols; c++)
                if (!taken.Contains((c, r))) return (c, r);
    }

    private void Layout(bool animate)
    {
        if (!IsLoaded) return;
        Normalize();
        foreach (var v in _views)
        {
            if (v == _dragView && _dragging) continue;
            var p = CellPos(v.Item.Col, v.Item.Row);
            v.MoveTo(p.X, p.Y, animate);
        }
        int rows = Zone.Items.Count == 0 ? 0 : Zone.Items.Max(i => i.Row) + 1;
        ItemsCanvas.Width = AvailableWidth;
        ItemsCanvas.Height = rows * ItemView.CellH + PadTop * 2;
        UpdateEmptyHint();
    }

    // ───────────────────────── items ─────────────────────────

    private ItemView AddView(ZoneItem item)
    {
        var v = new ItemView(item, isEntry: !IsFolder);
        ApplyEditMode(v);
        v.MouseLeftButtonDown += Item_MouseLeftButtonDown;
        v.MouseMove += Item_MouseMove;
        v.MouseLeftButtonUp += Item_MouseLeftButtonUp;
        v.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ClaimSelection();
            if (v.IsSelected && _selection.Count > 1)
            {
                ShowSelectionMenu();
                return;
            }
            ClearSelection();
            Select(v, true);
            ShowItemMenu(v);
        };
        v.RemoveRequested += RemoveItem;
        _views.Add(v);
        ItemsCanvas.Children.Add(v);
        return v;
    }

    /// <summary>Adds a program/file to this shortcut zone; <paramref name="canvasPoint"/> picks the cell if free.</summary>
    public void AddItem(string name, string path, Point? canvasPoint = null, string? movedFrom = null)
    {
        if (IsFolder) return;
        if (Zone.Items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        var item = new ZoneItem { Name = name, Path = path, Col = -1, Row = -1, MovedFrom = movedFrom };
        PlaceAt(item, canvasPoint);
        Zone.Items.Add(item);
        ShowNewView(item);
        if (Zone.Collapsed) ToggleCollapse();
        Layout(true);
        ConfigStore.SaveSoon();
    }

    /// <summary>
    /// Shortcut zones: takes dropped or picked paths by <see cref="ZoneFiles"/>' rules. Programs, shortcuts
    /// and folders become entries; documents of an allowed type move in; other documents are refused,
    /// with a toast that says why. Returns how many were taken.
    /// </summary>
    private int AcceptFiles(IReadOnlyList<string> files, Point? at)
    {
        Point? next = at;
        var refused = new List<string>();
        int taken = 0;
        foreach (var f in files)
        {
            try
            {
                switch (ZoneFiles.Classify(f))
                {
                    case ZoneFiles.Kind.Entry:
                        var (name, path) = ShortcutStore.Import(f);
                        AddItem(name, path, next);
                        break;
                    case ZoneFiles.Kind.MoveIn:
                        string stored;
                        try
                        {
                            stored = ZoneFiles.MoveIn(f);
                        }
                        catch when (ZoneFiles.IsShortcut(f))
                        {
                            // a shortcut we may not move (in use, no rights): keep a copy as before
                            var (n, p) = ShortcutStore.Import(f);
                            AddItem(n, p, next);
                            break;
                        }
                        var shown = ZoneFiles.IsShortcut(stored)
                            ? Path.GetFileNameWithoutExtension(f)
                            : Path.GetFileName(stored);
                        AddItem(shown, stored, next, movedFrom: f);
                        break;
                    default:
                        refused.Add(f);
                        continue;
                }
                next = null; // the rest of a multi-file drop go to the next free cells
                taken++;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"无法添加 {f}\n{ex.Message}", "小年桌面");
            }
        }
        if (refused.Count > 0) ShowToast(RefusalText(refused), null);
        return taken;
    }

    /// <summary>"快捷方式分区只放程序，.txt 文件请拖到文件夹分区（或在设置里允许这类文件）"</summary>
    private static string RefusalText(IEnumerable<string> refused)
    {
        var exts = refused.Select(f => Path.GetExtension(f).ToLowerInvariant())
            .Where(e => e.Length > 0).Distinct().Take(3).ToList();
        var what = exts.Count > 0 ? string.Join("、", exts) + " 文件" : "文档";
        return $"快捷方式分区只放程序，{what}请拖到文件夹分区（或在设置里允许这类文件）";
    }

    private bool _refuseHintShown;

    private void ShowNewView(ZoneItem item)
    {
        var v = AddView(item);
        var p = CellPos(item.Col, item.Row);
        v.MoveTo(p.X, p.Y, false);
        PopIn(v);
    }

    /// <summary>
    /// An item was dragged here from another zone in edit mode.
    /// Returns true when the source should drop its copy (the item moved), false when it stays there too.
    /// </summary>
    public bool ReceiveFromZone(ZoneWindow source, ZoneItem item, Point? at)
    {
        if (!IsFolder && !source.IsFolder)
        {
            PlaceAt(item, at);
            Zone.Items.Add(item);
            ShowNewView(item);
            Layout(true);
            ConfigStore.SaveSoon();
            return true;
        }
        if (!IsFolder && source.IsFolder)
        {
            // from a folder zone: programs and folders are pinned (the file stays put), allowed documents move in
            if (AcceptFiles(new[] { item.Path }, at) > 0) source.ScheduleSync();
            return false;
        }
        if (IsFolder && source.IsFolder)
        {
            // folder → folder: really move the file
            if (at is Point p) _pendingPlacement[Path.Combine(Zone.FolderPath!, Path.GetFileName(item.Path))] = p;
            FileOps.Transfer(new[] { item.Path }, Zone.FolderPath!, move: true, Handle);
            SyncFolder(false);
            source.SyncFolder(false);
            return false; // the source's watcher/sync removes it
        }
        if (ZoneFiles.IsStored(item.Path) && File.Exists(item.Path))
        {
            // a document that lives in the shortcut zone: the file itself moves into this folder
            if (at is Point p) _pendingPlacement[Path.Combine(Zone.FolderPath!, Path.GetFileName(item.Path))] = p;
            FileOps.Transfer(new[] { item.Path }, Zone.FolderPath!, move: true, Handle);
            if (!File.Exists(item.Path)) source.Forget(item);
            SyncFolder(false);
            return false;
        }
        ShowToast("快捷方式不能放进文件夹分区", null);
        return false;
    }

    /// <summary>Drops the entry for an item whose file was moved somewhere else.</summary>
    internal void Forget(ZoneItem item)
    {
        var v = _views.FirstOrDefault(x => x.Item == item);
        if (v != null) DetachItem(v);
        else Zone.Items.Remove(item);
        ConfigStore.SaveSoon();
    }

    private void PlaceAt(ZoneItem item, Point? canvasPoint)
    {
        SyncGrid();
        int cols = Cols;
        var taken = Zone.Items.Select(i => (i.Col, i.Row)).ToHashSet();
        if (canvasPoint is Point pt)
        {
            var (c, r) = CellFromPoint(pt);
            if (!taken.Contains((c, r)))
            {
                item.Col = c;
                item.Row = r;
                return;
            }
        }
        (item.Col, item.Row) = FirstFree(taken, cols);
    }

    private (int Col, int Row) CellFromPoint(Point p)
    {
        int col = (int)Math.Floor((p.X - OffsetX) / ItemView.CellW);
        int row = (int)Math.Floor((p.Y - PadTop) / ItemView.CellH);
        return (Math.Clamp(col, 0, Cols - 1), Math.Max(0, row));
    }

    private static void PopIn(ItemView v)
    {
        var scale = (ScaleTransform)((TransformGroup)v.RenderTransform).Children[0];
        var anim = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        v.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>Shortcut zones: take the entry out, with an undo (see <see cref="RemoveEntries"/>).</summary>
    /// <summary>
    /// The "−" badge: grey for an entry that only leaves the zone, red for a real file or folder,
    /// which it deletes (to the recycle bin, after asking).
    /// </summary>
    private void ApplyEditMode(ItemView v)
    {
        bool real = IsFolder || ZoneFiles.IsStoredDocument(v.Item.Path);
        v.SetEditMode(Editing, true, real ? "删除（移到回收站，删除前会确认）" : null);
    }

    private void RemoveItem(ItemView v)
    {
        if (IsFolder || ZoneFiles.IsStoredDocument(v.Item.Path)) DeleteWithConfirm(v);
        else RemoveEntries(new List<ItemView> { v });
    }

    /// <summary>Red badge: the file or folder goes to the recycle bin once the user says so.</summary>
    private void DeleteWithConfirm(ItemView v)
    {
        var path = v.Item.Path;
        bool folder = Directory.Exists(path);
        if (!folder && !File.Exists(path))
        {
            if (!IsFolder) DropEntry(v); // already gone: just tidy the zone
            ScheduleSync();
            return;
        }
        var what = folder ? "文件夹和里面的所有内容" : "这个文件";
        var tl = v.PointToScreen(new Point(0, 0));
        var br = v.PointToScreen(new Point(v.ActualWidth, v.ActualHeight));
        var icon = new Win32.RECT { Left = (int)tl.X, Top = (int)tl.Y, Right = (int)br.X, Bottom = (int)br.Y };
        var choice = ConfirmWindow.Ask($"删除「{v.Item.Name}」？",
            $"{what}会移到回收站，需要时可以从回收站还原。\n「直接删除」不进回收站，删了就找不回来。", icon);
        bool done = choice switch
        {
            ConfirmWindow.Choice.Recycle => FileOps.Recycle(new[] { path }, Handle, ask: false),
            ConfirmWindow.Choice.Permanent => FileOps.DeletePermanently(new[] { path }, Handle),
            _ => false,
        };
        if (!done) return;
        if (IsFolder) ScheduleSync();
        else DropEntry(v);
    }

    /// <summary>Shortcut zones: the entry's file is already gone (deleted through the shell menu).</summary>
    private void DropEntry(ItemView v)
    {
        Zone.Items.Remove(v.Item);
        ShortcutStore.Release(v.Item.Path);
        ConfigStore.SaveSoon();
        FadeOutView(v);
    }

    /// <summary>
    /// Shortcut zones: the entries leave the zone, with an undo. Programs are untouched; a document
    /// or working shortcut that was moved in goes back to where it came from (the desktop, usually).
    /// A broken moved-in shortcut is discarded after the undo window instead of put back on the desktop.
    /// </summary>
    /// <summary>
    /// Programs just uninstalled (see <see cref="UninstallWatcher"/>): their icons leave this zone, with
    /// an undo. Only icons that point into the program's folders (or belong to its MSI product) and whose
    /// files are really gone; a program that left files behind keeps its icon.
    /// </summary>
    public void RemoveUninstalled(IReadOnlyList<UninstallWatcher.Program> programs)
    {
        if (IsFolder || !ConfigStore.Config.RemoveIconsOnUninstall || _dragging || _banding || _moving) return;
        var hits = new List<ItemView>();
        var names = new List<string>();
        foreach (var v in _views.ToList())
        {
            var path = v.Item.Path;
            if (!ZoneFiles.IsFilePath(path)) continue;
            bool lnk = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
            var target = lnk ? ShortcutStore.ResolveTarget(path) : path;
            var product = lnk ? ShortcutStore.MsiProductOf(path) : null;
            var owner = programs.FirstOrDefault(p =>
                (product != null && string.Equals(p.ProductCode, product, StringComparison.OrdinalIgnoreCase)) ||
                (target != null && p.Owns(target)));
            if (owner == null || !v.CheckMissing()) continue;
            hits.Add(v);
            if (!names.Contains(owner.Name)) names.Add(owner.Name);
        }
        if (hits.Count > 0) RemoveEntries(hits, uninstalled: names);
    }

    private void RemoveEntries(List<ItemView> group, bool cleanedMissing = false, List<string>? uninstalled = null)
    {
        var removed = group.Select(g =>
        {
            bool storedShortcut = ZoneFiles.IsStored(g.Item.Path) && ZoneFiles.IsShortcut(g.Item.Path);
            bool discardShortcut = storedShortcut && g.CheckMissing();
            return (g.Item, g.Item.Col, g.Item.Row, DiscardShortcut: discardShortcut);
        }).ToList();
        ClearSelection();
        foreach (var g in group)
        {
            Zone.Items.Remove(g.Item);
            FadeOutView(g);
        }
        var returned = new List<(ZoneItem Item, string Back)>();
        string? place = null;
        foreach (var r in removed.Where(r => ZoneFiles.IsStored(r.Item.Path) && !r.DiscardShortcut))
        {
            try
            {
                var where = ZoneFiles.ReturnPlace(r.Item);
                var back = ZoneFiles.MoveBack(r.Item);
                if (back == null) continue;
                returned.Add((r.Item, back));
                place = place == null || place == where ? where : "原处";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"无法把 {r.Item.Name} 放回去\n{ex.Message}", "小年桌面");
            }
        }
        ConfigStore.SaveSoon();
        bool undone = false;
        var text = uninstalled != null
            ? $"已卸载「{string.Join("」「", uninstalled.Take(2))}」{(uninstalled.Count > 2 ? " 等" : "")}，移除了 {group.Count} 个图标"
            : cleanedMissing
                ? $"已清理 {group.Count} 个失效图标"
                : returned.Count > 0 ? $"已移除 {group.Count} 项，文件已放回{place}" : $"已从分区移除 {group.Count} 项";
        ShowToast(text, () =>
        {
            undone = true;
            var back = returned.ToDictionary(r => r.Item, r => r.Back);
            foreach (var (item, c, r, _) in removed)
            {
                if (back.TryGetValue(item, out var file))
                {
                    try
                    {
                        item.Path = ZoneFiles.MoveIn(file);
                    }
                    catch
                    {
                        continue; // moved or deleted meanwhile: it stays where it is
                    }
                }
                (item.Col, item.Row) = (c, r);
                Zone.Items.Add(item);
                ShowNewView(item);
            }
            Layout(true);
            ConfigStore.SaveSoon();
        });
        var release = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        release.Tick += (_, _) =>
        {
            release.Stop();
            if (!undone)
            {
                foreach (var (item, _, _, discardShortcut) in removed)
                {
                    ShortcutStore.Release(item.Path);
                    if (discardShortcut) ZoneFiles.DiscardStoredShortcut(item);
                }
            }
        };
        release.Start();
    }

    private void FadeOutView(ItemView v)
    {
        _views.Remove(v);
        _selection.Remove(v);
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase() };
        anim.Completed += (_, _) =>
        {
            ItemsCanvas.Children.Remove(v);
            Layout(true);
        };
        var scale = (ScaleTransform)((TransformGroup)v.RenderTransform).Children[0];
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim.Clone());
        v.BeginAnimation(OpacityProperty, anim.Clone());
    }

    /// <summary>Takes an item out without deleting its private shortcut copy (it is moving zones).</summary>
    private void DetachItem(ItemView v)
    {
        _views.Remove(v);
        _selection.Remove(v);
        Zone.Items.Remove(v.Item);
        ItemsCanvas.Children.Remove(v);
        Layout(true);
    }

    // ───────────────────────── sorting ─────────────────────────

    public void Sort(SortMode mode)
    {
        SyncGrid();
        var before = Zone.Items.ToDictionary(i => i, i => (i.Col, i.Row));
        var zh = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), true);
        IEnumerable<ZoneItem> ordered = mode switch
        {
            SortMode.Type => Zone.Items.OrderBy(i => KindRank(i.Path))
                .ThenBy(i => Path.GetExtension(i.Path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Name, zh),
            SortMode.Usage => Zone.Items.OrderByDescending(i => Launcher.UseCount(i.Path)).ThenBy(i => i.Name, zh),
            SortMode.Modified => Zone.Items.OrderByDescending(i => Modified(i.Path)).ThenBy(i => i.Name, zh),
            SortMode.Size => Zone.Items.OrderBy(i => Directory.Exists(i.Path) ? 0 : 1)
                .ThenByDescending(i => Size(i.Path)).ThenBy(i => i.Name, zh),
            _ => Zone.Items.OrderBy(i => Directory.Exists(i.Path) ? 0 : 1).ThenBy(i => i.Name, zh),
        };
        int cols = Cols, n = 0;
        foreach (var it in ordered.ToList())
        {
            it.Col = n % cols;
            it.Row = n / cols;
            n++;
        }
        Layout(true);
        ConfigStore.SaveSoon();

        var label = mode switch
        {
            SortMode.Type => "按类型",
            SortMode.Usage => "按使用频率",
            SortMode.Modified => "按修改时间",
            SortMode.Size => "按大小",
            _ => "按名称",
        };
        ShowToast($"已{label}排序", () =>
        {
            foreach (var (item, pos) in before)
                (item.Col, item.Row) = pos;
            Layout(true);
            ConfigStore.SaveSoon();
        });
    }

    private static int KindRank(string path)
    {
        if (path.StartsWith(Launcher.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase)) return 0;
        if (ShellItems.IsVirtual(path) || Directory.Exists(path)) return 1;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".lnk" or ".exe" or ".url" or ".appref-ms") return 0;
        return 2;
    }

    private static DateTime Modified(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path); }
        catch { return DateTime.MinValue; }
    }

    private static long Size(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    // ───────────────────────── folder zone sync ─────────────────────────

    private void StartWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        if (!IsFolder || !Directory.Exists(Zone.FolderPath)) return;
        try
        {
            _watcher = new FileSystemWatcher(Zone.FolderPath!)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes,
            };
            _watcher.Created += (_, _) => Dispatcher.BeginInvoke(ScheduleSync);
            _watcher.Deleted += (_, _) => Dispatcher.BeginInvoke(ScheduleSync);
            _watcher.Changed += (_, _) => Dispatcher.BeginInvoke(ScheduleSync);
            _watcher.Renamed += (_, e) => Dispatcher.BeginInvoke(() => OnRenamed(e.OldFullPath, e.FullPath));
            _watcher.Error += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                StartWatching();
                ScheduleSync();
            });
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher = null;
        }
    }

    private void ScheduleSync()
    {
        _syncTimer.Stop();
        _syncTimer.Start();
    }

    private void OnRenamed(string oldPath, string newPath)
    {
        // keep the icon where it was, under its new name
        var item = Zone.Items.FirstOrDefault(i => string.Equals(i.Path, oldPath, StringComparison.OrdinalIgnoreCase));
        if (item != null && string.Equals(Path.GetDirectoryName(newPath), Zone.FolderPath?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            item.Path = newPath;
            item.Name = DisplayName(newPath);
            IconLoader.Forget(oldPath);
            _views.FirstOrDefault(v => v.Item == item)?.Refresh();
            ConfigStore.SaveSoon();
        }
        ScheduleSync();
    }

    /// <summary>Makes Zone.Items match the folder. <paramref name="initial"/>: before any view exists.</summary>
    public void SyncFolder(bool initial)
    {
        if (!IsFolder) return;
        var dir = Zone.FolderPath!;
        _folderMissing = !Directory.Exists(dir);
        if (_folderMissing)
        {
            UpdateEmptyHint();
            return;
        }

        var entries = ListFolder(dir);
        var present = new HashSet<string>(entries, StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        foreach (var v in _views.Where(v => !present.Contains(v.Item.Path)).ToList())
        {
            Zone.Items.Remove(v.Item);
            FadeOutView(v);
            changed = true;
        }
        changed |= Zone.Items.RemoveAll(i => !present.Contains(i.Path)) > 0;

        var known = new HashSet<string>(Zone.Items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var path in entries)
        {
            if (known.Contains(path)) continue;
            var item = new ZoneItem { Name = DisplayName(path), Path = path, Col = -1, Row = -1 };
            PlaceAt(item, _pendingPlacement.Remove(path, out var pt) ? pt : null);
            Zone.Items.Add(item);
            if (!initial)
            {
                ShowNewView(item);
                // entries elsewhere that point at this file had nothing to show while it was missing
                foreach (var z in AppHost.Zones.Where(z => z != this)) z.RefreshBlankIcons(path);
            }
            changed = true;
        }

        if (changed)
        {
            if (!initial) Layout(true);
            ConfigStore.SaveSoon();
        }
        UpdateEmptyHint();
    }

    private static List<string> ListFolder(string dir)
    {
        var list = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var name = Path.GetFileName(path);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~$")) continue;
                try
                {
                    if ((File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                }
                catch
                {
                    continue;
                }
                list.Add(path);
                if (list.Count >= MaxFolderItems) break;
            }
        }
        catch
        {
            // unreadable folder: show what we have
        }
        return list;
    }

    private static string DisplayName(string path)
    {
        if (Directory.Exists(path)) return Path.GetFileName(path.TrimEnd('\\'));
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".lnk" or ".url" ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
    }

    /// <summary>Points this zone at another folder (from the appearance panel).</summary>
    public void SetFolder(string? folder)
    {
        foreach (var v in _views.ToList()) ItemsCanvas.Children.Remove(v);
        _views.Clear();
        _selection.Clear();
        var old = IsFolder ? new List<ZoneItem>() : Zone.Items.ToList();
        Zone.Items.Clear();
        ZoneFiles.PutBackAll(old);
        foreach (var it in old) ShortcutStore.Release(it.Path);
        Zone.FolderPath = folder;
        if (folder == null) Zone.AutoTidyExtensions.Clear();
        SyncFolder(initial: true);
        foreach (var it in Zone.Items) AddView(it);
        StartWatching();
        ApplyAppearance();
        OnEditModeChanged();
        Layout(false);
        ConfigStore.SaveSoon();
    }

    // ───────────────────────── item mouse handling ─────────────────────────
    // locked: double-click opens, dragging hands the file to other apps (OLE)
    // edit mode: dragging rearranges, or moves the item to another zone

    private void Item_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var v = (ItemView)sender;
        e.Handled = true;
        ClaimSelection();
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _pressWasSelected = false;
        if (ctrl)
        {
            Select(v, !v.IsSelected); // Ctrl+click adds or takes away one icon
            if (!v.IsSelected) return;
        }
        else if (!v.IsSelected)
        {
            ClearSelection();
            Select(v, true);
        }
        else
        {
            _pressWasSelected = true;
        }

        if (Editing)
        {
            if (ctrl) return;
            _dragView = v;
            _dragStart = e.GetPosition(ItemsCanvas);
            _dragOrigin = v.CurrentPosition();
            _dragging = false;
            v.CaptureMouse();
            return;
        }
        v.Press(true);
        _pressView = v;
        _pressPoint = e.GetPosition(this);
        _pressInView = e.GetPosition(v);
        if (!ctrl && !ConfigStore.Config.SingleClickLaunch && e.ClickCount == 2)
        {
            _pressView = null;
            Launcher.Launch(v.Item.Path);
        }
    }

    private void Item_MouseMove(object sender, MouseEventArgs e)
    {
        if (!Editing)
        {
            if (_pressView == null || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - _pressPoint;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
                Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
            var v = _pressView;
            _pressView = null;
            DragOut(v);
            return;
        }

        if (_dragView == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(ItemsCanvas);
        var delta = p - _dragStart;
        if (!_dragging)
        {
            if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
            _dragging = true;
            Panel.SetZIndex(_dragView, 100);
            _dragView.Lift(true);
        }
        _dragView.MoveTo(_dragOrigin.X + delta.X, _dragOrigin.Y + delta.Y, false);
    }

    /// <summary>Drag the real file to WeChat, a browser, Explorer…</summary>
    private void DragOut(ItemView v)
    {
        v.Press(false);
        // dragging one of several selected icons takes them all; the grabbed one leads
        var group = v.IsSelected && _selection.Count > 1 ? SelectedInOrder() : new List<ItemView> { v };
        group.Remove(v);
        group.Insert(0, v);

        var files = new List<string>();
        var handed = new Dictionary<ItemView, string>();
        foreach (var g in group)
        {
            var path = g.Item.Path;
            if (path.StartsWith(Launcher.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase) ||
                !(File.Exists(path) || Directory.Exists(path))) continue;
            // our private copies are named by GUID; hand out a copy with the real name instead
            var file = IsFolder ? path : ShortcutStore.FriendlyCopy(path, g.Item.Name);
            files.Add(file);
            handed[g] = file;
        }
        // A folder zone's files, documents and shortcuts moved into a shortcut zone, and the zone's own
        // shortcut copies all belong to the zone: dropped on the desktop or a folder they move out and
        // leave the zone (even to another drive), like dropping them in. Programs and folders pinned in a
        // shortcut zone are the user's own files elsewhere: those are only ever copied or linked.
        // Ctrl still copies; apps such as WeChat copy anyway.
        bool ownsFiles = IsFolder || group.All(g =>
            ZoneFiles.IsStored(g.Item.Path) || ShortcutStore.IsPrivate(g.Item.Path));
        int allowed = files.Count == 0 ? ShellDrag.Copy
            : ownsFiles ? ShellDrag.Copy | ShellDrag.Move | ShellDrag.Link
            : ShellDrag.Copy | ShellDrag.Link;

        // a floating copy follows the cursor, so the icon leaves the zone smoothly;
        // the icons themselves stay faintly in their cells until the drop decides where they go
        var ghost = DragGhost.Start(v, _pressInView, group.Count);
        foreach (var g in group)
        {
            g.BeginAnimation(OpacityProperty, null);
            g.Opacity = 0.3;
        }
        _outgoing = (this, v, group);
        int effect = ShellDrag.None;
        try
        {
            effect = ShellDrag.Run(files, allowed, preferMove: ownsFiles && files.Count > 0,
                feedback: () =>
                {
                    ghost.Follow();
                    if (!_overOwnZone) return true;
                    Mouse.SetCursor(Cursors.Arrow); // a move inside our zones, not a "+ copy"
                    return false;
                },
                released: ghost.Release); // let go: the image leaves at once, whatever the target still does
        }
        catch
        {
            // the drop target failed; nothing to clean up
        }
        finally
        {
            _outgoing = null;
            _overOwnZone = false;
            ghost.Close();
        }

        // Explorer moves in the background now: a file it is moving may still be here for a moment
        bool moving = ownsFiles && (effect & ShellDrag.Move) != 0;
        var pending = new List<ItemView>();
        foreach (var g in group)
        {
            bool gone = ownsFiles && handed.TryGetValue(g, out var f) && !File.Exists(f) && !Directory.Exists(f);
            if (gone)
                Departed(g);
            else if (moving)
            {
                g.Opacity = 0;
                pending.Add(g);
            }
            else
                g.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        }
        if (pending.Count > 0) AwaitMoveOut(pending, handed);
        Panel.SetZIndex(v, 0);
        _dragView = null;
        _dragging = false;
        if (_views.Contains(v)) Layout(true);
        if (IsFolder) ScheduleSync();
    }

    /// <summary>The file of a dragged icon has left: the folder zone's sync drops it; a shortcut zone forgets the entry.</summary>
    private void Departed(ItemView g)
    {
        if (IsFolder)
        {
            g.Opacity = 0; // hidden until the sync removes it
            ScheduleSync();
        }
        else
        {
            Forget(g.Item); // a document or shortcut dragged out of a shortcut zone: its entry goes with it
            ShortcutStore.Release(g.Item.Path);
        }
    }

    /// <summary>Waits (up to 15 s) for a background move to take the files; if it never does, the icons come back.</summary>
    private void AwaitMoveOut(List<ItemView> pending, Dictionary<ItemView, string> handed)
    {
        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            foreach (var g in pending.ToList())
            {
                var f = handed.GetValueOrDefault(g, g.Item.Path);
                if (File.Exists(f) || Directory.Exists(f)) continue;
                pending.Remove(g);
                Departed(g);
            }
            if (pending.Count > 0 && DateTime.UtcNow - started < TimeSpan.FromSeconds(15)) return;
            timer.Stop();
            foreach (var g in pending.Where(_views.Contains))
                g.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        };
        timer.Start();
    }

    private static bool _overOwnZone;

    /// <summary>
    /// Puts an item on the cell it was dropped on. If another item sits there, the items in between
    /// slide over to the nearest free cell, like a phone home screen: moved further along, the ones it
    /// passes slide forward into the gap it left; otherwise the occupant and those after it move back.
    /// </summary>
    private void MoveItemTo(ZoneItem item, int col, int row)
    {
        SyncGrid();
        int cols = Cols;
        var cells = new Dictionary<(int, int), ZoneItem>();
        foreach (var i in Zone.Items)
            if (i != item) cells.TryAdd((i.Col, i.Row), i);
        int target = row * cols + col;
        (int, int) At(int n) => (n % cols, n / cols);
        bool ours = Zone.Items.Contains(item) && item.Col >= 0 && item.Col < cols && item.Row >= 0;
        int from = ours ? item.Row * cols + item.Col : -1;

        if (ours && from < target && cells.ContainsKey(At(target)))
        {
            // nearest free cell before the target (its own old cell at the latest); slide those after it forward
            int gap = target - 1;
            while (gap > from && cells.ContainsKey(At(gap))) gap--;
            for (int n = gap + 1; n <= target; n++)
                (cells[At(n)].Col, cells[At(n)].Row) = At(n - 1);
            (item.Col, item.Row) = At(target);
            Layout(true);
            ConfigStore.SaveSoon();
            return;
        }

        ZoneItem? moving = item;
        int idx = target;
        while (moving != null)
        {
            var cell = At(idx);
            cells.TryGetValue(cell, out var occupant);
            (moving.Col, moving.Row) = cell;
            cells[cell] = moving;
            moving = occupant;
            idx++;
        }
        Layout(true);
        ConfigStore.SaveSoon();
    }

    private void Item_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var v = (ItemView)sender;
        e.Handled = true;
        if (!Editing)
        {
            v.Press(false);
            var wasPress = _pressView == v;
            _pressView = null;
            if (wasPress) NarrowSelection(v);
            if (wasPress && ConfigStore.Config.SingleClickLaunch && v.IsMouseOver &&
                (Keyboard.Modifiers & ModifierKeys.Control) == 0)
                Launcher.Launch(v.Item.Path);
            return;
        }

        v.ReleaseMouseCapture();
        var wasDragging = _dragging;
        _dragView = null;
        _dragging = false;
        if (!wasDragging)
        {
            NarrowSelection(v);
            return;
        }

        v.Lift(false);
        Panel.SetZIndex(v, 0);

        Win32.GetCursorPos(out var cur);
        var screen = new Point(cur.X, cur.Y);
        var target = AppHost.ZoneAt(screen, except: this);
        if (target != null)
        {
            var item = v.Item;
            if (!IsFolder && !target.IsFolder) DetachItem(v);
            if (!target.ReceiveFromZone(this, item, target.ItemsCanvas.PointFromScreen(screen)) && _views.Contains(v))
                Layout(true); // snap back
            return;
        }

        var center = v.CurrentPosition() + new Vector(ItemView.CellW / 2, ItemView.CellH / 2);
        var (col, row) = CellFromPoint(center);
        MoveItemTo(v.Item, col, row);
    }

    // ───────────────────────── selection ─────────────────────────

    private void Select(ItemView v, bool on)
    {
        v.SetSelected(on);
        if (on) _selection.Add(v);
        else _selection.Remove(v);
    }

    public void ClearSelection()
    {
        foreach (var v in _selection) v.SetSelected(false);
        _selection.Clear();
    }

    /// <summary>One selection at a time across zones; keys (Delete, Ctrl+A…) come to this zone.</summary>
    private void ClaimSelection()
    {
        foreach (var z in AppHost.Zones)
            if (z != this) z.ClearSelection();
        Focus();
    }

    /// <summary>A plain click on one of several selected icons leaves just that one selected.</summary>
    private void NarrowSelection(ItemView v)
    {
        if (!_pressWasSelected || (Keyboard.Modifiers & ModifierKeys.Control) != 0) return;
        _pressWasSelected = false;
        ClearSelection();
        Select(v, true);
    }

    private List<ItemView> SelectedInOrder() =>
        _selection.Where(_views.Contains).OrderBy(v => v.Item.Row).ThenBy(v => v.Item.Col).ToList();

    private static ItemView? ItemOf(DependencyObject? d)
    {
        for (; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ItemView v) return v;
        return null;
    }

    private void Band_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemOf(e.OriginalSource as DependencyObject) != null) return;
        e.Handled = true;
        ClaimSelection();
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) ClearSelection();
        _bandBase = new HashSet<ItemView>(_selection);
        _bandStart = e.GetPosition(ItemsCanvas);
        _banding = true;
        Scroller.CaptureMouse();
    }

    private void Band_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_banding) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndBand();
            return;
        }
        // keep going past the bottom or top edge of a zone that scrolls
        var inView = e.GetPosition(Scroller);
        if (inView.Y > Scroller.ActualHeight) Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + 10);
        else if (inView.Y < 0) Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset - 10);

        var r = new Rect(_bandStart, e.GetPosition(ItemsCanvas));
        if (_band == null)
        {
            if (r.Width < 4 && r.Height < 4) return;
            _band = new System.Windows.Shapes.Rectangle
            {
                Fill = Theme.Brush(Theme.Accent, 0.12),
                Stroke = Theme.Brush(Theme.Accent, 0.7),
                StrokeThickness = 1,
                RadiusX = 3,
                RadiusY = 3,
                IsHitTestVisible = false,
            };
            Panel.SetZIndex(_band, 200);
            ItemsCanvas.Children.Add(_band);
        }
        Canvas.SetLeft(_band, r.X);
        Canvas.SetTop(_band, r.Y);
        _band.Width = r.Width;
        _band.Height = r.Height;

        foreach (var v in _views)
        {
            var cell = new Rect(v.CurrentPosition(), new Size(ItemView.CellW, ItemView.CellH));
            cell.Inflate(-12, -8); // touching the icon or its name, not just the empty cell margin
            Select(v, _bandBase!.Contains(v) || r.IntersectsWith(cell));
        }
    }

    private void EndBand()
    {
        if (!_banding) return;
        _banding = false;
        if (Scroller.IsMouseCaptured) Scroller.ReleaseMouseCapture();
        if (_band != null)
        {
            ItemsCanvas.Children.Remove(_band);
            _band = null;
        }
        _bandBase = null;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (TitleEditor.IsKeyboardFocusWithin) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (e.Key == Key.A && ctrl)
        {
            foreach (var v in _views) Select(v, true);
        }
        else if (e.Key == Key.Escape)
        {
            ClearSelection();
        }
        else if (_selection.Count == 0)
        {
            return;
        }
        else if (e.Key == Key.Delete)
        {
            DeleteSelection();
        }
        else if (e.Key == Key.Enter)
        {
            foreach (var v in SelectedInOrder()) Launcher.Launch(v.Item.Path);
        }
        else if (e.Key == Key.C && ctrl)
        {
            CopySelection();
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    /// <summary>Ctrl+C: the files, ready to paste in Explorer or a chat.</summary>
    private void CopySelection()
    {
        var files = new System.Collections.Specialized.StringCollection();
        foreach (var v in SelectedInOrder())
        {
            var p = v.Item.Path;
            if (File.Exists(p) || Directory.Exists(p))
                files.Add(IsFolder ? p : ShortcutStore.FriendlyCopy(p, v.Item.Name));
        }
        if (files.Count == 0) return;
        try
        {
            Clipboard.SetFileDropList(files);
            ShowToast($"已复制 {files.Count} 项", null);
        }
        catch
        {
            // the clipboard is busy; try again
        }
    }

    /// <summary>
    /// Folder zone: the files go to the recycle bin (Explorer's own delete).
    /// Shortcut zone: the entries leave the zone, with an undo; the programs themselves are untouched.
    /// </summary>
    private void DeleteSelection()
    {
        var group = SelectedInOrder();
        if (group.Count == 0) return;
        if (IsFolder)
        {
            FileOps.Recycle(group.Select(g => g.Item.Path), Handle);
            ScheduleSync();
            return;
        }
        RemoveEntries(group);
    }

    private void ShowSelectionMenu()
    {
        var group = SelectedInOrder();
        var paths = group.Select(g => g.Item.Path).ToList();
        var count = $"（{group.Count} 项）";
        // a folder zone's files share one folder: Explorer's own menu (复制、剪切、删除、压缩、发送到…)
        if (IsFolder && ShellContextMenu.Show(this, paths, Array.Empty<ShellContextMenu.Extra>()))
        {
            ScheduleSync();
            return;
        }
        var menu = new ContextMenu();
        menu.Items.Add(Menu("打开" + count, () =>
        {
            foreach (var p in paths) Launcher.Launch(p);
        }));
        if (paths.Any(p => File.Exists(p) || Directory.Exists(p)))
            menu.Items.Add(Menu("复制" + count, CopySelection));
        menu.Items.Add(new Separator());
        menu.Items.Add(Menu((IsFolder ? "删除" : "从分区移除") + count, DeleteSelection));
        menu.PlacementTarget = this;
        menu.IsOpen = true;
    }

    /// <summary>Several of our icons dropped on a zone: moved together, in their order, from the drop cell on.</summary>
    private void DropGroup(ZoneWindow src, List<ItemView> group, Point center)
    {
        var (col, row) = CellFromPoint(center);
        if (src == this)
        {
            foreach (var g in group)
            {
                g.BeginAnimation(OpacityProperty, null);
                g.Opacity = 1;
            }
            MoveItemsTo(group.Select(g => g.Item).ToList(), col, row);
            return;
        }
        if (IsFolder && !src.IsFolder)
        {
            // documents that live in the shortcut zone move into this folder; shortcuts can't
            var stored = group.Where(g => ZoneFiles.IsStored(g.Item.Path) && File.Exists(g.Item.Path)).ToList();
            if (stored.Count > 0)
            {
                _pendingPlacement[Path.Combine(Zone.FolderPath!, Path.GetFileName(stored[0].Item.Path))] = center;
                FileOps.Transfer(stored.Select(g => g.Item.Path), Zone.FolderPath!, move: true, Handle);
                foreach (var g in stored.Where(g => !File.Exists(g.Item.Path))) src.Forget(g.Item);
                SyncFolder(false);
            }
            if (stored.Count < group.Count) ShowToast("快捷方式不能放进文件夹分区", null);
            return;
        }
        if (IsFolder)
        {
            // folder → folder: one Explorer move for all of them
            var paths = group.Select(g => g.Item.Path).ToList();
            _pendingPlacement[Path.Combine(Zone.FolderPath!, Path.GetFileName(paths[0].TrimEnd('\\')))] = center;
            FileOps.Transfer(paths, Zone.FolderPath!, move: true, Handle);
            SyncFolder(false);
            src.SyncFolder(false);
            return;
        }
        if (src.IsFolder)
        {
            // from a folder zone: programs and folders are pinned, allowed documents move in
            if (AcceptFiles(group.Select(g => g.Item.Path).ToList(), center) > 0) src.ScheduleSync();
            return;
        }
        var items = new List<ZoneItem>();
        foreach (var g in group)
        {
            src.DetachItem(g);
            g.Item.Col = g.Item.Row = -1;
            PlaceAt(g.Item, null);
            Zone.Items.Add(g.Item);
            ShowNewView(g.Item);
            items.Add(g.Item);
        }
        if (Zone.Collapsed) ToggleCollapse();
        MoveItemsTo(items, col, row);
    }

    /// <summary>Puts several items on consecutive cells from (col, row); whoever sat there moves along after them.</summary>
    private void MoveItemsTo(List<ZoneItem> items, int col, int row)
    {
        if (items.Count == 1)
        {
            MoveItemTo(items[0], col, row);
            return;
        }
        SyncGrid();
        int cols = Cols;
        var moving = items.ToHashSet();
        var cells = new Dictionary<(int, int), ZoneItem>();
        foreach (var i in Zone.Items)
            if (!moving.Contains(i)) cells.TryAdd((i.Col, i.Row), i);
        (int, int) At(int n) => (n % cols, n / cols);
        var queue = new Queue<ZoneItem>(items);
        for (int idx = row * cols + col; queue.Count > 0; idx++)
        {
            var cell = At(idx);
            if (cells.TryGetValue(cell, out var occupant)) queue.Enqueue(occupant);
            var it = queue.Dequeue();
            (it.Col, it.Row) = cell;
            cells[cell] = it;
        }
        Layout(true);
        ConfigStore.SaveSoon();
    }

    // ───────────────────────── header: move, rename, collapse ─────────────────────────

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && (IsInside(d, DoneButton) || IsInside(d, LockButton))) return;
        if (TitleEditor.Visibility == Visibility.Visible) return;

        if (e.ClickCount == 2)
        {
            _moving = false;
            Header.ReleaseMouseCapture();
            if (Editing) BeginRename();
            else ToggleCollapse();
            return;
        }
        if (Zone.Locked) return;
        _moving = true;
        Win32.GetCursorPos(out var cur);
        _moveCursor = cur;
        _moveRect = ScreenRect;
        Header.CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_moving) return;
        // physical pixels throughout: WPF's Left/Top jump when a window crosses to a monitor with other scaling
        Win32.GetCursorPos(out var cur);
        int x = _moveRect.Left + cur.X - _moveCursor.X;
        int y = _moveRect.Top + cur.Y - _moveCursor.Y;
        var size = ScreenRect; // the size changes when the zone crosses to a monitor with other scaling
        var (sx, sy) = Snap(x, y, size.Width, size.Height, cur);
        MoveToScreen(sx, sy);
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_moving) return;
        _moving = false;
        Header.ReleaseMouseCapture();
        RememberPosition();
    }

    /// <summary>Magnetic edges: the work area of the monitor under the cursor, and the other zones on it.</summary>
    private (int, int) Snap(int left, int top, int w, int h, Win32.POINT cursor)
    {
        var all = Monitors.All();
        var mon = Monitors.At(cursor.X, cursor.Y, all) ?? Monitors.For(new Win32.RECT { Left = left, Top = top, Right = left + w, Bottom = top + h }, all);
        double threshold = 10 * mon.Scale;
        int gap = (int)Math.Round(12 * mon.Scale);
        var wa = mon.Work;

        var xs = new List<double> { wa.Left + gap, wa.Right - gap - w };
        var ys = new List<double> { wa.Top + gap, wa.Bottom - gap - h };
        foreach (var o in AppHost.Zones.Where(z => z != this && z.IsVisible && z.Handle != IntPtr.Zero))
        {
            var r = o.ScreenRect;
            xs.AddRange(new double[] { r.Left, r.Right + gap, r.Right - w, r.Left - gap - w });
            ys.AddRange(new double[] { r.Top, r.Bottom + gap, r.Bottom - h, r.Top - gap - h });
        }
        return ((int)Nearest(left, xs, threshold), (int)Nearest(top, ys, threshold));
    }

    private static double Nearest(double v, IEnumerable<double> candidates, double threshold)
    {
        double best = v, bestD = threshold;
        foreach (var c in candidates)
        {
            var d = Math.Abs(c - v);
            if (d < bestD)
            {
                bestD = d;
                best = c;
            }
        }
        return best;
    }

    // ───────────────────────── position on screen (physical pixels) ─────────────────────────

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    internal Win32.RECT ScreenRect
    {
        get
        {
            Win32.GetWindowRect(Handle, out var r);
            return r;
        }
    }

    private void MoveToScreen(int x, int y) =>
        Win32.SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);

    /// <summary>Stores where the user put the zone. Not called for a zone parked on another screen.</summary>
    private void RememberPosition()
    {
        var r = ScreenRect;
        Zone.ScreenX = r.Left;
        Zone.ScreenY = r.Top;
        Zone.Left = Left;
        Zone.Top = Top;
        _displaced = false;
        ConfigStore.SaveSoon();
    }

    /// <summary>
    /// Puts the zone where it was saved. If that monitor is gone (laptop undocked), parks it on the
    /// primary screen without saving, so it goes back once the monitor returns.
    /// </summary>
    public void PlaceOnScreen(int parkIndex = 0)
    {
        if (Handle == IntPtr.Zero || _moving) return;
        if (Zone.ScreenX is not int x || Zone.ScreenY is not int y)
        {
            // v1 config or a new zone: WPF placed it from Left/Top; keep that and remember it in pixels
            Dispatcher.BeginInvoke(RememberPosition, DispatcherPriority.Background);
            return;
        }
        var all = Monitors.All();
        var r = ScreenRect;
        // visible enough: the title bar's middle is on some monitor
        bool onScreen = Monitors.At(x + r.Width / 2, y + 12, all) != null;
        if (onScreen)
        {
            _displaced = false;
            MoveToScreen(x, y);
            // a move onto a monitor with other scaling resizes the window; place it again afterwards
            Dispatcher.BeginInvoke(() => MoveToScreen(x, y), DispatcherPriority.Background);
            return;
        }
        _displaced = true;
        var p = Monitors.Primary(all);
        int step = (int)(36 * p.Scale);
        // centre of the primary screen, cascading: clear of the default zones along the right edge
        int px = Math.Min(p.Work.Right - r.Width, p.Work.Left + (p.Work.Width - r.Width) / 2 + parkIndex * step);
        int py = Math.Min(p.Work.Bottom - r.Height, p.Work.Top + (p.Work.Height - r.Height) / 3 + parkIndex * step);
        MoveToScreen(px, py);
        Dispatcher.BeginInvoke(() => MoveToScreen(px, py), DispatcherPriority.Background);
    }

    public bool IsDisplaced => _displaced;

    // ───────────────────────── lock, corner resize ─────────────────────────

    private void ToggleLocked()
    {
        Zone.Locked = !Zone.Locked;
        ConfigStore.SaveSoon();
        UpdateLockButton();
        ShowToast(Zone.Locked ? "已锁定：不能拖动和缩放" : "已解锁：拖标题栏移动，拖四个角缩放", null);
    }

    /// <summary>Lock glyph (always shown when locked, on hover otherwise) and the corner handles.</summary>
    private void UpdateLockButton()
    {
        LockGlyph.Text = Zone.Locked ? "\uE72E" : "\uE785"; // lock / unlock
        LockGlyph.Foreground = Theme.Brush(Theme.Text);
        LockButton.ToolTip = Zone.Locked ? "已锁定，点一下解锁" : "锁定位置和大小";
        bool editing = Editing;
        LockButton.Visibility = editing ? Visibility.Collapsed : Visibility.Visible; // "完成" sits there in edit mode
        FadeTo(LockButton, Zone.Locked ? 0.55 : _headerHover ? 0.7 : 0, 150);
        var corners = !Zone.Locked && !Zone.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in new[] { CornerTL, CornerTR, CornerBL, CornerBR }) t.Visibility = corners;
    }

    private void Corner_DragStarted(object sender, DragStartedEventArgs e)
    {
        Win32.GetCursorPos(out _resizeCursor);
        _resizeRect = ScreenRect;
    }

    /// <summary>Resizes from any corner, in physical pixels so it behaves on every monitor.</summary>
    private void Corner_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var tag = (string)((FrameworkElement)sender).Tag;
        Win32.GetCursorPos(out var cur);
        int dx = cur.X - _resizeCursor.X, dy = cur.Y - _resizeCursor.Y;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int minW = (int)Math.Ceiling(MinW * scale), minH = (int)Math.Ceiling(MinH * scale);
        int l = _resizeRect.Left, t = _resizeRect.Top, r = _resizeRect.Right, b = _resizeRect.Bottom;
        if (tag[1] == 'L') l = Math.Min(l + dx, r - minW);
        else r = Math.Max(r + dx, l + minW);
        if (tag[0] == 'T') t = Math.Min(t + dy, b - minH);
        else b = Math.Max(b + dy, t + minH);
        Win32.SetWindowPos(Handle, IntPtr.Zero, l, t, r - l, b - t, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        Width = (r - l) / scale; // keep WPF's own size in step, or it would undo ours at the next layout
        Height = (b - t) / scale;
    }

    private void Corner_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        Zone.Width = Width;
        Zone.Height = Height;
        RememberPosition();
    }

    public void ToggleCollapse()
    {
        Zone.Collapsed = !Zone.Collapsed;
        var to = Zone.Collapsed ? HeaderHeight : Math.Max(MinH, Zone.Height);
        var anim = new DoubleAnimation(ActualHeight, to, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        anim.Completed += (_, _) => Height = to;
        BeginAnimation(HeightProperty, anim);
        ApplyAppearance();
        OnEditModeChanged();
        UpdateLockButton();
        ConfigStore.SaveSoon();
    }

    public void BeginRename()
    {
        TitleEditor.Text = Zone.Name;
        TitleEditor.Visibility = Visibility.Visible;
        TitleRow.Visibility = Visibility.Hidden;
        Activate();
        TitleEditor.Focus();
        TitleEditor.SelectAll();
    }

    private void EndRename(bool commit)
    {
        if (TitleEditor.Visibility != Visibility.Visible) return;
        TitleEditor.Visibility = Visibility.Collapsed;
        TitleRow.Visibility = Visibility.Visible;
        var name = TitleEditor.Text.Trim();
        if (commit && name.Length > 0 && name != Zone.Name)
        {
            Zone.Name = name;
            TitleText.Text = name;
            ConfigStore.SaveSoon();
        }
    }

    // ───────────────────────── drag & drop from Explorer / other zones ─────────────────────────

    private static bool CtrlHeld(DragEventArgs e) => (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
    private static bool ShiftHeld(DragEventArgs e) => (e.KeyStates & DragDropKeyStates.ShiftKey) != 0;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_outgoing is { } o)
        {
            _overOwnZone = true;
            var a = e.AllowedEffects;
            e.Effects = (a & DragDropEffects.Move) != 0 ? DragDropEffects.Move
                : (a & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.Link;
            if (o.Zone != this && DropHint.Opacity < 1) FadeTo(DropHint, 1, 120);
            e.Handled = true;
            return;
        }
        _overOwnZone = false;
        if (!IsFolder && !e.Data.GetDataPresent(DataFormats.FileDrop) && ShellItems.FromDrag(e.Data).Count > 0)
        {
            // 此电脑、回收站… come without file paths
            e.Effects = DragDropEffects.Link;
            if (DropHint.Opacity < 1) FadeTo(DropHint, 1, 120);
            e.Handled = true;
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (IsFolder)
        {
            if (_folderMissing)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            e.Effects = DecideMove(e, files) ? DragDropEffects.Move : DragDropEffects.Copy;
        }
        else
        {
            // shortcut zone: programs are linked (the original stays where it is), allowed documents
            // move in, other documents are refused
            var kinds = files.Select(ZoneFiles.Classify).ToList();
            if (kinds.All(k => k == ZoneFiles.Kind.Refused))
            {
                e.Effects = DragDropEffects.None;
                if (!_refuseHintShown)
                {
                    _refuseHintShown = true;
                    ShowToast(RefusalText(files), null);
                }
            }
            else if (kinds.Contains(ZoneFiles.Kind.MoveIn) && (e.AllowedEffects & DragDropEffects.Move) != 0)
                e.Effects = DragDropEffects.Move;
            else
                e.Effects = (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.Copy;
        }
        if (e.Effects != DragDropEffects.None && DropHint.Opacity < 1) FadeTo(DropHint, 1, 120);
        e.Handled = true;
    }

    /// <summary>
    /// Explorer rules (Shift = move, Ctrl = copy, otherwise move on the same drive), except that files
    /// from the desktop are always moved: dropping them here means "put this away", wherever the folder is.
    /// </summary>
    private bool DecideMove(DragEventArgs e, string[] files)
    {
        bool canMove = (e.AllowedEffects & DragDropEffects.Move) != 0;
        bool canCopy = (e.AllowedEffects & DragDropEffects.Copy) != 0;
        if (!canCopy) return canMove;
        if (!canMove) return false;
        if (files.All(IsInOwnFolder) || ShiftHeld(e)) return true;
        if (CtrlHeld(e)) return false;
        return files.All(IsOnDesktop) || FileOps.DefaultIsMove(files[0], Zone.FolderPath!);
    }

    private static bool IsOnDesktop(string path)
    {
        var dir = Path.GetDirectoryName(path.TrimEnd('\\')) ?? "";
        return AutoTidy.SamePath(dir, AutoTidy.DesktopDir) ||
               AutoTidy.SamePath(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
    }

    private bool IsInOwnFolder(string path) =>
        IsFolder && AutoTidy.SamePath(Path.GetDirectoryName(path) ?? "", Zone.FolderPath!);

    private void OnDrop(object sender, DragEventArgs e)
    {
        FadeTo(DropHint, 0, 150);
        e.Handled = true;
        if (_outgoing is { } o)
        {
            e.Effects = DragDropEffects.None; // handled here; the source must not move anything itself
            // our own icon: move it, never import a second copy
            var src = o.Zone;
            var off = src._pressInView;
            var center = e.GetPosition(ItemsCanvas) - (Vector)off + new Vector(ItemView.CellW / 2, ItemView.CellH / 2);
            if (o.Group.Count > 1)
            {
                DropGroup(src, o.Group, center);
                return;
            }
            var item = o.View.Item;
            if (src == this)
            {
                // start from where it was dropped, then settle into its cell
                var p = e.GetPosition(ItemsCanvas);
                o.View.MoveTo(p.X - off.X, p.Y - off.Y, false);
                o.View.BeginAnimation(OpacityProperty, null);
                o.View.Opacity = 1;
                var (col, row) = CellFromPoint(center);
                MoveItemTo(item, col, row);
                return;
            }
            if (!IsFolder && !src.IsFolder) src.DetachItem(o.View);
            ReceiveFromZone(src, item, center);
            return;
        }
        var at = e.GetPosition(ItemsCanvas);
        if (!IsFolder)
        {
            var shellItems = ShellItems.FromDrag(e.Data);
            Point? first = at;
            foreach (var (name, path) in shellItems)
            {
                AddItem(name, path, first);
                first = null; // the rest go to the next free cells
            }
            if (shellItems.Count > 0 && !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        if (IsFolder)
        {
            if (!_folderMissing) DropIntoFolder(files, at, DecideMove(e, files));
            return;
        }

        // tell the source what happened: the moved documents are gone from it, programs were only linked
        var kinds = files.Select(ZoneFiles.Classify).ToList();
        AcceptFiles(files, at);
        e.Effects = kinds.Contains(ZoneFiles.Kind.MoveIn) ? DragDropEffects.Move
            : kinds.Contains(ZoneFiles.Kind.Entry) ? DragDropEffects.Link : DragDropEffects.None;
    }

    private void DropIntoFolder(string[] files, Point at, bool move)
    {
        // already in this folder: the user is just placing the icon
        var own = files.Where(IsInOwnFolder).ToList();
        if (own.Count == 1)
        {
            var item = Zone.Items.FirstOrDefault(i => string.Equals(i.Path, own[0], StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                var (c, r) = CellFromPoint(at);
                MoveItemTo(item, c, r);
            }
        }

        var incoming = files.Where(f => !IsInOwnFolder(f)).ToList();
        if (incoming.Count == 0) return;
        _pendingPlacement[Path.Combine(Zone.FolderPath!, Path.GetFileName(incoming[0].TrimEnd('\\')))] = at;
        FileOps.Transfer(incoming, Zone.FolderPath!, move, Handle);
        SyncFolder(false);
        foreach (var z in AppHost.Zones.Where(z => z != this && z.IsFolder)) z.ScheduleSync();
    }

    // ───────────────────────── menus ─────────────────────────

    private void ShowItemMenu(ItemView v)
    {
        var path = v.Item.Path;
        var extras = new List<ShellContextMenu.Extra>();
        if (IsFolder)
        {
            extras.Add(new("重命名…", () => RenameFile(v)));
        }
        else
        {
            extras.Add(new("修改显示名称…", () => RenameEntry(v)));
            bool returnable = ZoneFiles.IsStored(path) && !(ZoneFiles.IsShortcut(path) && v.CheckMissing());
            extras.Add(new(returnable ? $"从分区移除（放回{ZoneFiles.ReturnPlace(v.Item)}）" : "从分区移除",
                () => RemoveItem(v)));
        }

        // the real Explorer menu: 打开方式、发送到、WinRAR、属性…
        if (ShellContextMenu.Show(this, path, extras))
        {
            AfterShellCommand(v);
            return;
        }

        // the shell has nothing for this path (e.g. the target was deleted): our own menu
        var menu = new ContextMenu();
        menu.Items.Add(Menu("打开", () => Launcher.Launch(path)));
        if (Launcher.CanRunAsAdmin(path))
            menu.Items.Add(Menu("以管理员身份运行", () => Launcher.Launch(path, asAdmin: true)));
        menu.Items.Add(Menu("打开所在位置", () => Launcher.OpenLocation(path)));
        menu.Items.Add(new Separator());
        foreach (var x in extras) menu.Items.Add(Menu(x.Text, x.Action));
        menu.PlacementTarget = v;
        menu.IsOpen = true;
    }

    private void AfterShellCommand(ItemView v)
    {
        if (IsFolder)
        {
            ScheduleSync(); // deleted / renamed through the shell: the folder tells us
            return;
        }
        var path = v.Item.Path;
        if (ShellItems.IsVirtual(path))
        {
            RefreshIcons(path); // e.g. 清空回收站
            return;
        }
        bool exists = path.StartsWith(Launcher.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase) ||
                      File.Exists(path) || Directory.Exists(path);
        if (!exists && _views.Contains(v) &&
            (path.StartsWith(ConfigStore.DataDir, StringComparison.OrdinalIgnoreCase) || ZoneFiles.IsStored(path)))
            DropEntry(v); // "删除" on our private shortcut copy or a moved-in document = remove from the zone
    }

    /// <summary>Entries for this path that are still without an icon try again (the file just appeared).</summary>
    public void RefreshBlankIcons(string path)
    {
        foreach (var x in _views.Where(x => !x.HasIcon && string.Equals(x.Item.Path, path, StringComparison.OrdinalIgnoreCase)))
            x.Refresh();
    }

    /// <summary>Reloads the icon of every entry for this path (回收站 full / empty).</summary>
    public void RefreshIcons(string path)
    {
        IconLoader.Forget(path);
        foreach (var x in _views.Where(x => string.Equals(x.Item.Path, path, StringComparison.OrdinalIgnoreCase)))
            x.Refresh();
    }

    private void RenameEntry(ItemView v)
    {
        var name = PromptWindow.Ask("修改显示名称", v.Item.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        v.Item.Name = name.Trim();
        v.Refresh();
        ConfigStore.SaveSoon();
    }

    /// <summary>Folder zones: rename the real file (the watcher keeps the icon in place).</summary>
    private void RenameFile(ItemView v)
    {
        var old = v.Item.Path;
        var name = PromptWindow.Ask("重命名", Path.GetFileName(old.TrimEnd('\\')));
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show("文件名不能包含 \\ / : * ? \" < > |", "小年桌面");
            return;
        }
        var dest = Path.Combine(Path.GetDirectoryName(old.TrimEnd('\\'))!, name);
        if (string.Equals(dest, old, StringComparison.Ordinal)) return;
        try
        {
            if (Directory.Exists(old)) Directory.Move(old, dest);
            else File.Move(old, dest);
            ShellNotify.Moved(old, dest);
            OnRenamed(old, dest);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法重命名：{ex.Message}", "小年桌面");
        }
    }

    private void ShowZoneMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Menu(Editing ? "完成编辑" : "编辑布局", () => AppHost.SetEditMode(!Editing, this)));

        var sort = new MenuItem { Header = "一键排序" };
        sort.Items.Add(Menu("按名称", () => Sort(SortMode.Name)));
        sort.Items.Add(Menu("按类型", () => Sort(SortMode.Type)));
        if (IsFolder)
        {
            sort.Items.Add(Menu("按修改时间", () => Sort(SortMode.Modified)));
            sort.Items.Add(Menu("按大小", () => Sort(SortMode.Size)));
        }
        sort.Items.Add(Menu("按使用频率", () => Sort(SortMode.Usage)));
        menu.Items.Add(sort);

        if (IsFolder)
        {
            menu.Items.Add(Menu("在资源管理器中打开", () => Launcher.Launch(Zone.FolderPath!)));
            if (Zone.AutoTidyExtensions.Count > 0)
                menu.Items.Add(Menu("立即收纳桌面文件", () =>
                {
                    if (AutoTidy.TidyNow(Zone) == 0) ShowToast("桌面上没有要收纳的文件", null);
                }));
        }
        else
        {
            menu.Items.Add(Menu("添加程序或文件…", AddViaDialog));
            var missing = _views.Where(x => x.CheckMissing()).ToList();
            if (missing.Count > 0)
                menu.Items.Add(Menu($"清理失效图标（{missing.Count}）", () => RemoveEntries(missing, cleanedMissing: true)));
            var system = new MenuItem { Header = "添加系统图标" };
            foreach (var p in ShellItems.Offered)
            {
                var name = ShellItems.DisplayName(p);
                bool there = Zone.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase));
                var m = Menu(name, () => AddItem(name, p));
                m.IsEnabled = !there;
                if (there) m.Header = name + "（已添加）";
                system.Items.Add(m);
            }
            menu.Items.Add(system);
        }
        menu.Items.Add(Menu("重命名分区", BeginRename));
        menu.Items.Add(Menu(IsFolder ? "外观和自动收纳…" : "外观…", () => ZoneSettingsWindow.Open(this)));
        menu.Items.Add(Menu(Zone.Collapsed ? "展开" : "折叠", ToggleCollapse));
        menu.Items.Add(Menu(Zone.Locked ? "解除锁定" : "锁定位置和大小", ToggleLocked));
        menu.Items.Add(new Separator());
        var create = new MenuItem { Header = "新建分区" };
        create.Items.Add(Menu("快捷方式分区", () => AppHost.CreateZoneNear(this, folder: null)));
        create.Items.Add(Menu("文件夹分区…", () =>
        {
            var folder = AppHost.PickFolder();
            if (folder != null) AppHost.CreateZoneNear(this, folder);
        }));
        menu.Items.Add(create);
        menu.Items.Add(Menu("删除此分区", () => AppHost.DeleteZone(this)));
        menu.Items.Add(new Separator());
        var cfg = ConfigStore.Config;
        if (cfg.Scenes.Count > 1)
        {
            var scenes = new MenuItem { Header = "切换场景" };
            foreach (var s in cfg.Scenes)
            {
                var id = s.Id;
                var m = Menu(s.Name, () => AppHost.SwitchScene(id));
                m.IsChecked = s.Id == cfg.ActiveSceneId;
                if (!string.IsNullOrEmpty(s.Hotkey)) m.InputGestureText = Hotkeys.Display(s.Hotkey);
                scenes.Items.Add(m);
            }
            menu.Items.Add(scenes);
        }
        menu.Items.Add(Menu("设置…", () => SettingsWindow.Open()));
        menu.PlacementTarget = this;
        menu.IsOpen = true;
    }

    private void AddViaDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"添加到「{Zone.Name}」",
            Multiselect = true,
            DereferenceLinks = false,
            Filter = "程序和快捷方式|*.exe;*.lnk;*.url;*.appref-ms|所有文件|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        AcceptFiles(dlg.FileNames, null);
    }

    internal static MenuItem Menu(string header, Action action)
    {
        var m = new MenuItem { Header = header };
        m.Click += (_, _) => action();
        return m;
    }

    // ───────────────────────── helpers ─────────────────────────

    public bool ContainsScreenPoint(Point screenPx)
    {
        if (!IsVisible) return false;
        var p = PointFromScreen(screenPx);
        return p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight;
    }

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (cur == ancestor) return true;
        return false;
    }

    private static void FadeTo(UIElement e, double to, int ms) =>
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));
}
