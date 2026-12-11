using System.IO;
using System.Windows;
using System.Windows.Threading;
using DeskZones.Models;

namespace DeskZones.Services;

/// <summary>
/// Opt-in rules: a folder zone can claim extensions (".pdf .docx"), and new files that land on
/// the desktop with those extensions are moved into its folder. Every batch can be undone.
/// Never overwrites: a name clash becomes "name (2).ext".
/// </summary>
public static class AutoTidy
{
    /// <param name="Icon">where the desktop showed the file, so 撤销 can put it back on that spot</param>
    public sealed record Move(string From, string To, Native.DesktopIconPositions.Pos? Icon = null);

    public static readonly Dictionary<string, string[]> Presets = new()
    {
        ["文档"] = new[] { ".doc", ".docx", ".pdf", ".xls", ".xlsx", ".csv", ".ppt", ".pptx", ".txt", ".md", ".wps", ".et", ".dps", ".rtf" },
        ["图片"] = new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic", ".svg" },
        ["视频"] = new[] { ".mp4", ".mov", ".mkv", ".avi", ".flv", ".wmv" },
        ["压缩包"] = new[] { ".zip", ".rar", ".7z", ".tar", ".gz" },
        ["安装包"] = new[] { ".exe", ".msi" },
    };

    private static readonly string[] Partial = { ".crdownload", ".part", ".tmp", ".download", ".partial", ".opdownload" };

    public static string DesktopDir =>
        Environment.GetEnvironmentVariable("DESKZONES_DESKTOP") is { Length: > 0 } d
            ? d
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    /// <summary>The most recent batch, for "撤销上次整理" in the tray.</summary>
    public static List<Move>? LastBatch { get; private set; }

    private static FileSystemWatcher? _watcher;
    private static readonly Dictionary<string, int> Pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Put back by an undo: the watcher must not tidy them away again.</summary>
    private static readonly HashSet<string> Restored = new(StringComparer.OrdinalIgnoreCase);
    private static DispatcherTimer? _timer;

    public static void Start()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _timer.Tick += (_, _) => ProcessPending();
        try
        {
            _watcher = new FileSystemWatcher(DesktopDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName,
            };
            _watcher.Created += (_, e) => Enqueue(e.FullPath);
            _watcher.Renamed += (_, e) => Enqueue(e.FullPath); // downloads finish with a rename
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher = null; // desktop not watchable: manual "立即整理" still works
        }
    }

    public static void Stop() => _watcher?.Dispose();

    public static bool HasRules => ConfigStore.Config.Zones.Any(z => z.FolderPath != null && z.AutoTidyEnabled && z.AutoTidyExtensions.Count > 0);

    private static void Enqueue(string path) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!HasRules) return;
            Pending[path] = 0;
            _timer!.Stop();
            _timer.Start();
        });

    private static void ProcessPending()
    {
        _timer!.Stop();
        var moves = new List<(ZoneConfig Zone, Move Move)>();
        Dictionary<string, Native.DesktopIconPositions.Pos>? icons = null;
        foreach (var (path, tries) in Pending.ToList())
        {
            Pending.Remove(path);
            if (Restored.Contains(path)) continue;
            var zone = MatchZone(path);
            if (zone == null) continue;
            if (IsLocked(path))
            {
                // still being written (download, save dialog): try again for ~45 s
                if (tries < 30) Pending[path] = tries + 1;
                continue;
            }
            icons ??= Native.DesktopIconPositions.All();
            var move = TryMove(path, zone.FolderPath!, icons);
            if (move != null) moves.Add((zone, move));
        }
        if (Pending.Count > 0) _timer.Start();
        Report(moves);
    }

    /// <summary>Applies the rules to everything already on the desktop. Returns how many files moved.</summary>
    public static int TidyNow(ZoneConfig? only = null)
    {
        Restored.Clear(); // an explicit request includes files that were put back earlier
        var moves = new List<(ZoneConfig, Move)>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(DesktopDir).ToList();
        }
        catch
        {
            return 0;
        }
        Dictionary<string, Native.DesktopIconPositions.Pos>? icons = null;
        foreach (var f in files)
        {
            // one zone asked by hand: its list counts even with automatic tidying off
            var zone = MatchZone(f, only);
            if (zone == null || (only != null && zone != only) || IsLocked(f)) continue;
            icons ??= Native.DesktopIconPositions.All();
            var move = TryMove(f, zone.FolderPath!, icons);
            if (move != null) moves.Add((zone, move));
        }
        Report(moves);
        return moves.Count;
    }

    public static int Undo(List<Move> batch)
    {
        int n = 0;
        var place = new List<Move>();
        foreach (var m in Enumerable.Reverse(batch))
        {
            try
            {
                if (File.Exists(m.To) && !File.Exists(m.From))
                {
                    Restored.Add(m.From);
                    File.Move(m.To, m.From);
                    Native.ShellNotify.Moved(m.To, m.From);
                    if (m.Icon != null) place.Add(m);
                    n++;
                }
            }
            catch
            {
                // file in use or gone: leave it where it is
            }
        }
        if (ReferenceEquals(batch, LastBatch)) LastBatch = null;
        PutIconsBack(place);
        return n;
    }

    /// <summary>Puts restored files back on their old desktop spots, once the desktop shows them (~2 s at most).</summary>
    private static void PutIconsBack(List<Move> moves)
    {
        if (moves.Count == 0) return;
        int tries = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) =>
        {
            moves.RemoveAll(m => Native.DesktopIconPositions.TryPlace(m.From, m.Icon!.Value));
            if (moves.Count == 0 || ++tries >= 35) timer.Stop();
        };
        timer.Start();
    }

    /// <param name="only">Match only this zone, switched on or not; null = every zone that is switched on.</param>
    public static ZoneConfig? MatchZone(string path, ZoneConfig? only = null)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext.Length == 0 || Partial.Contains(ext) || name.StartsWith("~$")) return null; // Office lock files
        if (!File.Exists(path)) return null;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0) return null;
        }
        catch
        {
            return null;
        }
        var dir = Path.GetDirectoryName(path) ?? "";
        return ConfigStore.Config.Zones.FirstOrDefault(z =>
            z.FolderPath != null &&
            (only != null ? z == only : z.AutoTidyEnabled) &&
            z.AutoTidyExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
            Directory.Exists(z.FolderPath) &&
            !SamePath(z.FolderPath, dir));
    }

    private static Move? TryMove(string path, string folder, Dictionary<string, Native.DesktopIconPositions.Pos> icons)
    {
        try
        {
            var dest = UniqueDest(folder, Path.GetFileName(path));
            File.Move(path, dest);
            Native.ShellNotify.Moved(path, dest);
            return new Move(path, dest, icons.TryGetValue(path, out var icon) ? icon : null);
        }
        catch
        {
            return null;
        }
    }

    private static void Report(List<(ZoneConfig Zone, Move Move)> moves)
    {
        if (moves.Count == 0) return;
        LastBatch = moves.Select(m => m.Move).ToList();
        foreach (var group in moves.GroupBy(m => m.Zone))
        {
            var batch = group.Select(g => g.Move).ToList();
            var text = batch.Count == 1 ? $"已收纳「{Path.GetFileName(batch[0].To)}」" : $"已收纳 {batch.Count} 个文件";
            AppHost.Zones.FirstOrDefault(z => z.Zone == group.Key)?.ShowToast(text, () => Undo(batch));
        }
    }

    private static string UniqueDest(string folder, string fileName)
    {
        var dest = Path.Combine(folder, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; File.Exists(dest) || Directory.Exists(dest); i++)
            dest = Path.Combine(folder, $"{stem} ({i}){ext}");
        return dest;
    }

    private static bool IsLocked(string path)
    {
        try
        {
            using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
