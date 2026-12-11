using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Threading;
using DeskZones.Models;

namespace DeskZones.Services;

public static class ConfigStore
{
    /// <summary>%APPDATA%\DeskZones, or DESKZONES_DATA (tests run against a throw-away copy).</summary>
    public static readonly string DataDir =
        Environment.GetEnvironmentVariable("DESKZONES_DATA") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskZones");

    private static readonly string ConfigPath = Path.Combine(DataDir, "config.json");

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static DispatcherTimer? _timer;

    public static AppConfig Config { get; private set; } = new();

    public static bool IsFirstRun { get; private set; }

    public static void Load()
    {
        Directory.CreateDirectory(DataDir);
        IsFirstRun = !File.Exists(ConfigPath);
        if (IsFirstRun)
        {
            Config.Migrate();
            return;
        }

        foreach (var path in new[] { ConfigPath, ConfigPath + ".bak" })
        {
            try
            {
                var loaded = Deserialize(File.ReadAllText(path));
                if (loaded != null)
                {
                    Config = loaded;
                    return;
                }
            }
            catch
            {
                // fall through to the backup copy
            }
        }
        Config.Migrate();
    }

    public static string Serialize(AppConfig c) => JsonSerializer.Serialize(c, Options);

    public static AppConfig? Deserialize(string json)
    {
        var c = JsonSerializer.Deserialize<AppConfig>(json, Options);
        c?.Migrate();
        return c;
    }

    /// <summary>Swap in a whole configuration (restore / import) and write it at once.</summary>
    public static void Replace(AppConfig c)
    {
        c.Migrate();
        Config = c;
        SaveNow();
    }

    /// <summary>Raised (UI thread) whenever something asks for a save, i.e. the zones changed.</summary>
    public static event Action? Changed;

    /// <summary>Debounced save, so dragging a zone does not hit the disk on every frame.</summary>
    public static void SaveSoon()
    {
        Changed?.Invoke();
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _timer.Tick += (_, _) => SaveNow();
        }
        _timer.Stop();
        _timer.Start();
    }

    public static void SaveNow()
    {
        _timer?.Stop();
        Directory.CreateDirectory(DataDir);
        var json = Serialize(Config);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(ConfigPath))
            File.Replace(tmp, ConfigPath, ConfigPath + ".bak");
        else
            File.Move(tmp, ConfigPath);
    }
}
