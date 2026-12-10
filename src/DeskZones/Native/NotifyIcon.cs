using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DeskZones.Native;

/// <summary>
/// A tray icon straight on Shell_NotifyIcon, so the app needs no WinForms (that alone was ~25 MB of the exe).
/// Comes back by itself when Explorer restarts.
/// </summary>
internal sealed class NotifyIcon : IDisposable
{
    public event Action? LeftClick;
    public event Action? RightClick;
    public event Action? BalloonClick;

    private const int WM_APP_TRAY = 0x8000 + 1;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    private const int WM_LBUTTONUP = 0x202, WM_RBUTTONUP = 0x205, NIN_BALLOONUSERCLICK = 0x405;

    private readonly HwndSource _window;
    private readonly IntPtr _hIcon;
    private readonly string _tip;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private bool _added;

    /// <param name="ico">an .ico file's bytes; the image nearest the tray's size is used</param>
    public NotifyIcon(byte[] ico, string tip)
    {
        _tip = tip;
        int size = GetSystemMetrics(49 /* SM_CXSMICON */);
        _hIcon = IconFromIco(ico, size);
        // a hidden top-level window (not message-only: those miss the TaskbarCreated broadcast)
        _window = new HwndSource(new HwndSourceParameters("xn_desktop tray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW
        });
        _window.AddHook(WndProc);
        Add();
    }

    private void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIcon(NIM_ADD, ref d);
    }

    public void ShowBalloon(string title, string text)
    {
        var d = Data(NIF_INFO);
        d.szInfoTitle = title;
        d.szInfo = text;
        d.uTimeoutOrVersion = 8000;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    private NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _hIcon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_APP_TRAY)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WM_LBUTTONUP: LeftClick?.Invoke(); break;
                case WM_RBUTTONUP: RightClick?.Invoke(); break;
                case NIN_BALLOONUSERCLICK: BalloonClick?.Invoke(); break;
            }
            handled = true;
        }
        else if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            Add(); // Explorer restarted: the icon is gone, put it back
        }
        return IntPtr.Zero;
    }

    /// <summary>Picks the .ico image closest to (and not smaller than) <paramref name="size"/> pixels.</summary>
    private static IntPtr IconFromIco(byte[] ico, int size)
    {
        int count = BitConverter.ToUInt16(ico, 4);
        int best = -1, bestWidth = int.MaxValue, largest = -1, largestWidth = 0;
        for (int i = 0; i < count; i++)
        {
            int w = ico[6 + i * 16];
            if (w == 0) w = 256;
            if (w >= size && w < bestWidth) (best, bestWidth) = (i, w);
            if (w > largestWidth) (largest, largestWidth) = (i, w);
        }
        int pick = best >= 0 ? best : largest;
        int bytes = BitConverter.ToInt32(ico, 6 + pick * 16 + 8);
        int offset = BitConverter.ToInt32(ico, 6 + pick * 16 + 12);
        var image = new byte[bytes];
        Buffer.BlockCopy(ico, offset, image, 0, bytes);
        return CreateIconFromResourceEx(image, bytes, true, 0x00030000, size, size, 0);
    }

    public void Dispose()
    {
        if (_added)
        {
            var d = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref d);
            _added = false;
        }
        _window.RemoveHook(WndProc);
        _window.Dispose();
        if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconFromResourceEx(byte[] bits, int size, bool icon, int version, int cx, int cy, int flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
