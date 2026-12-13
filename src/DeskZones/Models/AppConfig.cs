using System.Text.Json.Serialization;

namespace DeskZones.Models;

public class AppConfig
{
    public int Version { get; set; } = 2;

    /// <summary>Each scene is a whole set of zones; only the active one is on the desktop.</summary>
    public List<SceneConfig> Scenes { get; set; } = new();
    public string? ActiveSceneId { get; set; }

    /// <summary>v1 kept one list of zones at the top level; read once and moved into a scene.</summary>
    [JsonPropertyName("Zones")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ZoneConfig>? LegacyZones { get; set; }

    [JsonIgnore]
    public SceneConfig ActiveScene
    {
        get
        {
            if (Scenes.Count == 0) Scenes.Add(new SceneConfig { Name = "默认", Hotkey = "Ctrl+Alt+D1" });
            var s = Scenes.FirstOrDefault(x => x.Id == ActiveSceneId);
            if (s == null)
            {
                s = Scenes[0];
                ActiveSceneId = s.Id;
            }
            return s;
        }
    }

    /// <summary>The zones of the active scene.</summary>
    [JsonIgnore]
    public List<ZoneConfig> Zones => ActiveScene.Zones;

    /// <summary>Programs the user added to search by hand.</summary>
    public List<ManualProgram> ManualPrograms { get; set; } = new();

    /// <summary>Launch counts keyed by lower-case launch path; drives search ranking and "sort by use".</summary>
    public Dictionary<string, int> LaunchCounts { get; set; } = new();

    /// <summary>
    /// Extensions (".txt") that may be dropped into shortcut zones. Such a file moves into the zone
    /// (Documents\小年桌面) instead of staying on the desktop. Other documents are refused there.
    /// </summary>
    public List<string> ShortcutZoneFileTypes { get; set; } = new();

    /// <summary>
    /// When a program is uninstalled (its entry leaves Windows' installed-programs list and its files are
    /// gone), its icons leave the shortcut zones, with an undo.
    /// </summary>
    public bool RemoveIconsOnUninstall { get; set; } = true;

    /// <summary>Look for a newer release on GitHub once a day.</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTime? LastUpdateCheck { get; set; }
    /// <summary>The release tag the user was last told about, so each version is announced once.</summary>
    public string? NotifiedUpdate { get; set; }

    /// <summary>A blinking dot after a zone's title while a program in it blinks its tray icon.</summary>
    public bool TrayFlashDot { get; set; } = true;
    /// <summary>Daily snapshots and the ones taken before deleting, switching or restoring. Manual ones always work.</summary>
    public bool AutoSnapshot { get; set; } = true;

    /// <summary>Draw with the GPU: smoother busy animations, ~100 MB more memory. Applied at startup.</summary>
    public bool UseGpu { get; set; }

    public bool SingleClickLaunch { get; set; }
    public bool ShowSearchPill { get; set; } = true;
    public double? SearchPillLeft { get; set; }
    public double? SearchPillTop { get; set; }

    /// <summary>"DoubleCtrl", a gesture such as "Alt+Space", or "" for none.</summary>
    public string SearchHotkey { get; set; } = Hotkeys.DoubleCtrl;

    /// <summary>Hides / shows every zone. Null = not set.</summary>
    public string? ToggleZonesHotkey { get; set; }

    /// <summary>We hid the system desktop icons for a scene; show them again when that ends or the app exits.</summary>
    public bool IconsHiddenByApp { get; set; }

    public void Migrate()
    {
        if (LegacyZones != null)
        {
            if (Scenes.Count == 0)
                Scenes.Add(new SceneConfig { Name = "默认", Hotkey = "Ctrl+Alt+D1", Zones = LegacyZones });
            LegacyZones = null;
        }
        _ = ActiveScene;
        Version = 2;
    }

    /// <summary>Names of the hotkey constants, kept here so the model has no UI dependency.</summary>
    public static class Hotkeys
    {
        public const string DoubleCtrl = "DoubleCtrl";
    }
}

public class SceneConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新场景";
    /// <summary>Gesture such as "Ctrl+Alt+D1"; null = none.</summary>
    public string? Hotkey { get; set; }
    /// <summary>Hide the system desktop icons while this scene is active.</summary>
    public bool HideDesktopIcons { get; set; }
    public List<ZoneConfig> Zones { get; set; } = new();
}

public class ZoneConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新分区";
    /// <summary>DIPs of the primary screen (v1). Superseded by ScreenX/ScreenY once known.</summary>
    public double Left { get; set; }
    public double Top { get; set; }
    /// <summary>DIPs of whatever monitor the zone is on.</summary>
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 260;

    /// <summary>Top-left in physical screen pixels: unambiguous across monitors with different scaling.</summary>
    public int? ScreenX { get; set; }
    public int? ScreenY { get; set; }

    public string? BackgroundImage { get; set; }
    /// <summary>0..1, opacity of the background picture.</summary>
    public double ImageOpacity { get; set; } = 0.45;
    /// <summary>0..1, opacity of the frosted tint layer.</summary>
    public double TintOpacity { get; set; } = 0.38;

    public bool Collapsed { get; set; }

    /// <summary>Columns the items' Col/Row were laid out for; when the zone's width changes they re-flow.</summary>
    public int? GridCols { get; set; }

    /// <summary>Locked zones cannot be moved or resized. Off by default.</summary>
    public bool Locked { get; set; }

    public List<ZoneItem> Items { get; set; } = new();

    /// <summary>
    /// Set = folder zone: shows the folder's contents live, and files dropped in really move there.
    /// Null = shortcut zone.
    /// </summary>
    public string? FolderPath { get; set; }

    /// <summary>Folder zones only: extensions (".pdf") that new desktop files are moved here by.</summary>
    public List<string> AutoTidyExtensions { get; set; } = new();

    /// <summary>Folder zones only: whether new desktop files are moved here on their own. The list stays when off.</summary>
    public bool AutoTidyEnabled { get; set; } = true;
}

public class ZoneItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>What gets launched: a file/folder path, a copied .lnk, or shell:AppsFolder\AUMID.</summary>
    public string Path { get; set; } = "";
    public int Col { get; set; }
    public int Row { get; set; }

    /// <summary>A document moved into a shortcut zone: its original path, where removing it puts it back.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MovedFrom { get; set; }
}

public class ManualProgram
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}
