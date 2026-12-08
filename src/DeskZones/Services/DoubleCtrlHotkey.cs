using System.Runtime.InteropServices;
using DeskZones.Native;

namespace DeskZones.Services;

/// <summary>
/// Fires when Ctrl is tapped twice quickly with no other key in between (the Listary-style
/// shortcut). Avoids Alt+Space (PowerToys Run) and Ctrl+Space (Chinese IME switch).
/// </summary>
public sealed class DoubleCtrlHotkey : IDisposable
{
    private const uint VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_CONTROL = 0x11;
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(380);

    private readonly Win32.LowLevelKeyboardProc _proc; // keep the delegate alive
    private readonly IntPtr _hook;
    private readonly Action _onTrigger;

    private bool _ctrlDown;
    private bool _otherKeyDuringPress;
    private DateTime _lastTapUp = DateTime.MinValue;

    public DoubleCtrlHotkey(Action onTrigger)
    {
        _onTrigger = onTrigger;
        _proc = HookProc;
        _hook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _proc, Win32.GetModuleHandle(null), 0);
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool isCtrl = data.vkCode is VK_LCONTROL or VK_RCONTROL or VK_CONTROL;
            bool down = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
            bool up = msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP;

            if (isCtrl && down)
            {
                if (!_ctrlDown) // ignore auto-repeat
                {
                    _ctrlDown = true;
                    _otherKeyDuringPress = false;
                }
            }
            else if (isCtrl && up)
            {
                _ctrlDown = false;
                var now = DateTime.UtcNow;
                if (_otherKeyDuringPress)
                {
                    _lastTapUp = DateTime.MinValue;
                }
                else if (now - _lastTapUp <= Window)
                {
                    _lastTapUp = DateTime.MinValue;
                    // never do real work inside the hook: Windows drops slow hooks
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(_onTrigger);
                }
                else
                {
                    _lastTapUp = now;
                }
            }
            else if (down)
            {
                _otherKeyDuringPress = true;
                _lastTapUp = DateTime.MinValue;
            }
        }
        return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Win32.UnhookWindowsHookEx(_hook);
    }
}
