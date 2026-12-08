using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>
/// Click, then press the shortcut. Esc cancels, Backspace clears. Refuses gestures that this app
/// already uses elsewhere or that another program holds, and says which.
/// </summary>
public sealed class HotkeyBox : StackPanel
{
    private readonly Button _button;
    private readonly TextBlock _message;
    private readonly object _owner;
    private readonly Func<string?> _get;
    private readonly Action<string?> _set;
    private readonly string _emptyText;
    private bool _recording;

    /// <param name="owner">identifies the setting for duplicate checks ("search", "toggle" or a SceneConfig)</param>
    public HotkeyBox(object owner, Func<string?> get, Action<string?> set, string emptyText = "未设置")
    {
        _owner = owner;
        _get = get;
        _set = set;
        _emptyText = emptyText;
        _button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            MinWidth = 150,
            Padding = new Thickness(12, 4, 12, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = "点击后按下新的快捷键；Esc 取消，Backspace 清除",
        };
        _message = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 3, 0, 0),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 260,
            TextAlignment = TextAlignment.Right,
        };
        Children.Add(_button);
        Children.Add(_message);

        _button.Click += (_, _) => StartRecording();
        _button.PreviewKeyDown += OnKey;
        _button.LostKeyboardFocus += (_, _) =>
        {
            if (_recording) StopRecording();
        };
        Refresh();
    }

    public void Refresh()
    {
        var g = _get();
        _button.Content = string.IsNullOrEmpty(g) ? _emptyText : Hotkeys.Display(g);
        _button.FontWeight = string.IsNullOrEmpty(g) ? FontWeights.Normal : FontWeights.SemiBold;
        if (!string.IsNullOrEmpty(g) && Hotkeys.Failed.Contains(g))
            Say("被其他程序占用，现在不起作用");
        else
            Say(null);
    }

    private void StartRecording()
    {
        _recording = true;
        Hotkeys.Suspend(); // otherwise pressing a gesture we own would fire it instead of reaching us
        _button.Content = "请按下快捷键…";
        _button.Focus();
        Say(null);
    }

    private void StopRecording()
    {
        _recording = false;
        // read the rejection first: re-registering refreshes every box, which clears it
        var msg = _message.Text;
        var shown = _message.Visibility == Visibility.Visible;
        Hotkeys.ApplyAll();
        Refresh();
        if (shown && msg.Length > 0) Say(msg); // keep a rejection visible
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (!_recording) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.Escape && mods == ModifierKeys.None)
        {
            StopRecording();
            return;
        }
        if (key is Key.Back or Key.Delete && mods == ModifierKeys.None)
        {
            _set(null);
            StopRecording();
            return;
        }
        var gesture = Hotkeys.FromKeys(mods, key);
        if (gesture == null)
        {
            if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin))
                Say("需要和 Ctrl、Alt 或 Win 一起按（F1–F12 可以单独用）");
            return;
        }
        if (Hotkeys.OwnerOf(gesture, _owner) is { } other)
        {
            Say($"{Hotkeys.Display(gesture)} 已经用于{other}");
            StopRecording();
            return;
        }
        if (!Hotkeys.IsAvailable(gesture))
        {
            Say($"{Hotkeys.Display(gesture)} 被其他程序占用了，换一个吧");
            StopRecording();
            return;
        }
        Say(null);
        _set(gesture);
        StopRecording();
    }

    private void Say(string? text)
    {
        _message.Text = text ?? "";
        _message.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
}
