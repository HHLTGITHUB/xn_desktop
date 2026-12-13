using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using DeskZones.Models;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>One icon in a zone: icon, two-line label, hover glow, press spring, edit-mode wobble.</summary>
public sealed class ItemView : Grid
{
    public const double CellW = 84;
    public const double CellH = 92;

    public ZoneItem Item { get; }

    private readonly Border _hover;
    private readonly Border _selected;
    private readonly Image _icon;
    private readonly TextBlock _label;
    private readonly Border _badge;
    private readonly Border _link;
    private readonly bool _isEntry;

    /// <summary>A shortcut-zone entry whose file or folder no longer exists (moved or deleted).</summary>
    public bool IsMissing { get; private set; }
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly RotateTransform _rotate = new(0);
    private bool _lifted;

    public event Action<ItemView>? RemoveRequested;

    /// <summary>
    /// <paramref name="isEntry"/>: shown in a shortcut zone, where the file may live elsewhere (and go missing)
    /// rather than being the zone's own folder content.
    /// </summary>
    public ItemView(ZoneItem item, bool isEntry = false)
    {
        Item = item;
        _isEntry = isEntry;
        Width = CellW;
        Height = CellH;
        Background = Brushes.Transparent; // hit-testable everywhere in the cell
        RenderTransformOrigin = new Point(0.5, 0.45);
        RenderTransform = new TransformGroup { Children = { _scale, _rotate } };
        ToolTip = item.Name;
        ToolTipService.SetInitialShowDelay(this, 900);

        _selected = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(4),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };
        Children.Add(_selected);
        _hover = new Border { CornerRadius = new CornerRadius(10), Margin = new Thickness(4), Opacity = 0 };
        Children.Add(_hover);

        var stack = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _icon = new Image
        {
            Width = 44,
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(_icon, BitmapScalingMode.HighQuality);
        _label = new TextBlock
        {
            Margin = new Thickness(4, 6, 4, 0),
            FontSize = 12,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 32,
            LineHeight = 15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        // the icon with a small link mark at its corner, like Windows' shortcut arrow
        var iconBox = new Grid { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Center };
        iconBox.Children.Add(_icon);
        _link = new Border
        {
            Width = 17,
            Height = 17,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(-3, 0, 0, -3),
            Background = Brushes.White,
            BorderThickness = new Thickness(0.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "\uE71B", // link
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0.5, Direction = 270, Opacity = 0.25 },
        };
        iconBox.Children.Add(_link);
        stack.Children.Add(iconBox);
        stack.Children.Add(_label);
        Children.Add(stack);

        _badge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 4, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)),
            Visibility = Visibility.Collapsed,
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = new TextBlock
            {
                Text = "", // minus
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Direction = 270, Opacity = 0.3 },
        };
        _badge.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            RemoveRequested?.Invoke(this);
        };
        Children.Add(_badge);

        Refresh();
        ApplyTheme();

        MouseEnter += (_, _) => Fade(_hover, 1, 120);
        MouseLeave += (_, _) => { Fade(_hover, 0, 200); if (!_lifted) Press(false); };
    }

    public void Refresh()
    {
        _label.Text = Item.Name;
        var missingTarget = ComputeMissing(out bool missing);
        IsMissing = missing;
        ToolTip = IsMissing
            ? missingTarget != null
                ? $"{Item.Name}\n找不到目标程序，可能已被卸载或移走\n{missingTarget}"
                : $"{Item.Name}\n找不到这个文件，可能已被移走或删除\n{Item.Path}"
            : Item.Name;
        _icon.BeginAnimation(OpacityProperty, null);
        _icon.Opacity = IsMissing ? 0.35 : 1;
        _label.Opacity = IsMissing ? 0.55 : 1;
        _link.Visibility = _isEntry && ZoneFiles.IsReference(Item.Path) ? Visibility.Visible : Visibility.Collapsed;
        _iconTries = 0;
        _iconRetry?.Stop();
        LoadIcon();
    }

    /// <summary>
    /// Checks whether a shortcut-zone entry's file is gone, or whether it is a .lnk whose target
    /// program/folder is gone (e.g. uninstalled). Returns the missing target path in the latter case.
    /// </summary>
    private string? ComputeMissing(out bool missing)
    {
        missing = false;
        var path = Item.Path;
        if (!_isEntry || !ZoneFiles.IsFilePath(path)) return null;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            missing = true;
            return null;
        }
        var target = ShortcutStore.MissingTarget(path);
        if (target != null)
        {
            missing = true;
            return target;
        }
        return null;
    }

    /// <summary>Looks again whether the file (or shortcut target) is there; refreshes the look when that changed. Returns IsMissing.</summary>
    public bool CheckMissing()
    {
        ComputeMissing(out bool missing);
        if (missing != IsMissing)
        {
            IconLoader.Forget(Item.Path);
            Refresh();
        }
        return IsMissing;
    }

    public bool HasIcon => _icon.Source != null;

    private int _iconTries;
    private System.Windows.Threading.DispatcherTimer? _iconRetry;

    /// <summary>
    /// No icon yet (a file still being copied in, a drive waking up, a target that appears later):
    /// try again a few times, a little later each time.
    /// </summary>
    private void LoadIcon()
    {
        var path = Item.Path;
        int request = ++_iconRequest;
        bool waiting = true;
        IconLoader.Request(path, image =>
        {
            if (request != _iconRequest) return; // a newer request (path changed, refreshed) wins
            ShowIcon(path, image, arrivedLate: !waiting);
        });
        waiting = false;
    }

    private int _iconRequest;

    private void ShowIcon(string path, ImageSource? image, bool arrivedLate)
    {
        _icon.Source = image;
        // the file is gone: its type's icon, dimmed (Refresh sets the opacity)
        if (_icon.Source == null && IsMissing) _icon.Source = IconLoader.ForType(path);
        if (arrivedLate && _icon.Source != null)
            _icon.BeginAnimation(OpacityProperty, new DoubleAnimation(0, IsMissing ? 0.35 : 1, TimeSpan.FromMilliseconds(160)));
        if (image != null || ++_iconTries > 5) return;
        _iconRetry ??= new System.Windows.Threading.DispatcherTimer();
        _iconRetry.Stop();
        _iconRetry.Interval = TimeSpan.FromSeconds(1.5 * _iconTries);
        _iconRetry.Tick -= RetryIcon;
        _iconRetry.Tick += RetryIcon;
        _iconRetry.Start();
    }

    private void RetryIcon(object? sender, EventArgs e)
    {
        _iconRetry!.Stop();
        LoadIcon();
    }

    public bool IsSelected { get; private set; }

    /// <summary>Part of the rubber-band / Ctrl+click selection: a soft accent tile.</summary>
    public void SetSelected(bool on)
    {
        if (IsSelected == on) return;
        IsSelected = on;
        _selected.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ApplyTheme()
    {
        _selected.Background = Theme.Brush(Theme.Accent, 0.22);
        _selected.BorderBrush = Theme.Brush(Theme.Accent, 0.55);
        _hover.Background = Theme.Brush(Theme.Hover);
        _label.Foreground = Theme.Brush(Theme.Text);
        ((TextBlock)_link.Child).Foreground = Theme.Brush(Theme.Accent);
    }

    public void Press(bool down)
    {
        var to = down ? 0.92 : 1.0;
        IEasingFunction ease = down
            ? new CubicEase { EasingMode = EasingMode.EaseOut }
            : new ElasticEase { Oscillations = 1, Springiness = 7, EasingMode = EasingMode.EaseOut };
        var ms = down ? 90 : 420;
        Animate(_scale, ScaleTransform.ScaleXProperty, to, ms, ease);
        Animate(_scale, ScaleTransform.ScaleYProperty, to, ms, ease);
    }

    /// <summary>Picked up while dragging: slightly larger and see-through.</summary>
    public void Lift(bool up)
    {
        _lifted = up;
        var to = up ? 1.12 : 1.0;
        var ease = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
        Animate(_scale, ScaleTransform.ScaleXProperty, to, 220, ease);
        Animate(_scale, ScaleTransform.ScaleYProperty, to, 220, ease);
        Fade(this, up ? 0.85 : 1, 160);
    }

    private static readonly Brush EntryBadge = Frozen(Color.FromRgb(0x8E, 0x8E, 0x93));
    private static readonly Brush FileBadge = Frozen(Color.FromRgb(0xFF, 0x3B, 0x30));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <param name="fileTip">
    /// Set when "−" deletes a real file or folder (red badge, this tooltip); null for an entry that only
    /// leaves the zone (grey badge).
    /// </param>
    public void SetEditMode(bool on, bool showRemoveBadge = true, string? fileTip = null)
    {
        _badge.Visibility = on && showRemoveBadge ? Visibility.Visible : Visibility.Collapsed;
        _badge.Background = fileTip != null ? FileBadge : EntryBadge;
        _badge.ToolTip = fileTip ?? "从分区移除（程序本身不受影响）";
        if (on)
        {
            // iOS-style jiggle, each icon slightly out of phase
            var phase = Random.Shared.NextDouble();
            var wobble = new DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = RepeatBehavior.Forever,
                Duration = TimeSpan.FromMilliseconds(300),
                BeginTime = TimeSpan.FromMilliseconds(-300 * phase),
            };
            wobble.KeyFrames.Add(new EasingDoubleKeyFrame(-1.3, KeyTime.FromPercent(0)));
            wobble.KeyFrames.Add(new EasingDoubleKeyFrame(1.3, KeyTime.FromPercent(0.5), new SineEase()));
            wobble.KeyFrames.Add(new EasingDoubleKeyFrame(-1.3, KeyTime.FromPercent(1), new SineEase()));
            _rotate.BeginAnimation(RotateTransform.AngleProperty, wobble);
        }
        else
        {
            _rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(150)));
        }
    }

    /// <summary>Moves the cell on its canvas, animated with an ease that settles like a spring.</summary>
    public void MoveTo(double x, double y, bool animate)
    {
        if (!animate)
        {
            BeginAnimation(Canvas.LeftProperty, null);
            BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetLeft(this, x);
            Canvas.SetTop(this, y);
            return;
        }
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(380);
        BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(x, dur) { EasingFunction = ease });
        BeginAnimation(Canvas.TopProperty, new DoubleAnimation(y, dur) { EasingFunction = ease });
    }

    public Point CurrentPosition()
    {
        var x = Canvas.GetLeft(this);
        var y = Canvas.GetTop(this);
        return new Point(double.IsNaN(x) ? 0 : x, double.IsNaN(y) ? 0 : y);
    }

    private static void Animate(Animatable target, DependencyProperty prop, double to, int ms, IEasingFunction ease) =>
        target.BeginAnimation(prop, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });

    private static void Fade(UIElement e, double to, int ms) =>
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
}
