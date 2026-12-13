using System.IO;

namespace DeskZones.Services;

/// <summary>
/// Shortcuts dropped into a zone are copied into the app's own folder, so the zone keeps
/// working after the original .lnk on the desktop is moved or deleted.
/// </summary>
public static class ShortcutStore
{
    private static readonly string Dir = Path.Combine(ConfigStore.DataDir, "shortcuts");

    /// <returns>(display name, path to launch)</returns>
    public static (string Name, string Path) Import(string droppedPath)
    {
        var name = Path.GetFileNameWithoutExtension(droppedPath);
        var ext = Path.GetExtension(droppedPath).ToLowerInvariant();

        if ((ext == ".lnk" || ext == ".url") && File.Exists(droppedPath))
        {
            Directory.CreateDirectory(Dir);
            var copy = Path.Combine(Dir, Guid.NewGuid().ToString("N") + ext);
            File.Copy(droppedPath, copy);
            return (name, copy);
        }

        if (Directory.Exists(droppedPath))
            name = new DirectoryInfo(droppedPath).Name;
        else if (ext == ".exe")
            name = FileVersionName(droppedPath) ?? name;
        else
            name = Path.GetFileName(droppedPath);

        return (name, droppedPath);
    }

    /// <summary>
    /// Delete our private copy once nothing uses it any more (another scene may hold a copy of the
    /// same item, and search may list it). Call after removing the item. Never touches user files.
    /// </summary>
    public static void Release(string path)
    {
        try
        {
            if (!path.StartsWith(Dir, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return;
            var cfg = ConfigStore.Config;
            bool used = cfg.Scenes.Any(s => s.Zones.Any(z => z.Items.Any(i => Same(i.Path, path)))) ||
                        cfg.ManualPrograms.Any(m => Same(m.Path, path));
            if (!used) File.Delete(path);
        }
        catch
        {
            // a stale copy is harmless
        }
    }

    /// <summary>
    /// For dragging an entry out to other apps: a private .lnk copy gets a temp copy named after
    /// the entry ("微信.lnk" instead of a GUID). Other paths are returned unchanged.
    /// </summary>
    public static string FriendlyCopy(string path, string displayName)
    {
        if (!path.StartsWith(Dir, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return path;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "DeskZones", "drag");
            Directory.CreateDirectory(dir);
            var safe = string.Concat(displayName.Split(Path.GetInvalidFileNameChars()));
            var copy = Path.Combine(dir, (safe.Length > 0 ? safe : "快捷方式") + Path.GetExtension(path));
            File.Copy(path, copy, overwrite: true);
            return copy;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>One of our private shortcut copies (named by GUID in the app's data folder).</summary>
    public static bool IsPrivate(string path) =>
        path.StartsWith(Dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static string? ResolveTarget(string lnkPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(lnkPath);
            string target = link.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch
        {
            return null;
        }
    }

    private static string? FileVersionName(string exe)
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            var desc = info.FileDescription?.Trim();
            return string.IsNullOrEmpty(desc) || desc.Length > 30 ? null : desc;
        }
        catch
        {
            return null;
        }
    }
}
