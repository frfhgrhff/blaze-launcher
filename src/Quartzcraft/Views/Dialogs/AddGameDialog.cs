using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 侧边栏加号点击后的选择框：直接安装 / 导入版本。
/// </summary>
public sealed class AddGameDialog : DialogBase
{
    public enum Choice { None, Install, Import }

    public Choice Selected { get; private set; } = Choice.None;

    public AddGameDialog() : base("添加游戏", "从头安装一个新版本，或把已有的版本导入进来。", 460)
    {
        var install = BuildCard(
            Ico.Cube,
            "直接安装",
            "从 Mojang 官方版本清单下载：原版 / Fabric / Forge / Quilt / NeoForge / OptiFine 都支持。",
            primary: true);
        install.Click += (_, _) => { Selected = Choice.Install; Close(Selected); };

        var import = BuildCard(
            Ico.Download,
            "导入版本",
            "支持 .minecraft 与 Modrinth 两种格式：Versions 目录 / 版本文件夹可复制或引用原位置；.mrpack 整合包一键安装。",
            primary: false);
        import.Click += (_, _) => { Selected = Choice.Import; Close(Selected); };

        Body.Children.Add(install);
        Body.Children.Add(import);
        AddCancel("取消");
    }

    private static Button BuildCard(string icon, string title, string note, bool primary)
    {
        var card = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(15, 14),
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            BorderBrush = Ui.Res(primary ? "AccentBrush" : "BorderBrushSoft"),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 13 };
        var iconBorder = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(13),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Ui.Res(primary ? "AccentBrushSoft" : "Panel2Brush"),
        };
        iconBorder.Child = Ui.Icon(icon, 21, primary ? "AccentBrush" : "TextSecondaryBrush");
        panel.Children.Add(iconBorder);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeight.Bold });
        text.Children.Add(new TextBlock
        {
            Text = note,
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22.5,   // 中文长句需要更宽松的行高
            MaxWidth = 330,
        });
        panel.Children.Add(text);
        card.Content = panel;
        return card;
    }

    /// <summary>弹出并按选择打开对应流程；返回最终创建/导入的实例（可能为 null）。</summary>
    public static async Task<Models.McInstance?> ShowAndRunAsync(Window owner, AppServices app)
    {
        var choice = new AddGameDialog();
        var result = await choice.ShowDialog<AddGameDialog.Choice>(owner);
        if (result == Choice.Install)
        {
            var dlg = new CreateInstanceDialog(app);
            var outcome = await dlg.ShowDialog<CreateInstanceDialog.Result?>(owner);
            return outcome is null ? null : app.Instances.Find(outcome.GameDir, outcome.InstanceName);
        }
        if (result == Choice.Import)
        {
            var dlg = new ImportVersionDialog(app);
            return await dlg.ShowDialog<Models.McInstance?>(owner);
        }
        return null;
    }
}
