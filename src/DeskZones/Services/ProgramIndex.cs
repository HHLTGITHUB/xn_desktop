using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using ToolGood.Words.Pinyin;

namespace DeskZones.Services;

public class SearchEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public bool Manual { get; set; }
    public string Lower { get; set; } = "";
    public string Pinyin { get; set; } = "";
    public string Initials { get; set; } = "";
}

/// <summary>
/// Installed programs only: Start-menu shortcuts (all users + current user), packaged Store
/// apps from shell:AppsFolder, and programs the user added by hand. Never scans disks.
///
/// The scan runs in a short-lived child process (<c>DeskZones.exe --build-index file</c>):
/// the shell COM objects and the pinyin dictionary cost ~140 MB, and that memory goes away
/// with the child. The resident app only keeps the small result (index.json).
/// </summary>
public static class ProgramIndex
{
    public const string BuildArg = "--build-index";

    private static List<SearchEntry> _entries = new();
    private static DateTime _builtAt = DateTime.MinValue;
    private static Task? _building;

    private static readonly string CachePath = System.IO.Path.Combine(ConfigStore.DataDir, "index.json");
    private static readonly string[] SkipWords = { "卸载", "uninstall", "uninst", "修复", "repair" };

    /// <summary>Instant results at startup from the last scan.</summary>
    public static void LoadCache()
    {
        try
        {
            if (File.Exists(CachePath))
                _entries = JsonSerializer.Deserialize<List<SearchEntry>>(File.ReadAllText(CachePath)) ?? new();
        }
        catch
        {
            _entries = new();
        }
    }

    public static void RefreshIfStale()
    {
        if (DateTime.Now - _builtAt > TimeSpan.FromMinutes(5)) _ = RebuildAsync();
    }

    public static Task RebuildAsync()
    {
        if (_building is { IsCompleted: false }) return _building;
        _building = Task.Run(async () =>
        {
            var tmp = CachePath + ".new";
            try
            {
                var exe = Environment.ProcessPath;
                if (exe == null) return;
                using var child = Process.Start(new ProcessStartInfo(exe, $"{BuildArg} \"{tmp}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (child == null) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    await child.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    child.Kill();
                    return;
                }
                if (child.ExitCode != 0 || !File.Exists(tmp)) return;
                var list = JsonSerializer.Deserialize<List<SearchEntry>>(await File.ReadAllTextAsync(tmp));
                if (list == null) return;
                File.Move(tmp, CachePath, overwrite: true);
                _entries = list;
                _builtAt = DateTime.Now;
            }
            catch
            {
                // keep the previous index
            }
        });
        return _building;
    }

    /// <summary>Entry point of the child process.</summary>
    public static int RunBuilder(string outPath)
    {
        try
        {
            File.WriteAllText(outPath, JsonSerializer.Serialize(Build()));
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    public static bool IsBuilding => _building is { IsCompleted: false };

    private static List<SearchEntry> AllEntries()
    {
        var manual = ConfigStore.Config.ManualPrograms;
        var all = _entries
            .Where(e => !e.Manual || manual.Any(m => string.Equals(m.Path, e.Path, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        // just added by hand and not scanned yet: searchable by name until the rebuild finishes
        foreach (var m in manual)
            if (!all.Any(e => e.Manual && string.Equals(e.Path, m.Path, StringComparison.OrdinalIgnoreCase)))
                all.Add(new SearchEntry { Name = m.Name, Path = m.Path, Subtitle = "手动添加", Manual = true, Lower = m.Name.ToLowerInvariant() });
        return all;
    }

    /// <summary>Shown before typing: the programs launched most often.</summary>
    public static List<SearchEntry> Frequent(int max) =>
        AllEntries()
            .Select(e => (e, n: Launcher.UseCount(e.Path)))
            .Where(x => x.n > 0)
            .OrderByDescending(x => x.n)
            .Take(max)
            .Select(x => x.e)
            .ToList();

    public static List<SearchEntry> Search(string query, int max = 8)
    {
        query = query.Trim().ToLowerInvariant().Replace(" ", "");
        if (query.Length == 0) return new();

        return AllEntries()
            .Select(e => (e, score: Score(e, query)))
            .Where(x => x.score > 0)
            .GroupBy(x => x.e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.e.Manual).ThenByDescending(x => x.score).First())
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.e.Name.Length)
            .Take(max)
            .Select(x => x.e)
            .ToList();
    }

    private static int Score(SearchEntry e, string q)
    {
        int s;
        if (e.Lower.StartsWith(q)) s = 100;
        else if (e.Initials.StartsWith(q)) s = 92;
        else if (e.Pinyin.StartsWith(q)) s = 88;
        else if (e.Lower.Contains(q)) s = 72;
        else if (e.Initials.Contains(q)) s = 64;
        else if (e.Pinyin.Contains(q)) s = 58;
        else if (IsSubsequence(q, e.Lower) || IsSubsequence(q, e.Pinyin)) s = 30;
        else return 0;

        s += Math.Min(Launcher.UseCount(e.Path) * 4, 40);
        if (e.Manual) s += 5;
        return s;
    }

    private static bool IsSubsequence(string q, string text)
    {
        int i = 0;
        foreach (var c in text)
            if (i < q.Length && c == q[i]) i++;
        return i == q.Length;
    }

    internal static SearchEntry MakeEntry(string name, string path, string subtitle, bool manual = false)
    {
        var (pinyin, initials) = PinyinKeys(name);
        return new SearchEntry
        {
            Name = name,
            Path = path,
            Subtitle = subtitle,
            Manual = manual,
            Lower = name.ToLowerInvariant(),
            Pinyin = pinyin,
            Initials = initials,
        };
    }

    /// <summary>
    /// "企业微信" → ("qiyeweixin", "qywx"); "Visual Studio Code" → ("visualstudiocode", "vsc");
    /// "WPS Office" → ("wpsoffice", "wo").
    /// </summary>
    internal static (string Pinyin, string Initials) PinyinKeys(string name)
    {
        var full = new StringBuilder();
        var initials = new StringBuilder();
        string[] perChar;
        try { perChar = WordsHelper.GetPinyinList(name, false); }
        catch { perChar = name.Select(c => c.ToString()).ToArray(); }

        bool inWord = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c >= 0x4E00 && c <= 0x9FFF && i < perChar.Length && perChar[i].Length > 0 && perChar[i][0] < 128)
            {
                var py = perChar[i].ToLowerInvariant();
                full.Append(py);
                initials.Append(py[0]);
                inWord = false;
            }
            else if (char.IsLetterOrDigit(c))
            {
                var lc = char.ToLowerInvariant(c);
                full.Append(lc);
                // a new word starts after a separator or at a camel-case hump
                if (!inWord || (char.IsUpper(c) && i > 0 && char.IsLower(name[i - 1])))
                    initials.Append(lc);
                inWord = true;
            }
            else
            {
                inWord = false;
            }
        }
        return (full.ToString(), initials.ToString());
    }

    private static List<SearchEntry> Build()
    {
        var list = new List<SearchEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var startMenus = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        };
        foreach (var root in startMenus)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                });
            }
            catch
            {
                continue;
            }
            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (ShouldSkip(name) || !seen.Add(name)) continue;
                list.Add(MakeEntry(name, file, "开始菜单"));
            }
        }

        // Packaged (Store) apps only exist in the AppsFolder virtual folder.
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type != null)
            {
                dynamic shell = Activator.CreateInstance(type)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                foreach (dynamic item in folder.Items())
                {
                    string name = item.Name;
                    string id = item.Path;
                    if (!id.Contains('!') || ShouldSkip(name) || !seen.Add(name)) continue;
                    list.Add(MakeEntry(name, Launcher.AppsFolderPrefix + id, "应用"));
                }
            }
        }
        catch
        {
            // Store apps are a bonus; the Start-menu list still works without them
        }

        foreach (var m in ConfigStore.Config.ManualPrograms)
            list.Add(MakeEntry(m.Name, m.Path, "手动添加", manual: true));

        return list;
    }

    private static bool ShouldSkip(string name)
    {
        var lower = name.ToLowerInvariant();
        return SkipWords.Any(w => lower.Contains(w));
    }
}
