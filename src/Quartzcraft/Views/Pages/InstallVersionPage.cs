using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 「安装版本」整页。
///
/// 设计取舍：这个页面**只做一件事** —— 让用户选「装新版本」还是「导入已有的」。
/// 选完立刻转交给原来的流程（CreateInstanceDialog / ImportVersionDialog）。
///
/// 为什么不做成一个塞满选项的复杂页面：
/// 安装/导入各自有多步向导（选版本 → 选加载器 → 选目录 → 确认），
/// 硬塞进一个页面会变成两套 UI 表达同一件事，维护和体验都更差。
/// 这里只承担「分流」，选完之后用户看到的就是熟悉的向导。
/// </summary>
public sealed class InstallVersionPage : PageBase
{
    public InstallVersionPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        Content = Build();
    }

    public override Task LoadAsync() => Task.CompletedTask;

    private Control Build()
    {
        var root = new StackPanel
        {
            Spacing = 24,
            Margin = new Thickness(40, 32, 40, 40),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // ---- 标题 ----
        var head = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        head.Children.Add(new TextBlock
        {
            Text = "安装游戏版本",
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        head.Children.Add(new TextBlock
        {
            Text = "从头下载一个新版本，或把已有的版本导入进来",
            FontSize = 13,
            Foreground = Ui.Res("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        // 标题和底部提示也包一层卡片：直接放在壁纸上时副标题几乎看不清
        root.Children.Add(Ui.Card(head, "16"));

        // ---- 两个大卡片 ----
        var cards = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 20,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        cards.Children.Add(BigCard(
            Ico.Download,
            "安装新版本",
            "从 Mojang 官方源下载。可选 Fabric / Forge / NeoForge / Quilt 加载器，\n下载器会自动补齐客户端、库与资源文件。",
            "开始安装",
            accent: true,
            async () =>
            {
                var dialog = new Views.Dialogs.CreateInstanceDialog(App);
                if (TopLevel.GetTopLevel(this) is not Window owner) return;
                await dialog.ShowDialog(owner);
                if (dialog.Outcome is { } outcome)
                {
                    await App.Instances.ScanAsync();
                    Toast.Show(Shell, $"已安装 {outcome.InstalledId}", ToastKind.Success);
                    Shell.Navigate(NavKey.Instances);
                }
            }));

        cards.Children.Add(BigCard(
            Ico.Folder,
            "导入已有版本",
            "把这个启动器之外的版本拿进来。支持选 Versions 目录、单个版本文件夹，\n以及 Modrinth 的 .mrpack 整合包。",
            "选择来源",
            accent: false,
            async () =>
            {
                if (TopLevel.GetTopLevel(this) is not Window owner) return;
                var imported = await Views.Dialogs.AddGameDialog.ShowAndRunAsync(owner, App);
                if (imported is null) return;

                await App.Instances.ScanAsync();
                App.Settings.SelectedInstance = imported.Name;
                App.Settings.Save();
                Toast.Show(Shell, $"已添加 {imported.DisplayName ?? imported.Name}", ToastKind.Success);
                Shell.Navigate(NavKey.Instances);
            }));

        root.Children.Add(cards);

        // ---- 底部提示 ----
        // 包一层卡片：直接放壁纸上时这行小字几乎读不出来（壁纸深浅不一）
        root.Children.Add(Ui.Card(new TextBlock
        {
            Text = "提示：安装完成后实例会出现在「实例库」里，可直接启动。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        }, "12"));

        return new ScrollViewer
        {
            Content = root,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private Control BigCard(
        string icon, string title, string desc, string action,
        bool accent, Func<Task> onClick)
    {
        var stack = new StackPanel { Spacing = 14 };

        // 图标徽章
        var badge = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(14),
            Background = Ui.Res(accent ? "AccentBrushSoft" : "Panel2Brush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Ui.Icon(icon, 24, accent ? "AccentBrush" : "TextSecondaryBrush"),
        };
        stack.Children.Add(badge);

        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
        });

        stack.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 330,
            MinHeight = 56,
            LineHeight = 19,
        });

        var button = Ui.Button(action, async b =>
        {
            b.IsEnabled = false;
            try { await onClick(); }
            catch (Exception ex) { Toast.Show(Shell, "操作失败：" + ex.Message, ToastKind.Error, 5000); }
            finally { b.IsEnabled = true; }
        }, accent: accent, icon: Ui.Icon(accent ? Ico.Download : Ico.Folder, 14,
            accent ? "TextPrimaryBrush" : "TextSecondaryBrush"));
        stack.Children.Add(button);

        var card = new Border
        {
            Classes = { "card" },
            Width = 380,
            Padding = new Thickness(24, 22),
            Child = stack,
        };
        return card;
    }
}
