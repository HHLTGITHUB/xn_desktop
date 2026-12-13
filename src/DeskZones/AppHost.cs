using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using DeskZones.Models;
using DeskZones.Native;
using DeskZones.Services;
using DeskZones.UI;

namespace DeskZones;

/// <summary>App-wide state: the zone windows, scenes, edit mode, search.</summary>
public static class AppHost
{
    public static readonly List<ZoneWindow> Zones = new();
    public static bool EditMode { get; private set; }
    public static event Action? EditModeChanged;

    /// <summary>Scenes were added, removed, renamed or switched.</summary>
    public static event Action? ScenesChanged;

    /// <summary>"Hide all zones" is on.</summary>
    public static bool ZonesHidden { get; private set; }

    private static SearchWindow? _search;
    private static SearchPill? _pill;
    private static DispatcherTimer? _displayTimer;

    public static void ShowAll()
    {
        if (ConfigStore.IsFirstRun || ConfigStore.Config.Zones.Count == 0) CreateDefaultZones();
        OpenSceneZones();
        SetPillVisible(ConfigStore.Config.ShowSearchPill);
        ApplyDesktopIcons();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(OnDisplaysChanged);
    }

    /// <summary>Opens the active scene's zones; they fade in together once all are drawn.</summary>
    private static void OpenSceneZones(Action? alongside = null)
    {
        ZoneWindow.HoldReveal = true;
        try
        {
            foreach (var z in ConfigStore.Config.Zones) OpenZone(z);
        }
        finally
        {
            ZoneWindow.HoldReveal = false;
        }
        ZoneWindow.RevealWhenReady(alongside);
    }

    private static ZoneWindow OpenZone(ZoneConfig z)
    {
        var w = new ZoneWindow(z);
        Zones.Add(w);
        w.Closed += (_, _) => Zones.Remove(w);
        w.Show();
        return w;
    }

    private static void CreateDefaultZones()
    {
        var wa = SystemParameters.WorkArea;
        double w = 380, h = 250, gap = 16;
        double x = wa.Right - w - 28, y = wa.Top + 28;
        string[] names = { "常用", "工作", "文档" };
        for (int i = 0; i < names.Length; i++)
        {
            ConfigStore.Config.Zones.Add(new ZoneConfig
            {
                Name = names[i],
                Left = x,
                Top = y + i * (h + gap),
                Width = w,
                Height = h,
            });
        }
        ConfigStore.SaveNow();
    }

    /// <summary>The one zone being edited (from its own menu), or null when every zone is (from the tray).</summary>
    public static UI.ZoneWindow? EditOnly { get; private set; }

    /// <summary>All zones in edit mode, so the search bar can be moved too.</summary>
    public static bool EditingAll => EditMode && EditOnly == null;

    public static bool IsEditing(UI.ZoneWindow zone) => EditMode && (EditOnly == null || EditOnly == zone);

    /// <param name="only">the zone to edit on its own; null edits every zone</param>
    public static void SetEditMode(bool on, UI.ZoneWindow? only = null)
    {
        if (!on) only = null;
        if (EditMode == on && EditOnly == only) return;
        EditMode = on;
        EditOnly = only;
        EditModeChanged?.Invoke();
    }

    // ───────────────────────── zones ─────────────────────────

    /// <param name="folder">null = shortcut zone; a path = folder zone showing that folder</param>
    public static void CreateZone(string? folder = null)
    {
        ShowZonesIfHidden();
        var wa = SystemParameters.WorkArea;
        var z = new ZoneConfig
        {
            Name = folder != null ? FolderName(folder) : "新分区",
            FolderPath = folder,
            Left = wa.Left + (wa.Width - 360) / 2,
            Top = wa.Top + (wa.Height - 260) / 2,
        };
        ConfigStore.Config.Zones.Add(z);
        ConfigStore.SaveSoon();
        var w = OpenZone(z);
        if (folder == null) w.BeginRename();
    }

    public static string? PickFolder(string? initial = null)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要显示在分区里的文件夹" };
        if (initial != null && System.IO.Directory.Exists(initial)) dlg.InitialDirectory = initial;
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    private static string FolderName(string folder) =>
        new System.IO.DirectoryInfo(folder).Name is { Length: > 0 } n ? n : folder;

    public static void CreateZoneNear(ZoneWindow anchor, string? folder)
    {
        var r = anchor.ScreenRect;
        var mon = Monitors.For(r);
        int gap = (int)Math.Round(12 * mon.Scale);
        const double height = 220;
        int hPx = (int)(height * mon.Scale);
        var z = new ZoneConfig
        {
            Name = folder != null ? FolderName(folder) : "新分区",
            FolderPath = folder,
            Width = anchor.Width,
            Height = height,
            // prefer directly below the anchor, else to its left
            ScreenX = r.Left,
            ScreenY = r.Bottom + gap,
        };
        if (z.ScreenY + hPx > mon.Work.Bottom)
        {
            z.ScreenY = r.Top;
            z.ScreenX = Math.Max(mon.Work.Left + gap, r.Left - r.Width - gap);
        }
        ConfigStore.Config.Zones.Add(z);
        ConfigStore.SaveSoon();
        var w = OpenZone(z);
        if (folder == null) w.BeginRename();
    }

    public static void DeleteZone(ZoneWindow w)
    {
        if (w.IsFolder)
        {
            var answer = MessageBox.Show(
                $"删除分区「{w.Zone.Name}」？\n只是不再在桌面上显示，文件夹 {w.Zone.FolderPath} 和里面的文件都不受影响。",
                "小年桌面", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
            Backup.Snapshot($"删除分区「{w.Zone.Name}」前");
            ConfigStore.Config.Zones.Remove(w.Zone);
            ConfigStore.SaveSoon();
            w.CloseAnimated();
            return;
        }
        if (w.Zone.Items.Count > 0)
        {
            var answer = MessageBox.Show(
                $"删除分区「{w.Zone.Name}」？\n里面的 {w.Zone.Items.Count} 个图标会一起移除（原文件不受影响）。\n删除前会自动存一份快照，可以在设置 → 备份里恢复。",
                "小年桌面", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
        }
        Backup.Snapshot($"删除分区「{w.Zone.Name}」前");
        ConfigStore.Config.Zones.Remove(w.Zone);
        ZoneFiles.PutBackAll(w.Zone.Items);
        foreach (var it in w.Zone.Items) ShortcutStore.Release(it.Path);
        ConfigStore.SaveSoon();
        w.CloseAnimated();
    }

    public static ZoneWindow? ZoneAt(Point screenPx, ZoneWindow? except = null) =>
        Zones.FirstOrDefault(z => z != except && !z.Zone.Collapsed && z.ContainsScreenPoint(screenPx));

    // ───────────────────────── hide / show all ─────────────────────────

    public static void ToggleZonesVisible()
    {
        ZonesHidden = !ZonesHidden;
        if (ZonesHidden)
        {
            SetEditMode(false);
            foreach (var z in Zones) z.HideAnimated();
            Hud.Show("分区已隐藏", HintFor(ConfigStore.Config.ToggleZonesHotkey, "再按一次显示"));
        }
        else
        {
            foreach (var z in Zones) z.ShowAnimated();
        }
    }

    private static void ShowZonesIfHidden()
    {
        if (ZonesHidden) ToggleZonesVisible();
    }

    private static string? HintFor(string? gesture, string text) =>
        string.IsNullOrEmpty(gesture) ? null : $"{Hotkeys.Display(gesture)} {text}";

    // ───────────────────────── scenes ─────────────────────────

    public static void SwitchScene(string id)
    {
        var cfg = ConfigStore.Config;
        var scene = cfg.Scenes.FirstOrDefault(s => s.Id == id);
        if (scene == null) return;
        if (cfg.ActiveSceneId == id)
        {
            ShowZonesIfHidden();
            Hud.Show(scene.Name, "当前场景");
            return;
        }
        SetEditMode(false);
        ZonesHidden = false;
        Backup.Snapshot("切换场景前");
        cfg.ActiveSceneId = id;
        ConfigStore.SaveSoon();

        // The new zones are drawn out of sight first (the old ones stay put meanwhile), then the two
        // sets cross-fade. A newer switch before that closes the unseen zones right away.
        foreach (var z in Zones.Where(z => !z.IsRevealed).ToList()) z.CloseAnimated(); // an unfinished switch
        var old = Zones.ToList();
        OpenSceneZones(alongside: () =>
        {
            foreach (var z in old) z.CloseAnimated();
            ApplyDesktopIcons();
        });
        Hud.Show(scene.Name, HintFor(scene.Hotkey, "切换到这个场景") ?? "已切换场景");
        ScenesChanged?.Invoke();
    }

    /// <param name="copyCurrent">true = start from a copy of the active scene's zones</param>
    public static SceneConfig AddScene(string name, bool copyCurrent)
    {
        var cfg = ConfigStore.Config;
        var scene = new SceneConfig { Name = name, Hotkey = Hotkeys.NextSceneGesture() };
        if (copyCurrent)
        {
            var src = cfg.ActiveScene;
            scene.HideDesktopIcons = src.HideDesktopIcons;
            var json = JsonSerializer.Serialize(src.Zones, ConfigStore.Options);
            scene.Zones = JsonSerializer.Deserialize<List<ZoneConfig>>(json, ConfigStore.Options) ?? new();
            foreach (var z in scene.Zones)
            {
                z.Id = Guid.NewGuid().ToString("N");
                // the copy must not tidy the desktop twice; rules stay with the original
                z.AutoTidyExtensions = new();
                foreach (var it in z.Items) it.Id = Guid.NewGuid().ToString("N");
            }
        }
        cfg.Scenes.Add(scene);
        ConfigStore.SaveNow();
        Hotkeys.ApplyAll();
        ScenesChanged?.Invoke();
        return scene;
    }

    public static void RenameScene(SceneConfig scene, string name)
    {
        if (name.Trim().Length == 0) return;
        scene.Name = name.Trim();
        ConfigStore.SaveSoon();
        ScenesChanged?.Invoke();
    }

    public static bool DeleteScene(SceneConfig scene)
    {
        var cfg = ConfigStore.Config;
        if (cfg.Scenes.Count <= 1) return false;
        Backup.Snapshot($"删除场景「{scene.Name}」前");
        if (cfg.ActiveSceneId == scene.Id)
            SwitchScene(cfg.Scenes.First(s => s != scene).Id);
        cfg.Scenes.Remove(scene);
        foreach (var it in scene.Zones.SelectMany(z => z.Items)) ShortcutStore.Release(it.Path);
        ConfigStore.SaveNow();
        Hotkeys.ApplyAll();
        ScenesChanged?.Invoke();
        return true;
    }

    public static void SetSceneHidesIcons(SceneConfig scene, bool hide)
    {
        scene.HideDesktopIcons = hide;
        ConfigStore.SaveSoon();
        if (scene == ConfigStore.Config.ActiveScene) ApplyDesktopIcons();
    }

    /// <summary>
    /// Hides the system desktop icons for scenes that ask for it, and shows them again only if we
    /// were the ones who hid them (a user who hides icons themselves keeps that).
    /// </summary>
    public static void ApplyDesktopIcons()
    {
        var cfg = ConfigStore.Config;
        if (cfg.ActiveScene.HideDesktopIcons)
        {
            if (DesktopIcons.AreVisible == true)
            {
                DesktopIcons.SetVisible(false);
                cfg.IconsHiddenByApp = true;
                ConfigStore.SaveSoon();
            }
        }
        else if (cfg.IconsHiddenByApp)
        {
            DesktopIcons.SetVisible(true);
            cfg.IconsHiddenByApp = false;
            ConfigStore.SaveSoon();
        }
    }

    /// <summary>On exit: leave the desktop the way Windows had it.</summary>
    public static void RestoreDesktopIcons()
    {
        var cfg = ConfigStore.Config;
        if (!cfg.IconsHiddenByApp) return;
        DesktopIcons.SetVisible(true);
        cfg.IconsHiddenByApp = false;
    }

    // ───────────────────────── restore / import ─────────────────────────

    /// <summary>Swaps in a whole configuration: zones, scenes, hotkeys, search programs.</summary>
    public static void ReplaceConfig(AppConfig cfg)
    {
        SetEditMode(false);
        ZonesHidden = false;
        foreach (var z in Zones.ToList()) z.Close();
        bool iconsHidden = ConfigStore.Config.IconsHiddenByApp;
        cfg.IconsHiddenByApp = iconsHidden; // that is a fact about this desktop, not about the backup
        ConfigStore.Replace(cfg);
        OpenSceneZones();
        ApplyDesktopIcons();
        SetPillVisible(cfg.ShowSearchPill);
        Hotkeys.ApplyAll();
        _ = ProgramIndex.RebuildAsync();
        ScenesChanged?.Invoke();
    }

    // ───────────────────────── monitors ─────────────────────────

    /// <summary>A monitor was plugged in or out, or scaling changed: put every zone where it belongs.</summary>
    private static void OnDisplaysChanged()
    {
        // Windows sends several of these while it reconfigures; act once things settle
        _displayTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _displayTimer.Stop();
        _displayTimer.Tick -= DisplayTick;
        _displayTimer.Tick += DisplayTick;
        _displayTimer.Start();
    }

    private static void DisplayTick(object? sender, EventArgs e)
    {
        _displayTimer!.Stop();
        int parked = 0;
        foreach (var z in Zones)
        {
            z.PlaceOnScreen(parked);
            if (z.IsDisplaced) parked++;
        }
    }

    // ───────────────────────── search ─────────────────────────

    public static void OpenSearch()
    {
        _search ??= new SearchWindow();
        _search.Toggle();
    }

    public static void SetPillVisible(bool visible)
    {
        ConfigStore.Config.ShowSearchPill = visible;
        if (visible)
        {
            _pill ??= new SearchPill();
            _pill.Show();
        }
        else
        {
            _pill?.Hide();
        }
    }
}
