using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace DeskZones.Services;

/// <summary>
/// Shell items that are not files: 此电脑, 回收站, 控制面板… They are stored by their shell parsing
/// name ("::{GUID}"), which the shell understands for icons, context menus and opening.
/// </summary>
public static class ShellItems
{
    public const string RecycleBin = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    /// <summary>What「添加系统图标」offers, in this order.</summary>
    public static readonly string[] Offered =
    {
        "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", // 此电脑
        RecycleBin,
        "::{59031A47-3F72-44A7-89C5-5595FE6B30EE}", // 用户的文件
        "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", // 网络
        "::{26EE0668-A00A-44D7-9371-BEB064C98683}", // 控制面板
    };

    public static bool IsVirtual(string path) => path.StartsWith("::{", StringComparison.Ordinal);

    /// <summary>The name Explorer shows, in the user's language.</summary>
    public static string DisplayName(string parsingName)
    {
        var pidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(parsingName, IntPtr.Zero, out pidl, 0, out _) != 0) return parsingName;
            return NameOf(pidl, SIGDN_NORMALDISPLAY) ?? parsingName;
        }
        finally
        {
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }
    }

    public static void Open(string parsingName) =>
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:" + parsingName) { UseShellExecute = true });

    /// <summary>
    /// Non-file items in a drag (Explorer puts 此电脑 / 回收站 only in the shell's own format, not in
    /// FileDrop). Returns (name, parsing name) pairs; empty when there are none.
    /// </summary>
    public static List<(string Name, string Path)> FromDrag(IDataObject data)
    {
        var list = new List<(string, string)>();
        try
        {
            if (!data.GetDataPresent("Shell IDList Array") || data.GetData("Shell IDList Array") is not MemoryStream ms)
                return list;
            var bytes = ms.ToArray();
            // CIDA: count, then count+1 offsets; the first is the parent folder, the rest its children
            int count = BitConverter.ToInt32(bytes, 0);
            var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var basePtr = h.AddrOfPinnedObject();
                var parent = basePtr + BitConverter.ToInt32(bytes, 4);
                for (int i = 1; i <= count; i++)
                {
                    var child = basePtr + BitConverter.ToInt32(bytes, 4 + 4 * i);
                    var full = ILCombine(parent, child);
                    if (full == IntPtr.Zero) continue;
                    try
                    {
                        var parsing = NameOf(full, SIGDN_DESKTOPABSOLUTEPARSING);
                        if (parsing != null && IsVirtual(parsing))
                            list.Add((NameOf(full, SIGDN_NORMALDISPLAY) ?? parsing, parsing.ToUpperInvariant()));
                    }
                    finally
                    {
                        ILFree(full);
                    }
                }
            }
            finally
            {
                h.Free();
            }
        }
        catch (Exception ex)
        {
            Trace("FromDrag: " + ex.Message);
        }
        return list;
    }

    private static void Trace(string s)
    {
        if (Environment.GetEnvironmentVariable("DESKZONES_DIAG") == "1")
            File.AppendAllText(Path.Combine(ConfigStore.DataDir, "diag.log"), DateTime.Now.ToString("HH:mm:ss.fff ") + s + Environment.NewLine);
    }

    // ── 回收站 shows full / empty: tell the zones when that flips ──

    public static event Action? RecycleBinChanged;
    private static Timer? _timer;
    private static bool? _binEmpty;

    public static void WatchRecycleBin(Func<bool> anyShown)
    {
        _timer ??= new Timer(_ =>
        {
            try { if (!anyShown()) return; }
            catch { return; } // the config changed under us; next tick
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBin(null, ref info) != 0) return;
            bool empty = info.i64NumItems == 0;
            if (_binEmpty != null && _binEmpty != empty)
                Application.Current?.Dispatcher.BeginInvoke(() => RecycleBinChanged?.Invoke());
            _binEmpty = empty;
        }, null, 2000, 3000);
    }

    // ── interop ──

    private const uint SIGDN_NORMALDISPLAY = 0;
    private const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;

    private static string? NameOf(IntPtr pidl, uint sigdn)
    {
        if (SHGetNameFromIDList(pidl, sigdn, out var p) != 0 || p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdn, out IntPtr name);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [StructLayout(LayoutKind.Sequential)] // 8-byte aligned on x64
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);
}
