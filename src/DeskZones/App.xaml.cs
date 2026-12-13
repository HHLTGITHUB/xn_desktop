using System.IO;
using System.Windows;
using System.Windows.Media;
using DeskZones.Services;
using DeskZones.UI;

namespace DeskZones;

public partial class App : Application
{
    private const string InstanceName = "DeskZones.SingleInstance";
    // a second launch passes its request to the running copy through one of these
    private const string ShowSearchEvent = "DeskZones.ShowSearch";
    private const string ShowSettingsEvent = "DeskZones.ShowSettings";
    private const string ExitEvent = "DeskZones.Exit";

    private Mutex? _mutex;
    private TrayIcon? _tray;
    private bool _isPrimary; // only the resident instance may write config.json

    protected override void OnStartup(StartupEventArgs e)
    {
        // Child process that scans installed programs and exits (see ProgramIndex).
        if (e.Args.Length == 2 && e.Args[0] == ProgramIndex.BuildArg)
        {
            ConfigStore.Load();
            Shutdown(ProgramIndex.RunBuilder(e.Args[1]));
            return;
        }

        // A second launch opens search in the running copy (or settings: --settings, or quits it: --exit).
        _mutex = new Mutex(true, InstanceName, out var first);
        if (!first)
        {
            var name = e.Args.Contains("--exit") ? ExitEvent : e.Args.Contains("--settings") ? ShowSettingsEvent : ShowSearchEvent;
            try { EventWaitHandle.OpenExisting(name).Set(); } catch { }
            Shutdown();
            return;
        }
        if (e.Args.Contains("--exit"))
        {
            Shutdown(); // nothing running to quit
            return;
        }
        _isPrimary = true;
        Listen(ShowSearchEvent, AppHost.OpenSearch);
        Listen(ShowSettingsEvent, () => SettingsWindow.Open());
        Listen(ExitEvent, Shutdown);

        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            args.Handled = true;
        };

        base.OnStartup(e);
        WallpaperGlass.Rebuild(); // in the background while the zones are built
        ConfigStore.Load();
        // The CPU draws the zones by default: memory stays ~100 MB lower. Drawing with the GPU makes busy
        // animations (edit-mode wobble, collapsing) about 3x smoother; it is a setting, applied at startup.
        var gpu = Environment.GetEnvironmentVariable("DESKZONES_GPU") is { Length: > 0 } env ? env == "1" : ConfigStore.Config.UseGpu;
        if (!gpu)
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        ApplyTheme();
        Theme.Changed += ApplyTheme;

        ZoneWindow.PrefetchImages(ConfigStore.Config.Zones);
        AppHost.ShowAll();
        ProgramIndex.LoadCache();
        _ = ProgramIndex.RebuildAsync();
        Hotkeys.ApplyAll();
        _tray = new TrayIcon();
        AutoTidy.Start();
        Backup.StartDaily();
        Updates.Start();
        if (ConfigStore.Config.TrayFlashDot) TrayFlash.Start();
        UninstallWatcher.Start();
        UninstallWatcher.Uninstalled += programs =>
        {
            foreach (var z in AppHost.Zones.ToList()) z.RemoveUninstalled(programs);
        };
        ShellItems.WatchRecycleBin(() => ConfigStore.Config.Zones.Any(z => z.Items.Any(i => i.Path == ShellItems.RecycleBin)));
        IconLoader.Changed += path =>
        {
            foreach (var z in AppHost.Zones) z.RefreshIcons(path); // a program shipped a new icon
        };
        ShellItems.RecycleBinChanged += () =>
        {
            foreach (var z in AppHost.Zones) z.RefreshIcons(ShellItems.RecycleBin);
        };
        if (Hotkeys.Failed.Count > 0)
            Hud.Show("有快捷键被其他程序占用", string.Join("、", Hotkeys.Failed.Select(Hotkeys.Display)) + " · 可在设置里更换");

        if (Environment.GetEnvironmentVariable("DESKZONES_DIAG") == "1")
        {
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                long before = GC.GetTotalMemory(false);
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                long after = GC.GetTotalMemory(true);
                var info = GC.GetGCMemoryInfo();
                var proc = System.Diagnostics.Process.GetCurrentProcess();
                File.AppendAllText(Path.Combine(ConfigStore.DataDir, "diag.log"),
                    $"managed before={before >> 20}MB after={after >> 20}MB committed={info.TotalCommittedBytes >> 20}MB " +
                    $"private={proc.PrivateMemorySize64 >> 20}MB ws={proc.WorkingSet64 >> 20}MB\n");
            };
            t.Start();
        }
    }

    private void Listen(string name, Action action)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        new Thread(() =>
        {
            while (ev.WaitOne()) Dispatcher.BeginInvoke(action);
        }) { IsBackground = true }.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_isPrimary)
        {
            try { AppHost.RestoreDesktopIcons(); } catch (Exception ex) { Log(ex); }
            try { ConfigStore.SaveNow(); } catch (Exception ex) { Log(ex); }
            Hotkeys.Dispose();
        }
        AutoTidy.Stop();
        _tray?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Menu / field brushes used by the shared styles.</summary>
    private void ApplyTheme()
    {
        var dark = Theme.IsDark;
        Resources["MenuBg"] = Theme.Brush(dark ? Color.FromArgb(0xF5, 0x2C, 0x2C, 0x2E) : Color.FromArgb(0xF7, 0xFA, 0xFA, 0xFC));
        Resources["MenuFg"] = Theme.Brush(Theme.Text);
        Resources["MenuSubFg"] = Theme.Brush(Theme.SubText);
        Resources["MenuHover"] = Theme.Brush(Theme.Accent);
        Resources["MenuBorder"] = Theme.Brush(Theme.Hairline);
        Resources["FieldBg"] = Theme.Brush(dark ? Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0x00, 0x00, 0x00));
        Resources["AccentBrush"] = Theme.Brush(Theme.Accent);
        Resources["SegmentOn"] = Theme.Brush(dark ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    }

    private static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.DataDir);
            File.AppendAllText(Path.Combine(ConfigStore.DataDir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch
        {
            // nothing else to do
        }
    }
}
