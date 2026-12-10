using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DeskZones.Services;

public static class Launcher
{
    public const string AppsFolderPrefix = @"shell:AppsFolder\";

    /// <summary>A web page in the default browser (not counted as a program launch).</summary>
    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // no browser registered: nothing sensible to do
        }
    }

    public static void Launch(string path, bool asAdmin = false)
    {
        try
        {
            if (ShellItems.IsVirtual(path))
            {
                ShellItems.Open(path);
            }
            else if (path.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
            }
            else
            {
                var info = new ProcessStartInfo(path) { UseShellExecute = true };
                if (asAdmin) info.Verb = "runas";
                if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    info.WorkingDirectory = Path.GetDirectoryName(path) ?? "";
                Process.Start(info);
            }
            RecordUse(path);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // user cancelled the UAC prompt
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开：{path}\n\n{ex.Message}", "小年桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public static bool CanRunAsAdmin(string path) =>
        !path.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase));

    public static void OpenLocation(string path)
    {
        var target = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutStore.ResolveTarget(path) ?? path : path;
        if (File.Exists(target) || Directory.Exists(target))
            Process.Start("explorer.exe", $"/select,\"{target}\"");
        else if (path.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder") { UseShellExecute = true });
    }

    public static int UseCount(string path) =>
        ConfigStore.Config.LaunchCounts.TryGetValue(path.ToLowerInvariant(), out var n) ? n : 0;

    private static void RecordUse(string path)
    {
        var counts = ConfigStore.Config.LaunchCounts;
        var key = path.ToLowerInvariant();
        counts[key] = (counts.TryGetValue(key, out var n) ? n : 0) + 1;
        ConfigStore.SaveSoon();
    }
}
