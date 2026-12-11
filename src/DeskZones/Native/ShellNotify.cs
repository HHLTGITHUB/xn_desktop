using System.IO;
using System.Runtime.InteropServices;

namespace DeskZones.Native;

/// <summary>
/// Tells Explorer (the desktop included) about a file we moved ourselves. Without it Explorer relies on
/// its own folder watching, which can lag or miss a change: a file put back on the desktop by
/// 撤销 could stay invisible until the desktop happened to refresh.
/// </summary>
internal static class ShellNotify
{
    private const int SHCNE_CREATE = 0x2, SHCNE_DELETE = 0x4, SHCNE_MKDIR = 0x8, SHCNE_RMDIR = 0x10;
    private const int SHCNE_RENAMEITEM = 0x1, SHCNE_RENAMEFOLDER = 0x20000;
    private const uint SHCNF_PATHW = 0x5, SHCNF_FLUSHNOWAIT = 0x3000;

    /// <summary>A file or folder now at <paramref name="to"/> that was at <paramref name="from"/>.</summary>
    public static void Moved(string from, string to)
    {
        try
        {
            bool folder = Directory.Exists(to);
            if (string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase))
            {
                SHChangeNotify(folder ? SHCNE_RENAMEFOLDER : SHCNE_RENAMEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, from, to);
                return;
            }
            SHChangeNotify(folder ? SHCNE_RMDIR : SHCNE_DELETE, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, from, null);
            SHChangeNotify(folder ? SHCNE_MKDIR : SHCNE_CREATE, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, to, null);
        }
        catch
        {
            // only a hint to Explorer; the move itself is done
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string? item1, string? item2);
}
