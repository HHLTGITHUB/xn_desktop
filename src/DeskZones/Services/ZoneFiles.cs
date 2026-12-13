using System.IO;
using DeskZones.Models;

namespace DeskZones.Services;

/// <summary>
/// What a shortcut zone accepts. Programs, folders and system items become launch entries (the original
/// stays where it is). Shortcuts (.lnk/.url) on the desktop move into our files folder, so they leave the
/// desktop; shortcuts from anywhere else are copied. Documents are refused, unless the user allowed their
/// type in the settings: then the file itself moves in too. Taking a moved-in file out of the zone puts
/// it back where it came from.
/// </summary>
public static class ZoneFiles
{
    public enum Kind { Entry, MoveIn, Refused }

    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".url", ".appref-ms", ".bat", ".cmd", ".msc", ".cpl",
    };

    /// <summary>
    /// Documents\小年桌面, where a visible folder keeps the files findable without the app.
    /// Test runs (DESKZONES_DATA set) keep them next to their data instead.
    /// </summary>
    public static string Dir =>
        Environment.GetEnvironmentVariable("DESKZONES_DATA") is { Length: > 0 }
            ? Path.Combine(ConfigStore.DataDir, "files")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "小年桌面");

    public static Kind Classify(string path)
    {
        if (Directory.Exists(path) || IsStored(path)) return Kind.Entry;
        var ext = Path.GetExtension(path);
        if (IsShortcut(path) && IsOnUserDesktop(path)) return Kind.MoveIn;
        if (ProgramExtensions.Contains(ext)) return Kind.Entry;
        return ConfigStore.Config.ShortcutZoneFileTypes.Contains(ext, StringComparer.OrdinalIgnoreCase)
            ? Kind.MoveIn
            : Kind.Refused;
    }

    public static bool IsProgram(string path) => ProgramExtensions.Contains(Path.GetExtension(path));

    public static bool IsShortcut(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url";

    /// <summary>
    /// A document that lives in a shortcut zone: the zone owns the real file, so its "−" deletes it.
    /// A moved-in shortcut is still only a shortcut: its "−" puts it back on the desktop.
    /// </summary>
    public static bool IsStoredDocument(string path) => IsStored(path) && !IsShortcut(path);

    /// <summary>The user's own desktop (the shared Public desktop needs admin rights to move from).</summary>
    private static bool IsOnUserDesktop(string path)
    {
        var dir = Path.GetDirectoryName(path);
        return !string.IsNullOrEmpty(dir) && AutoTidy.SamePath(dir, AutoTidy.DesktopDir);
    }

    /// <summary>
    /// A shortcut zone (or its scene) is going away: files that were moved in go back where they came
    /// from, so nothing the user had on the desktop disappears with it.
    /// </summary>
    public static void PutBackAll(IEnumerable<ZoneItem> items)
    {
        foreach (var it in items.ToList())
        {
            try
            {
                MoveBack(it);
            }
            catch
            {
                // still in Documents\小年桌面, where the user can find it
            }
        }
    }

    /// <summary>A plain file or folder path (not 此电脑, a Store app or another shell item).</summary>
    public static bool IsFilePath(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) && !path.StartsWith("::", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// A shortcut-zone entry that stands for a document or folder living somewhere else: removing the
    /// entry or moving that file doesn't touch the other. Programs and our own copies are not marked.
    /// </summary>
    public static bool IsReference(string path) =>
        IsFilePath(path) && !IsStored(path) && !path.StartsWith(ConfigStore.DataDir, StringComparison.OrdinalIgnoreCase) &&
        (Directory.Exists(path) || !IsProgram(path));

    public static bool IsStored(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path.TrimEnd('\\'));
            return !string.IsNullOrEmpty(dir) && Path.IsPathFullyQualified(path) && AutoTidy.SamePath(dir, Dir);
        }
        catch
        {
            return false; // shell:AppsFolder\…, ::{GUID} and other non-file entries
        }
    }

    /// <summary>Moves the file into our folder (never overwriting) and returns its new path.</summary>
    public static string MoveIn(string path)
    {
        Directory.CreateDirectory(Dir);
        var dest = FreeName(Dir, Path.GetFileName(path));
        File.Move(path, dest);
        Native.ShellNotify.Moved(path, dest);
        return dest;
    }

    /// <summary>
    /// Puts a stored file back into the folder it came from (the desktop when that is unknown or gone).
    /// Returns the new path, or null when the file is missing or still used by another zone or scene.
    /// </summary>
    public static string? MoveBack(ZoneItem item)
    {
        var path = item.Path;
        if (!IsStored(path) || !File.Exists(path) || UsedElsewhere(item)) return null;
        var dir = Path.GetDirectoryName(item.MovedFrom ?? "");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) dir = AutoTidy.DesktopDir;
        var name = item.MovedFrom != null ? Path.GetFileName(item.MovedFrom) : Path.GetFileName(path);
        var dest = FreeName(dir, name);
        File.Move(path, dest);
        Native.ShellNotify.Moved(path, dest);
        return dest;
    }

    /// <summary>"桌面" or "原来的文件夹": where <see cref="MoveBack"/> would put the file.</summary>
    public static string ReturnPlace(ZoneItem item)
    {
        var dir = Path.GetDirectoryName(item.MovedFrom ?? "");
        return string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || AutoTidy.SamePath(dir, AutoTidy.DesktopDir)
            ? "桌面"
            : "原来的文件夹";
    }

    /// <summary>
    /// Moves a broken shortcut stored in Documents\小年桌面 to the recycle bin once nothing uses it,
    /// so cleaning a missing shortcut doesn't toss a dead .lnk back onto the desktop while still
    /// keeping it recoverable from the recycle bin.
    /// </summary>
    public static void DiscardStoredShortcut(ZoneItem item)
    {
        try
        {
            var path = item.Path;
            if (!IsStored(path) || !IsShortcut(path) || !File.Exists(path) || UsedElsewhere(item)) return;
            Native.FileOps.Recycle(new[] { path }, IntPtr.Zero, ask: false, silent: true);
        }
        catch
        {
            // a stale shortcut is harmless
        }
    }

    private static bool UsedElsewhere(ZoneItem item) =>
        ConfigStore.Config.Scenes.Any(s => s.Zones.Any(z => z.Items.Any(i =>
            i != item && string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase))));

    /// <summary>"name.txt", or "name (2).txt" and so on when that is taken.</summary>
    private static string FreeName(string dir, string fileName)
    {
        var dest = Path.Combine(dir, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int n = 2; File.Exists(dest) || Directory.Exists(dest); n++)
            dest = Path.Combine(dir, $"{stem} ({n}){ext}");
        return dest;
    }
}
