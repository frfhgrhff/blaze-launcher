using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 基岩版模式首页：检测本机 Minecraft for Windows、启动游戏、打开存档目录、给出基岩版资源入口。
/// 基岩版没有 Java 的版本目录 / 启动参数，所以这里不做「实例」概念，只认已安装的 MSIX 包。
/// </summary>
public sealed class BedrockPage : PageBase
{
    private readonly StackPanel _status = new() { Spacing = 10 };
    private readonly TextBlock _hint = new()
    {
        Text = "正在检测本机是否安装 Minecraft for Windows…",
        FontSize = 11.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 17.8,   // 中文长句需要更宽松的行高
    };
    private List<BedrockInstall> _installs = new();
    private bool _busy;

    public BedrockPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24, 12, 24, 20) };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new StackPanel { Spacing = 3 };
        title.Children.Add(new TextBlock { Text = "基岩版", FontSize = 21, FontWeight = FontWeight.SemiBold });
        title.Children.Add(new TextBlock
        {
            Text = "Minecraft for Windows 与 Java 版相互独立：这里只管理基岩版本体、存档与基岩资源。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 32.6,   // 中文长句需要更宽松的行高
            MaxWidth = 640,
        });
        head.Children.Add(title);

        var refresh = Ui.Button("重新检测", b => { _ = DetectAsync(); }, accent: true, icon: Ui.Icon(Ico.Refresh, 14, "TextPrimaryBrush"));
        Grid.SetColumn(refresh, 1);
        head.Children.Add(refresh);
        root.Children.Add(head);
        root.Children.Add(_hint);
        root.Children.Add(_status);

        var res = new StackPanel { Spacing = 8 };
        res.Children.Add(new TextBlock { Text = "基岩版资源", FontSize = 15, FontWeight = FontWeight.SemiBold });
        res.Children.Add(Ui.Wrap(
            "基岩版附加包（.mcaddon / .mcpack）与 Java 模组不通用。可以从 CurseForge 基岩版分区或 MCPEDL 下载，" +
            "下载后双击导入游戏，或把文件放进存档的 behavior_packs / resource_packs。", 11.5));
        var resRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        resRow.Children.Add(Ui.Button("CurseForge 基岩版", _ =>
            global::Quartzcraft.App.OpenUrl("https://www.curseforge.com/minecraft-bedrock"), icon: Ui.Icon(Ico.External, 13)));
        resRow.Children.Add(Ui.Button("MCPEDL", _ =>
            global::Quartzcraft.App.OpenUrl("https://mcpedl.com/"), icon: Ui.Icon(Ico.External, 13)));
        res.Children.Add(resRow);
        root.Children.Add(Ui.Card(res, "16"));

        // ---------- 存档互转 ----------
        // Java 与基岩版存档格式完全不同，只能迁移种子与生成设置；
        // 界面上把限制写在按钮上方，避免用户误当成无损转换。
        var conv = new StackPanel { Spacing = 9 };
        conv.Children.Add(new TextBlock { Text = "存档互转", FontSize = 15, FontWeight = FontWeight.SemiBold });
        conv.Children.Add(new TextBlock
        {
            Text = SaveConverter.Disclaimer,
            FontSize = 11,
            Foreground = Ui.Res("WarningBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23.2,   // 中文长句需要更宽松的行高
            MaxWidth = 660,
        });

        var convRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        convRow.Children.Add(Ui.Button("Java 存档 → 基岩版", b => { _ = ConvertAsync(toBedrock: true); },
            icon: Ui.Icon(Ico.ChevronRight, 13)));
        convRow.Children.Add(Ui.Button("基岩版存档 → Java", b => { _ = ConvertAsync(toBedrock: false); },
            icon: Ui.Icon(Ico.ChevronRight, 13)));
        conv.Children.Add(convRow);
        root.Children.Add(Ui.Card(conv, "16"));

        root.Children.Add(Ui.Wrap(
            "提示：基岩版模式下，种子地图 / 区块编辑 / 投影预览 / 假人 BOT / 联机 / 本地服务器这些 Java 专属模块会隐藏，" +
            "避免点了之后报错。切回 Java 模式即恢复。", 11, "TextMutedBrush"));

        Content = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
    }

    public override async Task LoadAsync()
    {
        await DetectAsync();
    }

    /// <summary>
    /// 存档互转：选源目录 → 选输出目录 → 转换 → 提示结果。
    ///
    /// 刻意做成两次选择（源 / 输出分开）：转换只会写新目录，绝不覆盖源存档。
    /// 转换完成后把输出目录告诉用户，并给一个「打开文件夹」按钮。
    /// </summary>
    private async Task ConvertAsync(bool toBedrock)
    {
        var src = await Quartzcraft.Core.FilePicker.PickFolderAsync(Shell,
            toBedrock ? "选择 Java 存档目录（含 level.dat）" : "选择基岩版存档目录");
        if (string.IsNullOrWhiteSpace(src)) return;

        var output = await Quartzcraft.Core.FilePicker.PickFolderAsync(Shell, "选择输出位置（转换结果会写进这里）");
        if (string.IsNullOrWhiteSpace(output)) return;

        try
        {
            var name = Path.GetFileName(src!.TrimEnd(Path.DirectorySeparatorChar));
            var result = toBedrock
                ? await SaveConverter.JavaToBedrockAsync(src!, output!, name)
                : await SaveConverter.BedrockToJavaAsync(src!, output!, name);

            if (result.Ok)
            {
                Toast.Show(Shell, result.Message, ToastKind.Success, 8000);
                if (result.OutputDir is not null)
                {
                    var open = await Views.Dialogs.ConfirmDialog.ShowAsync(Shell, "转换完成",
                        result.Message + "\n\n输出目录：\n" + result.OutputDir +
                        "\n\n要现在打开这个文件夹吗？", "打开文件夹");
                    if (open) global::Quartzcraft.App.OpenUrl(result.OutputDir);
                }
            }
            else
            {
                Toast.Show(Shell, result.Message, ToastKind.Error, 8000);
            }
        }
        catch (Exception ex)
        {
            Quartzcraft.Core.Log.Error("SaveConvert", ex.Message);
            Toast.Show(Shell, "转换失败：" + ex.Message, ToastKind.Error, 8000);
        }
    }

    private async Task DetectAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            _hint.Text = "正在检测本机是否安装 Minecraft for Windows…";
            _status.Children.Clear();
            _installs = await BedrockService.DetectAsync();

            if (_installs.Count == 0)
            {
                _hint.Text = "没有检测到 Minecraft for Windows。基岩版需要从 Microsoft Store 安装。";
                _status.Children.Add(BuildMissingCard());
                return;
            }

            _hint.Text = $"检测到 {_installs.Count} 个基岩版安装。";
            foreach (var install in _installs)
                _status.Children.Add(BuildInstallCard(install));
        }
        catch (Exception ex)
        {
            _hint.Text = "检测失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private Control BuildMissingCard()
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock { Text = "未安装基岩版", FontSize = 15, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(Ui.Wrap(
            "点下面的按钮会打开 Microsoft Store 的 Minecraft for Windows 页面。安装完成后回到这里点「重新检测」。", 11.5));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Button("打开 Microsoft Store", _ =>
            global::Quartzcraft.App.OpenUrl("ms-windows-store://pdp/?productid=9NBLGGH2JHXJ"), accent: true, icon: Ui.Icon(Ico.Download, 14, "TextPrimaryBrush")));
        row.Children.Add(Ui.Button("打开商店网页版", _ =>
            global::Quartzcraft.App.OpenUrl("https://www.microsoft.com/store/productId/9NBLGGH2JHXJ"), icon: Ui.Icon(Ico.External, 13)));
        stack.Children.Add(row);
        return Ui.Card(stack, "16");
    }

    private Control BuildInstallCard(BedrockInstall install)
    {
        var stack = new StackPanel { Spacing = 10 };
        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(new TextBlock { Text = install.DisplayName, FontSize = 15, FontWeight = FontWeight.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = $"版本 {install.Version} · {install.PackageFamilyName}",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23.2,   // 中文长句需要更宽松的行高
        });
        stack.Children.Add(head);

        var worlds = BedrockService.WorldsDir(install);
        if (!string.IsNullOrWhiteSpace(worlds))
        {
            var exists = Directory.Exists(worlds);
            stack.Children.Add(new TextBlock
            {
                Text = (exists ? "存档目录：" : "存档目录（还没创建过世界）：") + worlds,
                FontSize = 11,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,   // 中文长句需要更宽松的行高
            });
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Button("启动基岩版", _ =>
        {
            if (BedrockService.Launch(install, out var error)) Toast.Show(this, "已请求启动基岩版", ToastKind.Success);
            else Toast.Show(this, "启动失败：" + error, ToastKind.Error, 5000);
        }, accent: true, icon: Ui.Icon(Ico.Play, 14, "TextPrimaryBrush")));

        row.Children.Add(Ui.Button("打开存档目录", _ =>
        {
            var dir = BedrockService.WorldsDir(install);
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                global::Quartzcraft.App.OpenUrl(dir);
            }
            catch (Exception ex) { Toast.Show(this, "打不开目录：" + ex.Message, ToastKind.Error); }
        }, icon: Ui.Icon(Ico.Folder, 14)));

        row.Children.Add(Ui.Button("复制存档路径", b =>
        {
            var dir = BedrockService.WorldsDir(install);
            if (string.IsNullOrWhiteSpace(dir)) return;
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;
            _ = clip.SetTextAsync(dir);
            Toast.Show(this, "已复制存档路径", ToastKind.Info, 1800);
        }, icon: Ui.Icon(Ico.Copy, 14)));
        stack.Children.Add(row);

        return Ui.Card(stack, "16");
    }
}
