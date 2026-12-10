using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DeskZones.Services;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DeskZones.UI;

/// <summary>Tray icon with a WPF menu (so it matches the rest of the app instead of a WinForms strip).</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Window _menuHost;

    public TrayIcon()
    {
        _icon = new Forms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "小年桌面 · 双击 Ctrl 搜索",
            Visible = true,
        };
        _icon.BalloonTipClicked += (_, _) => _balloonClick?.Invoke();
        Updates.Found += r => ShowBalloon($"小年桌面有新版本 {r.Tag}", "点这里打开下载页面", () => Launcher.OpenUrl(r.Url));
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) AppHost.OpenSearch();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };

        // An invisible window that owns the menu, so clicking elsewhere closes it.
        _menuHost = new Window
        {
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            Width = 0,
            Height = 0,
            Left = -10000,
            Top = -10000,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
        };
    }

    private Action? _balloonClick;

    public void ShowBalloon(string title, string text, Action? onClick)
    {
        _balloonClick = onClick;
        _icon.ShowBalloonTip(8000, title, text, Forms.ToolTipIcon.None);
    }

    private void ShowMenu()
    {
        var cfg = ConfigStore.Config;
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        if (Updates.Available is { } update)
        {
            menu.Items.Add(Item($"下载新版本 {update.Tag}…", () => Launcher.OpenUrl(update.Url)));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Item("搜索程序", AppHost.OpenSearch, gesture: Hotkeys.Display(cfg.SearchHotkey) is var g && g != "未设置" ? g : null));

        var scenes = new MenuItem { Header = "场景" };
        foreach (var s in cfg.Scenes)
        {
            var id = s.Id;
            var m = Item(s.Name, () => AppHost.SwitchScene(id), gesture: string.IsNullOrEmpty(s.Hotkey) ? null : Hotkeys.Display(s.Hotkey));
            m.IsChecked = s.Id == cfg.ActiveSceneId;
            scenes.Items.Add(m);
        }
        scenes.Items.Add(new Separator());
        scenes.Items.Add(Item("管理场景…", () => SettingsWindow.Open(SettingsWindow.Page.Scenes)));
        menu.Items.Add(scenes);

        menu.Items.Add(Item(AppHost.ZonesHidden ? "显示所有分区" : "隐藏所有分区", AppHost.ToggleZonesVisible,
            gesture: string.IsNullOrEmpty(cfg.ToggleZonesHotkey) ? null : Hotkeys.Display(cfg.ToggleZonesHotkey)));
        menu.Items.Add(Item(AppHost.EditMode ? "完成编辑" : "编辑布局", () => AppHost.SetEditMode(!AppHost.EditMode)));
        var create = new MenuItem { Header = "新建分区" };
        create.Items.Add(Item("快捷方式分区", () => AppHost.CreateZone()));
        create.Items.Add(Item("文件夹分区…", () =>
        {
            var folder = AppHost.PickFolder();
            if (folder != null) AppHost.CreateZone(folder);
        }));
        menu.Items.Add(create);
        menu.Items.Add(new Separator());
        var tidy = Item("立即收纳桌面文件", () => AutoTidy.TidyNow());
        tidy.IsEnabled = AutoTidy.HasRules;
        tidy.ToolTip = AutoTidy.HasRules ? null : "先在文件夹分区的「外观和自动收纳」里设置规则";
        menu.Items.Add(tidy);
        var undo = Item("撤销上次收纳", () =>
        {
            if (AutoTidy.LastBatch is { } batch) AutoTidy.Undo(batch);
        });
        undo.IsEnabled = AutoTidy.LastBatch != null;
        menu.Items.Add(undo);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("添加程序到搜索…", AddToSearch));
        menu.Items.Add(Item("重建程序索引", () => _ = ProgramIndex.RebuildAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("设置…", () => SettingsWindow.Open()));
        menu.Items.Add(Item("备份与恢复…", () => SettingsWindow.Open(SettingsWindow.Page.Backup)));
        menu.Items.Add(Item("打开配置文件夹", () => Process.Start("explorer.exe", ConfigStore.DataDir)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("退出", () => Application.Current.Shutdown()));

        _menuHost.Show();
        _menuHost.Activate();
        menu.PlacementTarget = _menuHost;
        menu.Closed += (_, _) => _menuHost.Hide();
        menu.IsOpen = true;
    }
    private static void AddToSearch()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加程序到搜索",
            Multiselect = true,
            DereferenceLinks = false,
            Filter = "程序和快捷方式|*.exe;*.lnk;*.url;*.bat;*.cmd;*.appref-ms|所有文件|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FileNames) SearchWindow.AddManual(f);
    }

    private static MenuItem Item(string header, Action action, string? gesture = null)
    {
        var m = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        m.Click += (_, _) => action();
        return m;
    }

    /// <summary>The app icon (Assets\DeskZones.ico), at the size the tray uses on this screen.</summary>
    private static Drawing.Icon MakeIcon()
    {
        var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/DeskZones.ico"));
        using var stream = res!.Stream;
        return new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menuHost.Close();
    }
}
