using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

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
            if (!used)
            {
                File.Delete(path);
                TargetCache.TryRemove(path, out _);
            }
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

    private readonly record struct CachedLink(long LastWriteTicks, string? RawTarget, string? MsiProduct, string? MsiComponent);

    private static readonly ConcurrentDictionary<string, CachedLink> TargetCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a .lnk file's target path using Unicode IShellLinkW (and MSI advertised shortcut APIs
    /// when applicable). Results are cached by file write time.
    /// </summary>
    public static string? ResolveTarget(string lnkPath)
    {
        var link = ReadLink(lnkPath);
        if (link == null) return null;
        if (link.Value.MsiProduct != null && link.Value.MsiComponent != null)
        {
            var msiPath = ResolveMsiPath(link.Value.MsiProduct, link.Value.MsiComponent, out _);
            if (!string.IsNullOrWhiteSpace(msiPath)) return msiPath;
        }
        return link.Value.RawTarget;
    }

    /// <summary>The MSI product an advertised shortcut belongs to ("{GUID}"), or null.</summary>
    public static string? MsiProductOf(string lnkPath) => ReadLink(lnkPath)?.MsiProduct;

    /// <summary>
    /// If <paramref name="lnkPath"/> is an existing .lnk whose target program or folder is gone (e.g. the
    /// program was uninstalled), returns the missing target path. Returns null when valid, non-.lnk,
    /// missing itself, indeterminate (UWP / virtual shell link), or on a network share (UNC).
    /// </summary>
    public static string? MissingTarget(string lnkPath)
    {
        if (!lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        var link = ReadLink(lnkPath);
        if (link == null) return null;

        if (link.Value.MsiProduct != null && link.Value.MsiComponent != null)
        {
            var msiPath = ResolveMsiPath(link.Value.MsiProduct, link.Value.MsiComponent, out int state);
            if (state == InstallStateAdvertised) return null; // on-demand install: file not expected on disk yet
            if (state is InstallStateLocal or InstallStateSource)
            {
                if (string.IsNullOrWhiteSpace(msiPath) || ShouldSkipDrive(msiPath) || !ZoneFiles.IsFilePath(msiPath))
                    return null;
                return File.Exists(msiPath) || Directory.Exists(msiPath) ? null : msiPath;
            }
            return !string.IsNullOrWhiteSpace(link.Value.RawTarget) ? link.Value.RawTarget : lnkPath;
        }

        var target = link.Value.RawTarget;
        if (string.IsNullOrWhiteSpace(target) || ShouldSkipDrive(target) || !ZoneFiles.IsFilePath(target))
            return null;
        return File.Exists(target) || Directory.Exists(target) ? null : target;
    }

    /// <summary>
    /// True for network paths (UNC or mapped network drives) and unmounted/removable drives with no media,
    /// so we neither falsely flag unplugged drives as uninstalled nor stall the UI on dead network shares.
    /// </summary>
    private static bool ShouldSkipDrive(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return true;
        uint type = GetDriveTypeW(root);
        if (type is DriveUnknown or DriveNoRootDir or DriveRemote or DriveCdRom) return true;
        if (type == DriveRemovable && !Directory.Exists(root)) return true;
        return false;
    }

    private static CachedLink? ReadLink(string lnkPath)
    {
        if (!lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        long ticks;
        try
        {
            if (!File.Exists(lnkPath))
            {
                TargetCache.TryRemove(lnkPath, out _);
                return null;
            }
            ticks = File.GetLastWriteTimeUtc(lnkPath).Ticks;
        }
        catch
        {
            return null;
        }

        if (TargetCache.TryGetValue(lnkPath, out var cached) && cached.LastWriteTicks == ticks)
            return cached;

        string? rawTarget = ReadShellLinkPath(lnkPath);
        string? msiProduct = null, msiComponent = null;
        TryReadMsiTarget(lnkPath, out msiProduct, out msiComponent);

        var entry = new CachedLink(ticks, rawTarget, msiProduct, msiComponent);
        TargetCache[lnkPath] = entry;
        return entry;
    }

    private static string? ReadShellLinkPath(string lnkPath)
    {
        object? com = null;
        try
        {
            com = new ShellLink();
            var link = (IShellLinkW)com;
            ((IPersistFile)link).Load(lnkPath, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, SlgpRawPath);
            if (sb.Length == 0)
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var raw = sb.ToString().Trim();
            if (raw.Length == 0) return null;
            var expanded = Environment.ExpandEnvironmentVariables(raw).Trim();
            return expanded.Length > 0 ? expanded : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (com != null)
            {
                try { Marshal.FinalReleaseComObject(com); } catch { }
            }
        }
    }

    private static void TryReadMsiTarget(string lnkPath, out string? productCode, out string? componentCode)
    {
        productCode = null;
        componentCode = null;
        try
        {
            var prod = new StringBuilder(39);
            var feat = new StringBuilder(39);
            var comp = new StringBuilder(39);
            if (MsiGetShortcutTargetW(lnkPath, prod, feat, comp) == 0 && prod.Length > 0 && comp.Length > 0)
            {
                productCode = prod.ToString();
                componentCode = comp.ToString();
            }
        }
        catch
        {
            // not an MSI advertised shortcut
        }
    }

    private static string? ResolveMsiPath(string productCode, string componentCode, out int state)
    {
        state = InstallStateUnknown;
        try
        {
            int len = 1024;
            var buf = new StringBuilder(len);
            state = MsiGetComponentPathW(productCode, componentCode, buf, ref len);
            var path = buf.ToString().Trim();
            return path.Length > 0 ? Environment.ExpandEnvironmentVariables(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private const int SlgpRawPath = 4;
    private const int InstallStateUnknown = -1;
    private const int InstallStateAdvertised = 1;
    private const int InstallStateLocal = 3;
    private const int InstallStateSource = 4;
    private const uint DriveUnknown = 0, DriveNoRootDir = 1, DriveRemovable = 2, DriveRemote = 4, DriveCdRom = 5;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetShortcutTargetW(string szShortcutTarget, StringBuilder szProductCode, StringBuilder szFeatureId, StringBuilder szComponentCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetComponentPathW(string szProduct, string szComponent, StringBuilder lpPathBuf, ref int pcchBuf);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, int flags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, int mode);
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
