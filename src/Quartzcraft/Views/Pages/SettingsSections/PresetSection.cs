using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages.SettingsSections;

/// <summary>
/// 设置页「世界预设」卡片：游戏模式、难度、种子、作弊、视频与快捷键都可以预设。
/// 预设不会改动已存在的世界——启动时只对「上次之后新建的存档」应用一次。
/// </summary>
public static class PresetSection
{
    private static readonly (string Key, string Label)[] Modes =
    {
        ("survival", "生存"), ("creative", "创造"), ("adventure", "冒险"), ("spectator", "旁观"),
    };

    private static readonly (string Key, string Label)[] Difficulties =
    {
        ("peaceful", "和平"), ("easy", "简单"), ("normal", "普通"), ("hard", "困难"),
    };

    public static Control Build(AppServices app, Action? onChanged)
    {
        var root = new StackPanel { Spacing = 10 };

        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(new TextBlock { Text = "世界预设", FontSize = 15, FontWeight = FontWeight.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = "设置游戏模式、难度、种子、作弊、视距 / 视角 / 画质与按键。只对之后新建的世界生效，已有存档不动。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23.2,   // 中文长句需要更宽松的行高
            MaxWidth = 460,
        });
        root.Children.Add(head);

        var selected = WorldPresets.ActiveName;
        var preset = WorldPresets.Active.Clone();

        // 预设选择
        var combo = new ComboBox
        {
            ItemsSource = WorldPresets.Presets.Select(p => p.Name).ToList(),
            SelectedItem = selected,
            Width = 180,
            MinHeight = 34,
        };
        var hint = new TextBlock
        {
            Text = $"当前启用：{selected}",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not string name) return;
            WorldPresets.SetActive(name);
            hint.Text = $"当前启用：{name}";
            onChanged?.Invoke();
        };

        var nameBox = new TextBox { Text = preset.Name, Width = 180, MinHeight = 34, Watermark = "预设名" };
        var modeBox = new ComboBox
        {
            ItemsSource = Modes.Select(m => m.Label).ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(Modes, m => m.Key == preset.GameMode)),
            Width = 140,
            MinHeight = 34,
        };
        var diffBox = new ComboBox
        {
            ItemsSource = Difficulties.Select(d => d.Label).ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(Difficulties, d => d.Key == preset.Difficulty)),
            Width = 140,
            MinHeight = 34,
        };
        var seedBox = new TextBox { Text = preset.Seed, Width = 220, MinHeight = 34, Watermark = "留空 = 随机" };
        var cheats = new ToggleSwitch { IsChecked = preset.Cheats, OnContent = "", OffContent = "" };
        var rd = Number(preset.RenderDistance, 2, 32, 1);
        var fov = Number(preset.Fov, 30, 110, 1);
        var graphics = new ComboBox
        {
            ItemsSource = new List<string> { "流畅", "高品质", "极佳" },
            SelectedIndex = Math.Clamp(preset.Graphics, 0, 2),
            Width = 140,
            MinHeight = 34,
        };
        var particles = new ComboBox
        {
            ItemsSource = new List<string> { "全部", "减少", "最少" },
            SelectedIndex = Math.Clamp(preset.Particles, 0, 2),
            Width = 140,
            MinHeight = 34,
        };

        var save = Ui.Button("保存预设", _ =>
        {
            var name = (nameBox.Text ?? "").Trim();
            if (name.Length == 0)
            {
                Toast.Show(Shell(), "预设名不能为空", ToastKind.Error);
                return;
            }
            var updated = new GamePreset
            {
                Name = name,
                GameMode = Modes[Math.Clamp(modeBox.SelectedIndex, 0, Modes.Length - 1)].Key,
                Difficulty = Difficulties[Math.Clamp(diffBox.SelectedIndex, 0, Difficulties.Length - 1)].Key,
                Seed = (seedBox.Text ?? "").Trim(),
                Cheats = cheats.IsChecked == true,
                RenderDistance = (int)(rd.Value ?? 12),
                Fov = (double)(fov.Value ?? 70),
                Graphics = Math.Clamp(graphics.SelectedIndex, 0, 2),
                Particles = Math.Clamp(particles.SelectedIndex, 0, 2),
                KeyBinds = preset.KeyBinds,
            };
            WorldPresets.Upsert(updated);
            WorldPresets.SetActive(name);
            Toast.Show(Shell(), $"预设「{name}」已保存并启用", ToastKind.Success);
            onChanged?.Invoke();
        }, accent: true);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { Spacing = 8 };
        left.Children.Add(Row("启用预设", null, new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { combo, hint },
        }));
        left.Children.Add(Row("预设名", "另存为新的预设名。", nameBox));
        left.Children.Add(Row("游戏模式", null, modeBox));
        left.Children.Add(Row("难度", null, diffBox));
        left.Children.Add(Row("种子", "数字或文本；文本按原版规则换算。", seedBox));
        left.Children.Add(Row("允许作弊", "开启后新世界可用命令（同时打开 keepInventory）。", cheats));
        left.Children.Add(Row("视距", null, rd));
        left.Children.Add(Row("视角（FOV）", null, fov));
        left.Children.Add(Row("画质", null, graphics));
        left.Children.Add(Row("粒子", null, particles));
        left.Children.Add(new TextBlock
        {
            Text = $"快捷键沿用当前预设的 {preset.KeyBinds.Count} 项绑定，可在「世界设置 → 快捷键」里单独调整。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
            MaxWidth = 460,
        });
        grid.Children.Add(left);
        var right = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        right.Children.Add(save);
        var delete = Ui.Button("删除该预设", _ =>
        {
            WorldPresets.Delete(selected);
            Toast.Show(Shell(), "已删除预设", ToastKind.Info);
            onChanged?.Invoke();
        });
        right.Children.Add(delete);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        root.Children.Add(grid);
        return Ui.Card(root, "18");
    }

    // PageBase 的静态上下文拿不到 Shell；Toast 只在有 TopLevel 时需要，
    // 这里通过 Avalonia 当前主窗口兜底，拿不到就只做提示气泡的静默降级。
    private static Window? Shell()
    {
        try { return Quartzcraft.App.MainWindow; }
        catch { return null; }
    }

    private static Control Row(string label, string? hint, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*") };
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = label, FontSize = 12.5 });
        if (!string.IsNullOrWhiteSpace(hint))
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.4,   // 中文长句需要更宽松的行高
                MaxWidth = 170,
            });
        grid.Children.Add(stack);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static NumericUpDown Number(double value, double min, double max, double step) => new()
    {
        Value = (decimal)value,
        Minimum = (decimal)min,
        Maximum = (decimal)max,
        Increment = (decimal)step,
        Width = 120,
        MinHeight = 34,
        FormatString = "0",
    };
}
