using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DeskZones.Models;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>One place for app settings: general + shortcuts, scenes, backups.</summary>
public sealed class SettingsWindow : SheetWindow
{
    public enum Page { General, Scenes, Backup }

    private static SettingsWindow? _open;

    private readonly ContentControl _host = new() { MinHeight = 400 };
    private readonly RadioButton[] _tabs;
    private Page _page;

    public static void Open(Page page = Page.General)
    {
        if (_open == null)
        {
            _open = new SettingsWindow();
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        _open.ShowPage(page);
        _open.Activate();
    }

    private SettingsWindow() : base("小年桌面设置", 520)
    {
        Topmost = false;
        var bar = new UniformGrid { Rows = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        _tabs = new[] { Tab("通用", Page.General), Tab("场景", Page.Scenes), Tab("备份与恢复", Page.Backup) };
        foreach (var t in _tabs) bar.Children.Add(t);
        Body.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = (System.Windows.Media.Brush)Application.Current.Resources["FieldBg"],
            Padding = new Thickness(1),
            Child = bar,
            Margin = new Thickness(0, 0, 0, 6),
        });
        Body.Children.Add(_host);

        var done = MakeButton("完成", true);
        done.Click += (_, _) => Close();
        Body.Children.Add(ButtonRow(done));

        AppHost.ScenesChanged += OnScenesChanged;
        Hotkeys.Applied += OnHotkeysApplied;
        Closed += (_, _) =>
        {
            AppHost.ScenesChanged -= OnScenesChanged;
            Hotkeys.Applied -= OnHotkeysApplied;
        };
    }

    private RadioButton Tab(string text, Page page)
    {
        var r = new RadioButton { Content = text, Style = (Style)Application.Current.Resources["Segment"], GroupName = "tabs" };
        r.Checked += (_, _) => ShowPage(page);
        return r;
    }

    private void ShowPage(Page page)
    {
        _page = page;
        _tabs[(int)page].IsChecked = true;
        _host.Content = page switch
        {
            Page.Scenes => BuildScenes(),
            Page.Backup => BuildBackup(),
            _ => BuildGeneral(),
        };
    }

    private void OnScenesChanged()
    {
        if (_page == Page.Scenes) Dispatcher.BeginInvoke(() => ShowPage(Page.Scenes));
    }

    private void OnHotkeysApplied()
    {
        // refresh "占用" notes without rebuilding (that would kill a text box being edited)
        foreach (var box in FindBoxes(_host)) box.Refresh();
    }

    private static IEnumerable<HotkeyBox> FindBoxes(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is HotkeyBox b) yield return b;
            foreach (var inner in FindBoxes(child)) yield return inner;
        }
    }

    // ───────────────────────── general ─────────────────────────

    private UIElement BuildGeneral()
    {
        var cfg = ConfigStore.Config;
        var p = new StackPanel();
        p.Children.Add(Section("启动和外观"));
        p.Children.Add(Switch("开机自动启动", AutoStart.IsOn, AutoStart.Set));
        p.Children.Add(Switch("在桌面顶部显示搜索条", cfg.ShowSearchPill, v =>
        {
            AppHost.SetPillVisible(v);
            ConfigStore.SaveSoon();
        }));
        p.Children.Add(Switch("单击打开分区里的图标（默认双击）", cfg.SingleClickLaunch, v =>
        {
            cfg.SingleClickLaunch = v;
            ConfigStore.SaveSoon();
        }));
        p.Children.Add(Switch("程序托盘图标闪烁时，在它所在分区的标题旁闪红点", cfg.TrayFlashDot, v =>
        {
            cfg.TrayFlashDot = v;
            ConfigStore.SaveSoon();
            if (v) TrayFlash.Start();
            else TrayFlash.Stop();
        }, "比如微信、QQ 来新消息时。只认得出显示在任务栏上的托盘图标，收进 ^ 里的看不到（把它拖到任务栏上就行）。"));
        p.Children.Add(Switch("用显卡绘制动画", cfg.UseGpu, v =>
        {
            cfg.UseGpu = v;
            ConfigStore.SaveSoon();
        }, "默认用 CPU 绘制，内存占用最低。打开后编辑布局、折叠展开等动画更流畅，内存多占约 100 MB。重启小年桌面后生效。"));

        p.Children.Add(Section("快捷方式分区", "默认只放程序、快捷方式和文件夹，文档请拖到文件夹分区。\n\n" +
                                          "下面填的文件类型例外（例如 .txt .xlsx，用空格分开）：拖进快捷方式分区时文件会整个移进去，桌面上不再保留；从分区移除时放回原处。"));
        p.Children.Add(Switch("卸载程序时自动移除它的图标", cfg.RemoveIconsOnUninstall, v =>
        {
            cfg.RemoveIconsOnUninstall = v;
            ConfigStore.SaveSoon();
        }, "在「设置 → 应用」里卸载程序后，约一分钟内它在分区里的图标会被移除，底部可以撤销。程序更新不会触发。\n\n" +
           "免安装的绿色软件（直接删文件夹）不在 Windows 的已安装列表里，它们的图标只会变灰，可右键分区「清理失效图标」。"));
        var types = new TextBox
        {
            Text = string.Join(" ", cfg.ShortcutZoneFileTypes),
            Style = (Style)Application.Current.Resources["Field"],
            ToolTip = "用空格分隔，例如 .txt .xlsx；留空 = 不允许文档",
            Margin = new Thickness(0, 4, 0, 0),
        };
        types.TextChanged += (_, _) =>
        {
            cfg.ShortcutZoneFileTypes = ZoneSettingsWindow.ParseExtensions(types.Text);
            ConfigStore.SaveSoon();
        };
        var openStore = MakeButton("打开存放文件夹", false);
        openStore.Padding = new Thickness(10, 4, 10, 4);
        openStore.Margin = new Thickness(8, 4, 0, 0);
        openStore.VerticalAlignment = VerticalAlignment.Top;
        openStore.ToolTip = "移进快捷方式分区的文件存放在「文档\\小年桌面」";
        openStore.Click += (_, _) =>
        {
            Directory.CreateDirectory(ZoneFiles.Dir);
            Launcher.Launch(ZoneFiles.Dir);
        };
        var typesRow = new DockPanel();
        DockPanel.SetDock(openStore, Dock.Right);
        typesRow.Children.Add(openStore);
        typesRow.Children.Add(types);
        p.Children.Add(typesRow);

        p.Children.Add(Section("快捷键"));
        HotkeyBox? searchBox = null;
        searchBox = new HotkeyBox("search", () => cfg.SearchHotkey, g =>
        {
            cfg.SearchHotkey = g ?? "";
            ConfigStore.SaveSoon();
        }, "未设置（只能点搜索条）");
        var useDouble = MakeButton("用双击 Ctrl", false);
        useDouble.Padding = new Thickness(10, 4, 10, 4);
        useDouble.Margin = new Thickness(0, 0, 8, 0);
        useDouble.VerticalAlignment = VerticalAlignment.Top;
        void UpdateDouble() => useDouble.Visibility = cfg.SearchHotkey == AppConfig.Hotkeys.DoubleCtrl ? Visibility.Collapsed : Visibility.Visible;
        UpdateDouble();
        Hotkeys.Applied += UpdateDouble;
        Closed += (_, _) => Hotkeys.Applied -= UpdateDouble;
        useDouble.Click += (_, _) =>
        {
            cfg.SearchHotkey = AppConfig.Hotkeys.DoubleCtrl;
            ConfigStore.SaveSoon();
            Hotkeys.ApplyAll();
            searchBox.Refresh();
        };
        var searchRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        searchRight.Children.Add(useDouble);
        searchRight.Children.Add(searchBox);
        p.Children.Add(Row("打开程序搜索", searchRight));

        p.Children.Add(Row("隐藏 / 显示所有分区", new HotkeyBox("toggle", () => cfg.ToggleZonesHotkey, g =>
        {
            cfg.ToggleZonesHotkey = g;
            ConfigStore.SaveSoon();
        }), "每个场景的切换快捷键在「场景」里设置。快捷键对所有程序生效，被别的软件占用时会提示。"));

        p.Children.Add(Section("更新"));
        var status = new TextBlock
        {
            Text = $"当前版本 {Updates.CurrentText}",
            FontSize = 13,
            Foreground = Theme.Brush(Theme.Text),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var check = MakeButton("检查更新", false);
        check.Padding = new Thickness(12, 4, 12, 4);
        check.Margin = new Thickness(12, 0, 0, 0);
        var download = MakeButton("前往下载", true);
        download.Padding = new Thickness(12, 4, 12, 4);
        download.Margin = new Thickness(8, 0, 0, 0);
        download.Visibility = Visibility.Collapsed;
        Updates.Release? found = null;
        download.Click += (_, _) =>
        {
            if (found != null) Launcher.OpenUrl(found.Url);
        };
        void ShowFound(Updates.Release r)
        {
            found = r;
            status.Text = $"当前版本 {Updates.CurrentText} · 有新版本 {r.Tag}";
            download.Visibility = Visibility.Visible;
        }
        if (Updates.Available is { } known) ShowFound(known);
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            status.Text = "正在检查…";
            try
            {
                if (await Updates.CheckNowAsync() is { } r) ShowFound(r);
                else status.Text = $"当前版本 {Updates.CurrentText} · 已是最新";
            }
            catch
            {
                status.Text = $"当前版本 {Updates.CurrentText} · 连不上 GitHub，稍后再试";
            }
            check.IsEnabled = true;
        };
        var updateRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(check);
        buttons.Children.Add(download);
        DockPanel.SetDock(buttons, Dock.Right);
        updateRow.Children.Add(buttons);
        updateRow.Children.Add(status);
        p.Children.Add(updateRow);
        p.Children.Add(Switch("每天自动检查一次（只访问 GitHub 上的版本信息）", cfg.CheckForUpdates, v =>
        {
            cfg.CheckForUpdates = v;
            ConfigStore.SaveSoon();
        }));
        return p;
    }

    // ───────────────────────── scenes ─────────────────────────

    private UIElement BuildScenes()
    {
        var cfg = ConfigStore.Config;
        var p = new StackPanel();
        var title = Section("场景", "一个场景就是一整套分区。切换时整套分区一起换掉；桌面上的文件不会被移动。\n\n每个场景可以设一个切换快捷键，对所有程序生效，被别的软件占用时会提示。");
        title.Margin = new Thickness(0, 2, 0, 4);
        p.Children.Add(title);

        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var scene in cfg.Scenes) list.Children.Add(SceneCard(scene, cfg.ActiveSceneId == scene.Id, cfg.Scenes.Count > 1));
        p.Children.Add(new ScrollViewer
        {
            Content = list,
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });

        var addEmpty = MakeButton("+ 新建空场景", false);
        var addCopy = MakeButton("+ 复制当前场景", false);
        foreach (var b in new[] { addEmpty, addCopy })
        {
            b.Padding = new Thickness(12, 5, 12, 5);
            b.Margin = new Thickness(0, 10, 8, 0);
        }
        addEmpty.Click += (_, _) => AddScene(copy: false);
        addCopy.Click += (_, _) => AddScene(copy: true);
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { addEmpty, addCopy } });
        return p;
    }

    private void AddScene(bool copy)
    {
        var name = PromptWindow.Ask(copy ? "新场景名称（复制当前场景的分区）" : "新场景名称", copy ? ConfigStore.Config.ActiveScene.Name + " 副本" : "新场景");
        if (string.IsNullOrWhiteSpace(name)) return;
        var scene = AppHost.AddScene(name.Trim(), copy);
        if (MessageBox.Show(this, $"现在切换到「{scene.Name}」吗？", "小年桌面", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            AppHost.SwitchScene(scene.Id);
    }

    private Border SceneCard(SceneConfig scene, bool active, bool canDelete)
    {
        var name = new TextBox
        {
            Text = scene.Name,
            Style = (Style)Application.Current.Resources["Field"],
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        name.LostKeyboardFocus += (_, _) =>
        {
            if (name.Text.Trim() != scene.Name) AppHost.RenameScene(scene, name.Text);
        };
        name.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) AppHost.RenameScene(scene, name.Text);
        };

        UIElement state;
        if (active)
        {
            state = new TextBlock
            {
                Text = "当前",
                FontSize = 12,
                Foreground = Theme.Brush(Theme.Accent),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 4, 0),
            };
        }
        else
        {
            var go = MakeButton("切换", true);
            go.Padding = new Thickness(14, 4, 14, 4);
            go.Margin = new Thickness(10, 0, 0, 0);
            go.Click += (_, _) => AppHost.SwitchScene(scene.Id);
            state = go;
        }

        var del = MakeButton("删除", false);
        del.Padding = new Thickness(10, 4, 10, 4);
        del.Margin = new Thickness(6, 0, 0, 0);
        del.IsEnabled = canDelete;
        del.ToolTip = canDelete ? null : "至少要保留一个场景";
        del.Click += (_, _) =>
        {
            int n = scene.Zones.Count;
            if (MessageBox.Show(this, $"删除场景「{scene.Name}」和它的 {n} 个分区？\n文件夹分区对应的文件夹不受影响。删除前会自动存一份快照。",
                    "小年桌面", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            AppHost.DeleteScene(scene);
        };

        var top = new DockPanel();
        DockPanel.SetDock(del, Dock.Right);
        DockPanel.SetDock(state, Dock.Right);
        top.Children.Add(del);
        top.Children.Add(state);
        top.Children.Add(name);

        var hotkey = new HotkeyBox(scene, () => scene.Hotkey, g =>
        {
            scene.Hotkey = g;
            ConfigStore.SaveSoon();
        });
        var icons = new CheckBox
        {
            Content = Labeled("隐藏桌面图标", "切到这个场景时把系统桌面图标藏起来，桌面上只剩分区；切走或退出小年桌面时恢复。", 12),
            IsChecked = scene.HideDesktopIcons,
            Style = (Style)Application.Current.Resources["Switch"],
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        icons.Click += (_, _) => AppHost.SetSceneHidesIcons(scene, icons.IsChecked == true);

        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var hkLabel = new TextBlock { Text = "快捷键", FontSize = 12, Foreground = Theme.Brush(Theme.SubText), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 5, 10, 0) };
        DockPanel.SetDock(hkLabel, Dock.Left);
        DockPanel.SetDock(hotkey, Dock.Left);
        bottom.Children.Add(hkLabel);
        bottom.Children.Add(hotkey);
        icons.HorizontalAlignment = HorizontalAlignment.Right;
        bottom.Children.Add(icons);

        var zones = new TextBlock
        {
            Text = scene.Zones.Count == 0 ? "还没有分区" : $"{scene.Zones.Count} 个分区：" + string.Join("、", scene.Zones.Select(z => z.Name)),
            FontSize = 11,
            Foreground = Theme.Brush(Theme.SubText),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 6, 0, 0),
        };

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(active ? 1.5 : 1),
            BorderBrush = active ? Theme.Brush(Theme.Accent, 0.8) : Theme.Brush(Theme.Hairline),
            Background = (System.Windows.Media.Brush)Application.Current.Resources["FieldBg"],
            Child = new StackPanel { Children = { top, zones, bottom } },
        };
    }

    // ───────────────────────── backup ─────────────────────────

    private UIElement BuildBackup()
    {
        var p = new StackPanel();
        var exportTitle = Section("导出和导入", "导出文件里有所有场景、分区、快捷键、背景图和手动添加的搜索程序，换电脑或重装系统后导入即可。\n\n文件夹分区只记录路径，不包含文件本身。");
        exportTitle.Margin = new Thickness(0, 2, 0, 6);
        p.Children.Add(exportTitle);
        var export = MakeButton("导出全部配置…", true);
        var import = MakeButton("从文件导入…", false);
        foreach (var b in new[] { export, import })
        {
            b.Padding = new Thickness(14, 5, 14, 5);
            b.Margin = new Thickness(0, 0, 8, 0);
        }
        export.Click += (_, _) => ExportTo();
        import.Click += (_, _) => ImportFrom();
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { export, import } });

        var head = new DockPanel { Margin = new Thickness(0, 14, 0, 6) };
        var now = MakeButton("立即存一份", false);
        now.Padding = new Thickness(10, 3, 10, 3);
        var folder = MakeButton("打开文件夹", false);
        folder.Padding = new Thickness(10, 3, 10, 3);
        folder.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(folder, Dock.Right);
        DockPanel.SetDock(now, Dock.Right);
        head.Children.Add(folder);
        head.Children.Add(now);
        var auto = new CheckBox
        {
            Content = Labeled("自动快照", "每天自动存一份；删除分区或场景、切换场景、恢复之前也会先存一份。没有变化时不重复保存，保留最近 30 份。\n\n关掉后只在点「立即存一份」时保存。", 13, bold: true),
            IsChecked = ConfigStore.Config.AutoSnapshot,
            Style = (Style)Application.Current.Resources["Switch"],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        auto.Click += (_, _) =>
        {
            ConfigStore.Config.AutoSnapshot = auto.IsChecked == true;
            ConfigStore.SaveSoon();
        };
        head.Children.Add(auto);
        p.Children.Add(head);

        var list = new StackPanel();
        void Fill()
        {
            list.Children.Clear();
            var snaps = Backup.List();
            if (snaps.Count == 0)
                list.Children.Add(Hint("还没有快照。", top: 2));
            foreach (var s in snaps) list.Children.Add(SnapshotRow(s));
        }
        Fill();
        now.Click += (_, _) =>
        {
            Backup.Snapshot("手动", skipIfUnchanged: false);
            Fill();
        };
        folder.Click += (_, _) =>
        {
            Directory.CreateDirectory(Backup.SnapshotDir);
            Process.Start("explorer.exe", Backup.SnapshotDir);
        };
        p.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = (System.Windows.Media.Brush)Application.Current.Resources["FieldBg"],
            Padding = new Thickness(6),
            Child = new ScrollViewer { Content = list, MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        return p;
    }

    private UIElement SnapshotRow(Backup.SnapshotInfo s)
    {
        var restore = MakeButton("恢复", false);
        restore.Padding = new Thickness(12, 3, 12, 3);
        restore.Click += (_, _) => RestoreFrom(s.Path, $"{Friendly(s.Time)}的快照");
        var when = new TextBlock { Text = Friendly(s.Time), FontSize = 12.5, Foreground = Theme.Brush(Theme.Text), Width = 150, VerticalAlignment = VerticalAlignment.Center };
        var why = new TextBlock { Text = s.Reason, FontSize = 12, Foreground = Theme.Brush(Theme.SubText), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new DockPanel { Margin = new Thickness(8, 4, 4, 4) };
        DockPanel.SetDock(restore, Dock.Right);
        DockPanel.SetDock(when, Dock.Left);
        row.Children.Add(restore);
        row.Children.Add(when);
        row.Children.Add(why);
        return row;
    }

    private static string Friendly(DateTime t)
    {
        var day = t.Date == DateTime.Today ? "今天" : t.Date == DateTime.Today.AddDays(-1) ? "昨天" : t.ToString("M月d日");
        return $"{day} {t:HH:mm}";
    }

    private void ExportTo()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出小年桌面配置",
            FileName = $"小年桌面配置-{DateTime.Now:yyyyMMdd}{Backup.Extension}",
            Filter = $"小年桌面配置|*{Backup.Extension}",
            DefaultExt = Backup.Extension,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            Backup.Export(dlg.FileName);
            Hud.Show("已导出", Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "小年桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportFrom()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入小年桌面配置",
            Filter = $"小年桌面配置|*{Backup.Extension}|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        RestoreFrom(dlg.FileName, $"「{Path.GetFileName(dlg.FileName)}」");
    }

    private void RestoreFrom(string path, string what)
    {
        if (MessageBox.Show(this, $"用{what}替换现在的全部场景和分区？\n替换前会先自动存一份快照，不满意可以再恢复回来。",
                "小年桌面", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            var cfg = Backup.Load(path); // validate before touching anything
            Backup.Snapshot("恢复之前");
            AppHost.ReplaceConfig(cfg);
            Hud.Show("已恢复", what);
            ShowPage(Page.Backup);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法恢复：" + ex.Message, "小年桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── building blocks ─────────────────────────

    private static FrameworkElement Section(string text, string? help = null)
    {
        var title = Labeled(text, help, 13, bold: true);
        title.Margin = new Thickness(0, 14, 0, 4);
        return title;
    }

    /// <summary>A label with an optional small "?" after it that explains the setting on hover.</summary>
    private static StackPanel Labeled(string text, string? help, double size = 13, bool bold = false)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = Theme.Brush(Theme.Text),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (help != null) panel.Children.Add(Help(help));
        return panel;
    }

    /// <summary>A small circled "?"; hovering it shows <paramref name="text"/>. Clicking it does nothing
    /// (so a "?" inside a switch's label does not flip the switch).</summary>
    private static FrameworkElement Help(string text)
    {
        var tip = new ToolTip
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, FontSize = 12, LineHeight = 18 },
        };
        var mark = new Border
        {
            Width = 15,
            Height = 15,
            CornerRadius = new CornerRadius(7.5),
            BorderThickness = new Thickness(1.1),
            BorderBrush = Theme.Brush(Theme.SubText),
            Background = System.Windows.Media.Brushes.Transparent,
            Margin = new Thickness(6, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Help,
            ToolTip = tip,
            Child = new TextBlock
            {
                Text = "?",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Brush(Theme.SubText),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0),
            },
        };
        ToolTipService.SetInitialShowDelay(mark, 120);
        ToolTipService.SetShowDuration(mark, 60000);
        ToolTipService.SetPlacement(mark, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        mark.MouseLeftButtonDown += (_, e) => e.Handled = true;
        mark.MouseLeftButtonUp += (_, e) => e.Handled = true;
        return mark;
    }

    private static TextBlock Hint(string text, double top = 8) => new()
    {
        Text = text,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = Theme.Brush(Theme.SubText),
        Margin = new Thickness(0, top, 0, 0),
    };

    private static CheckBox Switch(string text, bool value, Action<bool> changed, string? help = null)
    {
        var c = new CheckBox
        {
            Content = help == null ? text : Labeled(text, help),
            IsChecked = value,
            Style = (Style)Application.Current.Resources["Switch"],
            Margin = new Thickness(0, 7, 0, 0),
        };
        c.Click += (_, _) => changed(c.IsChecked == true);
        return c;
    }

    private static DockPanel Row(string label, UIElement right, string? help = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var l = Labeled(label, help);
        l.VerticalAlignment = VerticalAlignment.Top;
        l.Margin = new Thickness(0, 5, 12, 0);
        DockPanel.SetDock(l, Dock.Left);
        row.Children.Add(l);
        if (right is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Right;
        row.Children.Add(right);
        return row;
    }
}
