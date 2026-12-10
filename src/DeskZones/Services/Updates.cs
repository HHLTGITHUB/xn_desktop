using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;

namespace DeskZones.Services;

/// <summary>
/// Looks for a newer release on GitHub: once a day when allowed in the settings, or when asked.
/// Only the public "latest release" address is fetched; nothing about the user is sent.
/// </summary>
public static class Updates
{
    public const string ReleasesPage = "https://github.com/HHLTGITHUB/xn_desktop/releases";
    private const string LatestApi = "https://api.github.com/repos/HHLTGITHUB/xn_desktop/releases/latest";

    public sealed record Release(Version Version, string Tag, string Url);

    public static Version Current { get; } =
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(1, 0, 0);

    public static string CurrentText => $"v{Current.Major}.{Current.Minor}.{Current.Build}";

    /// <summary>The newer release found by the last check, if any (the tray menu offers it).</summary>
    public static Release? Available { get; private set; }

    /// <summary>A newer release turned up: (release, found by the daily check rather than by the user).</summary>
    public static event Action<Release>? Found;

    private static DispatcherTimer? _timer;

    /// <summary>Daily check, a minute after startup and then every few hours if a day has passed.</summary>
    public static void Start()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = TimeSpan.FromHours(3);
            var cfg = ConfigStore.Config;
            if (!cfg.CheckForUpdates) return;
            if (cfg.LastUpdateCheck is DateTime last && DateTime.UtcNow - last < TimeSpan.FromHours(23)) return;
            var r = await CheckAsync();
            if (r != null && r.Tag != cfg.NotifiedUpdate)
            {
                cfg.NotifiedUpdate = r.Tag; // one notice per version
                ConfigStore.SaveSoon();
                Found?.Invoke(r);
            }
        };
        _timer.Start();
    }

    /// <summary>Null when there is nothing newer; throws when GitHub can't be reached.</summary>
    public static async Task<Release?> CheckNowAsync()
    {
        var latest = await FetchLatestAsync();
        ConfigStore.Config.LastUpdateCheck = DateTime.UtcNow;
        ConfigStore.SaveSoon();
        Available = latest.Version > Current ? latest : null;
        return Available;
    }

    private static async Task<Release?> CheckAsync()
    {
        try
        {
            return await CheckNowAsync();
        }
        catch
        {
            return null; // offline: try again later
        }
    }

    private static async Task<Release> FetchLatestAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"xn_desktop/{Current}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var doc = JsonDocument.Parse(await http.GetStringAsync(LatestApi));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var url = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? ReleasesPage : ReleasesPage;
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) throw new FormatException("版本号无法识别：" + tag);
        return new Release(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), tag, url);
    }
}
