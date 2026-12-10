using System.IO;
using System.Windows;
using System.Windows.Controls;
using DeskZones.Services;

namespace DeskZones.UI;

/// <summary>Zone appearance: name, background picture, picture opacity, frosted tint strength. Changes apply live.</summary>
public sealed class ZoneSettingsWindow : SheetWindow
{
    private static ZoneSettingsWindow? _open;

    public static void Open(ZoneWindow zone)
    {
        _open?.Close();
        _open = new ZoneSettingsWindow(zone);
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    private ZoneSettingsWindow(ZoneWindow zoneWindow) : base(zoneWindow.IsFolder ? "外观和自动收纳" : "分区外观", 380)
    {
        var zone = zoneWindow.Zone;

        Body.Children.Add(Label("名称"));
        var name = new TextBox { Text = zone.Name, Style = (Style)Application.Current.Resources["Field"] };
        name.TextChanged += (_, _) =>
        {
            if (name.Text.Trim().Length == 0) return;
            zone.Name = name.Text.Trim();
            zoneWindow.ApplyAppearance();
            ConfigStore.SaveSoon();
        };
        Body.Children.Add(name);

        Body.Children.Add(Label("背景图片"));
        var file = new TextBlock
        {
            Text = DescribeImage(zone.BackgroundImage),
            Foreground = Theme.Brush(Theme.Text),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pick = MakeButton("选择…", false);
        var clear = MakeButton("清除", false);
        pick.Margin = new Thickness(8, 0, 0, 0);
        clear.Margin = new Thickness(6, 0, 0, 0);
        var imgRow = new DockPanel();
        DockPanel.SetDock(clear, Dock.Right);
        DockPanel.SetDock(pick, Dock.Right);
        imgRow.Children.Add(clear);
        imgRow.Children.Add(pick);
        imgRow.Children.Add(file);
        Body.Children.Add(imgRow);

        AddSlider("图片不透明度", zone.ImageOpacity, v =>
        {
            zone.ImageOpacity = v;
            zoneWindow.ApplyAppearance();
        });
        AddSlider("磨砂底色浓度（越低越通透）", zone.TintOpacity, v =>
        {
            zone.TintOpacity = v;
            zoneWindow.ApplyAppearance();
        });

        pick.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择背景图片",
                Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.gif|所有文件|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;
            zone.BackgroundImage = dlg.FileName;
            file.Text = DescribeImage(zone.BackgroundImage);
            zoneWindow.ApplyAppearance();
            ConfigStore.SaveSoon();
        };
        clear.Click += (_, _) =>
        {
            zone.BackgroundImage = null;
            file.Text = DescribeImage(null);
            zoneWindow.ApplyAppearance();
            ConfigStore.SaveSoon();
        };

        if (zoneWindow.IsFolder) AddFolderSection(zoneWindow);

        var done = MakeButton("完成", true);
        done.Click += (_, _) => Close();
        Body.Children.Add(ButtonRow(done));
    }

    private void AddFolderSection(ZoneWindow zoneWindow)
    {
        var zone = zoneWindow.Zone;

        Body.Children.Add(Label("显示的文件夹"));
        var folderText = new TextBlock
        {
            Text = zone.FolderPath,
            Foreground = Theme.Brush(Theme.Text),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = zone.FolderPath,
        };
        var change = MakeButton("更换…", false);
        change.Margin = new Thickness(8, 0, 0, 0);
        var folderRow = new DockPanel();
        DockPanel.SetDock(change, Dock.Right);
        folderRow.Children.Add(change);
        folderRow.Children.Add(folderText);
        Body.Children.Add(folderRow);
        change.Click += (_, _) =>
        {
            var folder = AppHost.PickFolder(zone.FolderPath);
            if (folder == null) return;
            zoneWindow.SetFolder(folder);
            folderText.Text = folder;
            folderText.ToolTip = folder;
        };

        var toggle = new CheckBox
        {
            Content = "自动收纳",
            IsChecked = zone.AutoTidyEnabled,
            Style = (Style)Application.Current.Resources["Switch"],
            Margin = new Thickness(0, 14, 0, 2),
        };
        Body.Children.Add(toggle);
        Body.Children.Add(new TextBlock
        {
            Text = "桌面上出现下面这些类型的新文件时，自动移到这个文件夹",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Theme.Brush(Theme.SubText),
            Margin = new Thickness(0, 0, 0, 6),
        });
        var rules = new StackPanel(); // the list and presets, dimmed while switched off
        var exts = new TextBox
        {
            Text = string.Join(" ", zone.AutoTidyExtensions),
            Style = (Style)Application.Current.Resources["Field"],
            ToolTip = "用空格分隔，例如 .pdf .docx；留空 = 不自动收纳",
        };
        exts.TextChanged += (_, _) =>
        {
            zone.AutoTidyExtensions = ParseExtensions(exts.Text);
            ConfigStore.SaveSoon();
        };
        rules.Children.Add(exts);

        var presets = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var (label, list) in AutoTidy.Presets)
        {
            var chip = MakeButton("+ " + label, false);
            chip.Margin = new Thickness(0, 0, 6, 6);
            chip.Padding = new Thickness(10, 3, 10, 3);
            chip.ToolTip = string.Join(" ", list);
            chip.Click += (_, _) =>
            {
                var merged = ParseExtensions(exts.Text).Union(list).ToList();
                exts.Text = string.Join(" ", merged);
            };
            presets.Children.Add(chip);
        }
        rules.Children.Add(presets);
        Body.Children.Add(rules);
        void ShowState() => rules.Opacity = zone.AutoTidyEnabled ? 1 : 0.45;
        ShowState();
        toggle.Click += (_, _) =>
        {
            zone.AutoTidyEnabled = toggle.IsChecked == true;
            ConfigStore.SaveSoon();
            ShowState();
        };

        Body.Children.Add(new TextBlock
        {
            Text = "只处理桌面上的文件；同名文件不会被覆盖（自动改成「名称 (2)」）；每次收纳都可以在分区底部或托盘里撤销。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Theme.Brush(Theme.SubText),
            Margin = new Thickness(0, 2, 0, 0),
        });

        var now = MakeButton("现在收纳一次", false);
        now.HorizontalAlignment = HorizontalAlignment.Left;
        now.Margin = new Thickness(0, 10, 0, 0);
        now.Padding = new Thickness(12, 4, 12, 4);
        now.Click += (_, _) =>
        {
            ConfigStore.SaveNow();
            if (AutoTidy.TidyNow(zone) == 0) zoneWindow.ShowToast("桌面上没有要收纳的文件", null);
        };
        Body.Children.Add(now);
    }

    internal static List<string> ParseExtensions(string text) =>
        text.Split(new[] { ' ', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant().TrimStart('*'))
            .Where(t => t.Length > 0 && t != ".")
            .Select(t => t.StartsWith('.') ? t : "." + t)
            .Distinct()
            .ToList();

    private Slider AddSlider(string label, double value, Action<double> changed)
    {
        Body.Children.Add(Label(label));
        var s = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = value,
            Style = (Style)Application.Current.Resources["SoftSlider"],
        };
        s.ValueChanged += (_, e) =>
        {
            changed(e.NewValue);
            ConfigStore.SaveSoon();
        };
        Body.Children.Add(s);
        return s;
    }

    private static string DescribeImage(string? path) =>
        string.IsNullOrEmpty(path) ? "未设置" : Path.GetFileName(path);
}
