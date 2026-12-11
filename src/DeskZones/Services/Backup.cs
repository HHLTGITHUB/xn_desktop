using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using DeskZones.Models;

namespace DeskZones.Services;

/// <summary>
/// Backups are zip files (".deskzones"): config.json + meta.json + our private shortcut copies,
/// and for an export also the zones' background pictures. Paths inside our data folder are
/// stored as a placeholder, so a backup restores on another PC or user account.
///
/// Snapshots are the same format in %APPDATA%\DeskZones\snapshots: one a day, plus one before
/// anything destructive (delete zone/scene, restore, import). Identical ones are skipped.
/// </summary>
public static class Backup
{
    public const string Extension = ".deskzones";
    private const string Token = "%DESKZONES_DATA%";
    private const int Keep = 30;

    public sealed record SnapshotInfo(string Path, DateTime Time, string Reason);

    private sealed class Meta
    {
        public DateTime Time { get; set; }
        public string Reason { get; set; } = "";
        public string App { get; set; } = "小年桌面";
    }

    public static string SnapshotDir => Path.Combine(ConfigStore.DataDir, "snapshots");
    private static string ShortcutDir => Path.Combine(ConfigStore.DataDir, "shortcuts");
    private static string BackgroundDir => Path.Combine(ConfigStore.DataDir, "backgrounds");

    private static DispatcherTimer? _daily;

    /// <summary>Daily snapshot: now if the newest is over a day old, then checked every hour.</summary>
    public static void StartDaily()
    {
        CheckDaily();
        _daily = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        _daily.Tick += (_, _) => CheckDaily();
        _daily.Start();
    }

    private static void CheckDaily()
    {
        var newest = List().FirstOrDefault();
        if (newest == null || DateTime.Now - newest.Time > TimeSpan.FromHours(24))
            Snapshot("每日自动", skipIfUnchanged: newest != null && DateTime.Now - newest.Time < TimeSpan.FromDays(7));
    }

    /// <summary>Writes a snapshot. Unchanged since the newest one → skipped (unless <paramref name="skipIfUnchanged"/> is false).</summary>
    public static void Snapshot(string reason, bool skipIfUnchanged = true)
    {
        if (!ConfigStore.Config.AutoSnapshot && reason != "手动") return; // automatic snapshots switched off
        try
        {
            ConfigStore.SaveNow();
            var cfg = Portable(ConfigStore.Config, embedBackgrounds: false, out _);
            var json = ConfigStore.Serialize(cfg);
            if (skipIfUnchanged && List().FirstOrDefault() is { } last && Fingerprint(ReadConfigJson(last.Path)) == Fingerprint(json))
                return;
            Directory.CreateDirectory(SnapshotDir);
            var path = Path.Combine(SnapshotDir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + Extension);
            Write(path, json, reason, backgrounds: null);
            Prune();
        }
        catch
        {
            // a failed snapshot must never block what the user is doing
        }
    }

    /// <summary>Full export for another PC: includes background pictures.</summary>
    public static void Export(string path)
    {
        ConfigStore.SaveNow();
        var cfg = Portable(ConfigStore.Config, embedBackgrounds: true, out var backgrounds);
        Write(path, ConfigStore.Serialize(cfg), "导出", backgrounds);
    }

    /// <summary>Newest first.</summary>
    public static List<SnapshotInfo> List()
    {
        if (!Directory.Exists(SnapshotDir)) return new();
        var list = new List<SnapshotInfo>();
        foreach (var f in Directory.EnumerateFiles(SnapshotDir, "*" + Extension))
        {
            var meta = ReadMeta(f);
            list.Add(new SnapshotInfo(f, meta?.Time ?? File.GetLastWriteTime(f), meta?.Reason ?? ""));
        }
        return list.OrderByDescending(s => s.Time).ToList();
    }

    /// <summary>Reads a backup and makes it usable here (unpacks shortcuts and pictures). Throws on a bad file.</summary>
    public static AppConfig Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("config.json") ?? throw new InvalidDataException("不是小年桌面的备份文件");
        string json;
        using (var r = new StreamReader(entry.Open(), Encoding.UTF8)) json = r.ReadToEnd();
        // placeholders → this machine's data folder (JSON-escaped)
        var data = JsonSerializer.Serialize(ConfigStore.DataDir)[1..^1];
        json = json.Replace(Token, data);
        var cfg = ConfigStore.Deserialize(json) ?? throw new InvalidDataException("备份里的配置是空的");

        foreach (var e in zip.Entries)
        {
            string? dir = e.FullName.StartsWith("shortcuts/") ? ShortcutDir
                : e.FullName.StartsWith("backgrounds/") ? BackgroundDir : null;
            if (dir == null || e.Name.Length == 0) continue;
            var name = Path.GetFileName(e.FullName);
            if (name != e.Name || name.Contains("..")) continue; // no paths out of our folders
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, name);
            if (!File.Exists(target)) e.ExtractToFile(target);
        }
        return cfg;
    }

    // ───────────────────────── internals ─────────────────────────

    /// <summary>A deep copy with our data folder replaced by the placeholder.</summary>
    private static AppConfig Portable(AppConfig source, bool embedBackgrounds, out Dictionary<string, string> backgrounds)
    {
        backgrounds = new(StringComparer.OrdinalIgnoreCase); // zip entry name → file on disk
        var copy = ConfigStore.Deserialize(ConfigStore.Serialize(source))!;
        foreach (var z in copy.Scenes.SelectMany(s => s.Zones))
        {
            foreach (var it in z.Items) it.Path = Tokenize(it.Path);
            if (string.IsNullOrEmpty(z.BackgroundImage)) continue;
            if (embedBackgrounds && File.Exists(z.BackgroundImage))
            {
                var name = Hash(z.BackgroundImage) + Path.GetExtension(z.BackgroundImage);
                backgrounds[name] = z.BackgroundImage;
                z.BackgroundImage = Token + @"\backgrounds\" + name;
            }
            else
            {
                z.BackgroundImage = Tokenize(z.BackgroundImage);
            }
        }
        foreach (var m in copy.ManualPrograms) m.Path = Tokenize(m.Path);
        return copy;
    }

    private static string Tokenize(string path) =>
        path.StartsWith(ConfigStore.DataDir + @"\", StringComparison.OrdinalIgnoreCase)
            ? Token + path[ConfigStore.DataDir.Length..]
            : path;

    private static void Write(string path, string json, string reason, Dictionary<string, string>? backgrounds)
    {
        var tmp = path + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            AddText(zip, "config.json", json);
            AddText(zip, "meta.json", JsonSerializer.Serialize(new Meta { Time = DateTime.Now, Reason = reason }, ConfigStore.Options));
            if (Directory.Exists(ShortcutDir))
                foreach (var f in Directory.EnumerateFiles(ShortcutDir))
                    zip.CreateEntryFromFile(f, "shortcuts/" + Path.GetFileName(f), CompressionLevel.Fastest);
            if (backgrounds != null)
                foreach (var (name, file) in backgrounds)
                {
                    try
                    {
                        zip.CreateEntryFromFile(file, "backgrounds/" + name, CompressionLevel.NoCompression);
                    }
                    catch
                    {
                        // unreadable picture: the zone just loses its background on restore
                    }
                }
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        w.Write(text);
    }

    private static string ReadConfigJson(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var e = zip.GetEntry("config.json");
            if (e == null) return "";
            using var r = new StreamReader(e.Open(), Encoding.UTF8);
            return r.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static Meta? ReadMeta(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var e = zip.GetEntry("meta.json");
            if (e == null) return null;
            using var s = e.Open();
            return JsonSerializer.Deserialize<Meta>(s);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What matters for "did anything change": not launch counts, not which scene is on.</summary>
    private static string Fingerprint(string json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<AppConfig>(json, ConfigStore.Options);
            if (c == null) return json;
            c.LaunchCounts = new();
            c.ActiveSceneId = null;
            c.IconsHiddenByApp = false;
            return JsonSerializer.Serialize(c, ConfigStore.Options);
        }
        catch
        {
            return json;
        }
    }

    private static void Prune()
    {
        foreach (var old in List().Skip(Keep))
        {
            try
            {
                File.Delete(old.Path);
            }
            catch
            {
                // try again next time
            }
        }
    }

    private static string Hash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..12].ToLowerInvariant();
}
