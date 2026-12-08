using System.Windows.Input;
using System.Windows.Interop;
using DeskZones.Models;
using DeskZones.Native;

namespace DeskZones.Services;

/// <summary>
/// System-wide shortcuts (RegisterHotKey) for scenes, search and hiding the zones.
/// Gestures are stored as "Ctrl+Alt+D1" (modifiers + WPF Key name) and shown as "Ctrl + Alt + 1".
/// </summary>
public static class Hotkeys
{
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    private static HwndSource? _sink;
    private static readonly Dictionary<int, Action> Actions = new();
    private static int _nextId = 1;
    private static DoubleCtrlHotkey? _doubleCtrl;

    /// <summary>Gestures that another program already owns, from the last <see cref="ApplyAll"/>.</summary>
    public static readonly HashSet<string> Failed = new(StringComparer.OrdinalIgnoreCase);

    public static event Action? Applied;

    private static HwndSource Sink
    {
        get
        {
            if (_sink != null) return _sink;
            // message-only window: receives WM_HOTKEY, never shown
            _sink = new HwndSource(new HwndSourceParameters("DeskZones.Hotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
            _sink.AddHook((IntPtr _, int msg, IntPtr wParam, IntPtr _, ref bool handled) =>
            {
                if (msg == Win32.WM_HOTKEY && Actions.TryGetValue(wParam.ToInt32(), out var act))
                {
                    handled = true;
                    act();
                }
                return IntPtr.Zero;
            });
            return _sink;
        }
    }

    /// <summary>(Re)registers everything from the config.</summary>
    public static void ApplyAll()
    {
        Suspend();
        Failed.Clear();
        var cfg = ConfigStore.Config;

        if (cfg.SearchHotkey == AppConfig.Hotkeys.DoubleCtrl)
            _doubleCtrl ??= new DoubleCtrlHotkey(AppHost.OpenSearch);
        else
        {
            _doubleCtrl?.Dispose();
            _doubleCtrl = null;
            Register(cfg.SearchHotkey, AppHost.OpenSearch);
        }
        Register(cfg.ToggleZonesHotkey, AppHost.ToggleZonesVisible);
        foreach (var s in cfg.Scenes)
        {
            var id = s.Id;
            Register(s.Hotkey, () => AppHost.SwitchScene(id));
        }
        Applied?.Invoke();
    }

    /// <summary>Releases every registered gesture (while the settings window records a new one).</summary>
    public static void Suspend()
    {
        foreach (var id in Actions.Keys) Win32.UnregisterHotKey(Sink.Handle, id);
        Actions.Clear();
    }

    public static void Dispose()
    {
        Suspend();
        _doubleCtrl?.Dispose();
        _sink?.Dispose();
    }

    private static void Register(string? gesture, Action action)
    {
        if (!TryParse(gesture, out var mods, out var vk)) return;
        int id = _nextId++;
        if (Win32.RegisterHotKey(Sink.Handle, id, mods | MOD_NOREPEAT, vk)) Actions[id] = action;
        else Failed.Add(gesture!);
    }

    /// <summary>True if no other program holds the gesture right now (call while suspended).</summary>
    public static bool IsAvailable(string gesture)
    {
        if (!TryParse(gesture, out var mods, out var vk)) return false;
        const int probe = 0xBFFF;
        if (!Win32.RegisterHotKey(Sink.Handle, probe, mods | MOD_NOREPEAT, vk)) return false;
        Win32.UnregisterHotKey(Sink.Handle, probe);
        return true;
    }

    public static bool TryParse(string? gesture, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(gesture) || gesture == AppConfig.Hotkeys.DoubleCtrl) return false;
        foreach (var part in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": mods |= MOD_CONTROL; break;
                case "alt": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "win": mods |= MOD_WIN; break;
                default:
                    if (!Enum.TryParse<Key>(part, true, out var key)) return false;
                    vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }
        return vk != 0;
    }

    /// <summary>Builds the stored form from a key press; null if it is not a usable shortcut.</summary>
    public static string? FromKeys(ModifierKeys mods, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
            return null;
        bool isF = key is >= Key.F1 and <= Key.F24;
        // a plain letter (or Shift+letter) would steal normal typing
        if (!isF && (mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0) return null;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    /// <summary>"Ctrl+Alt+D1" → "Ctrl + Alt + 1"; DoubleCtrl → "双击 Ctrl".</summary>
    public static string Display(string? gesture)
    {
        if (gesture == AppConfig.Hotkeys.DoubleCtrl) return "双击 Ctrl";
        if (string.IsNullOrWhiteSpace(gesture)) return "未设置";
        return string.Join(" + ", gesture.Split('+').Select(p => p switch
        {
            _ when p.Length == 2 && p[0] == 'D' && char.IsDigit(p[1]) => p[1..],
            _ when p.StartsWith("NumPad") => "小键盘 " + p[6..],
            "OemTilde" => "`",
            "OemMinus" => "-",
            "OemPlus" => "=",
            "OemComma" => ",",
            "OemPeriod" => ".",
            "OemQuestion" => "/",
            "OemOpenBrackets" => "[",
            "Oem6" => "]",
            "Oem5" => "\\",
            "Oem1" => ";",
            "OemQuotes" => "'",
            "Space" => "空格",
            "Return" => "Enter",
            "Back" => "Backspace",
            "Next" => "PageDown",
            "Prior" => "PageUp",
            _ => p,
        }));
    }

    /// <summary>Who in this app already uses the gesture (to refuse duplicates), else null.</summary>
    public static string? OwnerOf(string gesture, object? except)
    {
        var cfg = ConfigStore.Config;
        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (!ReferenceEquals(except, "search") && Same(cfg.SearchHotkey, gesture)) return "打开搜索";
        if (!ReferenceEquals(except, "toggle") && Same(cfg.ToggleZonesHotkey, gesture)) return "显示/隐藏分区";
        foreach (var s in cfg.Scenes)
            if (!ReferenceEquals(except, s) && Same(s.Hotkey, gesture)) return $"场景「{s.Name}」";
        return null;
    }

    /// <summary>First free Ctrl+Alt+N for a new scene.</summary>
    public static string? NextSceneGesture()
    {
        for (int n = 1; n <= 9; n++)
        {
            var g = $"Ctrl+Alt+D{n}";
            if (OwnerOf(g, null) == null) return g;
        }
        return null;
    }
}
