using System.IO;
using System.Runtime.InteropServices;

namespace DeskZones.Native;

/// <summary>
/// Explorer's own move/copy: same conflict dialogs ("替换或跳过"), progress window, and
/// Ctrl+Z undo in Explorer. Used when the user drops files on a folder zone.
/// </summary>
internal static class FileOps
{
    private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_NOERRORUI = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    /// <returns>true when everything was done (not cancelled, no error)</returns>
    public static bool Transfer(IEnumerable<string> sources, string destDir, bool move, IntPtr owner)
    {
        var from = string.Join('\0', sources) + "\0\0";
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = move ? FO_MOVE : FO_COPY,
            pFrom = from,
            pTo = destDir + "\0\0",
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR),
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    /// <summary>Into the recycle bin, as Explorer's Delete key does.</summary>
    /// <param name="ask">false when we already asked: no second "move to the recycle bin?" from Windows</param>
    /// <param name="silent">true for background cleanup: no progress dialog or error popup</param>
    public static bool Recycle(IEnumerable<string> paths, IntPtr owner, bool ask = true, bool silent = false)
    {
        var flags = FOF_ALLOWUNDO | (ask ? 0 : FOF_NOCONFIRMATION) | (silent ? FOF_SILENT | FOF_NOERRORUI : 0);
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = string.Join('\0', paths) + "\0\0",
            pTo = "\0\0",
            fFlags = (ushort)flags,
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    /// <summary>Deleted for good, skipping the recycle bin (the user has already confirmed).</summary>
    public static bool DeletePermanently(IEnumerable<string> paths, IntPtr owner)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = string.Join('\0', paths) + "\0\0",
            pTo = "\0\0",
            fFlags = FOF_NOCONFIRMATION,
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    /// <summary>Explorer's default for a plain drag: move on the same drive, copy across drives.</summary>
    public static bool DefaultIsMove(string source, string destDir) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(destDir)),
            StringComparison.OrdinalIgnoreCase);
}
