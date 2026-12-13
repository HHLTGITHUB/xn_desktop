using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeskZones.Services;

/// <summary>
/// Notices programs being uninstalled: Windows' list of installed programs (the Uninstall keys behind
/// 设置 → 应用) tells us when an entry goes away, without polling. An entry that is gone and has not come
/// back for a minute (some installers drop the old entry and write a new one while upgrading) counts as
/// uninstalled; for ten minutes after that, <see cref="Uninstalled"/> asks the zones to take out the icons
/// that point into the program's folders and whose files are really gone.
/// </summary>
public static class UninstallWatcher
{
    /// <summary>An installed-programs entry: where its files live, so icons can be matched to it.</summary>
    public sealed record Program(string Key, string Name, IReadOnlyList<string> Dirs, IReadOnlyList<string> Exes, string? ProductCode)
    {
        /// <summary>Whether <paramref name="target"/> (an .exe or folder an icon opens) belongs to this program.</summary>
        public bool Owns(string target) =>
            Exes.Any(e => string.Equals(e, target, StringComparison.OrdinalIgnoreCase)) ||
            Dirs.Any(d => target.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(d, target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Raised on the UI thread with programs that were uninstalled within the last ten minutes.</summary>
    public static event Action<IReadOnlyList<Program>>? Uninstalled;

    private const string UninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Follow = TimeSpan.FromMinutes(10);

    private static Thread? _thread;
    private static Dictionary<string, Program> _known = new();
    private static readonly List<(Program Program, DateTime Gone)> Pending = new();

    public static void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "UninstallWatcher", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>The keys we read: HKLM 64- and 32-bit, and the user's own (where per-user installers write).</summary>
    private static List<RegistryKey> OpenRoots()
    {
        var keys = new List<RegistryKey>();
        // tests point this at a key of their own, e.g. Software\DeskZonesTest\Uninstall (under HKCU)
        if (Environment.GetEnvironmentVariable("DESKZONES_UNINSTALL_KEY") is { Length: > 0 } test)
        {
            if (Open(RegistryHive.CurrentUser, RegistryView.Registry64, test) is { } k) keys.Add(k);
            return keys;
        }
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                 })
            if (Open(hive, view, UninstallPath) is { } k) keys.Add(k);
        return keys;
    }

    private static RegistryKey? Open(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            return RegistryKey.OpenBaseKey(hive, view).OpenSubKey(path, writable: false);
        }
        catch
        {
            return null;
        }
    }

    private static void Loop()
    {
        var roots = OpenRoots();
        if (roots.Count == 0) return;
        var events = roots.Select(_ => new AutoResetEvent(false)).ToArray();
        _known = Scan(roots);
        try
        {
            for (int i = 0; i < roots.Count; i++) Arm(roots[i], events[i]);
            while (true)
            {
                // wait for a change; while something is pending, wake up now and then to follow it
                var timeout = Pending.Count > 0 ? 10_000 : Timeout.Infinite;
                int hit = WaitHandle.WaitAny(events, timeout);
                if (hit != WaitHandle.WaitTimeout)
                {
                    Arm(roots[hit], events[hit]);
                    // an installer writes many values in a row: let it finish before we look
                    while (WaitHandle.WaitAny(events, 2000) is var more && more != WaitHandle.WaitTimeout)
                        Arm(roots[more], events[more]);
                    var now = Scan(roots);
                    foreach (var (key, p) in _known)
                        if (!now.ContainsKey(key) && Pending.All(x => x.Program.Key != key))
                            Pending.Add((p, DateTime.UtcNow));
                    _known = now;
                }
                Follow_(DateTime.UtcNow);
            }
        }
        catch
        {
            // the watch is a convenience: without it, icons of removed programs only turn grey
        }
    }

    /// <summary>Hands settled entries to the zones; drops ones that came back (an upgrade) or are old.</summary>
    private static void Follow_(DateTime now)
    {
        var names = _known.Values.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Pending.RemoveAll(x => now - x.Gone > Follow || _known.ContainsKey(x.Program.Key) || names.Contains(x.Program.Name));
        var ready = Pending.Where(x => now - x.Gone >= Settle).Select(x => x.Program).ToList();
        if (ready.Count == 0) return;
        Application.Current?.Dispatcher.BeginInvoke(() => Uninstalled?.Invoke(ready));
    }

    private static void Arm(RegistryKey key, AutoResetEvent ev)
    {
        // REG_NOTIFY_CHANGE_NAME | LAST_SET, whole subtree; one-shot, so it is armed again after each signal
        RegNotifyChangeKeyValue(key.Handle, true, 0x1 | 0x4, ev.SafeWaitHandle, true);
    }

    private static Dictionary<string, Program> Scan(List<RegistryKey> roots)
    {
        var all = new Dictionary<string, Program>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            string[] names;
            try
            {
                names = root.GetSubKeyNames();
            }
            catch
            {
                continue;
            }
            foreach (var sub in names)
            {
                try
                {
                    using var k = root.OpenSubKey(sub);
                    if (k?.GetValue("DisplayName") is not string name || name.Trim().Length == 0) continue;
                    var exes = new List<string>();
                    var dirs = new List<string>();
                    AddDir(dirs, k.GetValue("InstallLocation") as string);
                    if (ExeOf(k.GetValue("DisplayIcon") as string) is { } icon)
                    {
                        if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exes.Add(icon);
                        AddDir(dirs, Path.GetDirectoryName(icon));
                    }
                    if (ExeOf(k.GetValue("UninstallString") as string) is { } uninst &&
                        !Path.GetFileName(uninst).StartsWith("msiexec", StringComparison.OrdinalIgnoreCase))
                        AddDir(dirs, Path.GetDirectoryName(uninst));
                    var product = Guid.TryParse(sub, out _) ? sub : null;
                    if (dirs.Count == 0 && exes.Count == 0 && product == null) continue;
                    all[root.Name + "\\" + sub] = new Program(root.Name + "\\" + sub, name.Trim(), dirs, exes, product);
                }
                catch
                {
                    // an entry we can't read
                }
            }
        }
        return all;
    }

    /// <summary>"\"C:\App\app.exe\",0" or "C:\App\uninst.exe /S" → C:\App\app.exe</summary>
    private static string? ExeOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = Environment.ExpandEnvironmentVariables(value.Trim());
        string path;
        if (v.StartsWith('"'))
        {
            int end = v.IndexOf('"', 1);
            if (end < 0) return null;
            path = v[1..end];
        }
        else
        {
            var m = Regex.Match(v, @"^(.+?\.(exe|ico))", RegexOptions.IgnoreCase);
            path = m.Success ? m.Groups[1].Value : v.Split(',')[0];
        }
        path = path.Trim();
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    /// <summary>Adds a program's own folder; shared ones (Program Files, Windows, a drive root…) would match too much.</summary>
    private static void AddDir(List<string> dirs, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        dir = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')).TrimEnd('\\');
        if (!Path.IsPathFullyQualified(dir) || IsShared(dir)) return;
        if (!dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) dirs.Add(dir);
    }

    private static readonly Lazy<HashSet<string>> Shared = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86,
                     Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
                 })
        {
            var p = Environment.GetFolderPath(f);
            if (p.Length > 0) set.Add(p.TrimEnd('\\'));
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        set.Add(Path.Combine(local, "Programs"));
        set.Add(Path.Combine(local, "Microsoft"));
        set.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"));
        return set;
    });

    private static bool IsShared(string dir)
    {
        var root = Path.GetPathRoot(dir)?.TrimEnd('\\');
        if (string.Equals(root, dir, StringComparison.OrdinalIgnoreCase)) return true;
        if (Shared.Value.Contains(dir)) return true;
        // a folder right under a shared one is fine ("C:\Program Files\App"); the shared one itself is not
        return dir.Contains(@"\Package Cache", StringComparison.OrdinalIgnoreCase) ||
               dir.EndsWith(@"\Common Files", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree, int filter, SafeWaitHandle ev, bool async);
}
