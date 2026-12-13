using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;

namespace Quartzcraft.Views.Dialogs;

/// <summary>命令行参数说明（--help）。正式用户一般用不到，但排障时能看到启动器支持哪些入口。</summary>
public sealed class HelpDialog : DialogBase
{
    private HelpDialog() : base("命令行参数", "Breeze Launcher · 一般双击 exe 启动即可，下面是排障用的入口", 540)
    {
        var mono = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace");
        foreach (var (title, lines) in Groups)
        {
            Body.Children.Add(SectionTitle(title));
            foreach (var line in lines)
                Body.Children.Add(new SelectableTextBlock
                {
                    Text = line,
                    FontFamily = mono,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17.8,   // 中文长句需要更宽松的行高
                    Foreground = Ui.Res(title == "通用" ? "TextPrimaryBrush" : "TextSecondaryBrush"),
                });
        }

        AddFooter("知道了", () => { Close(); return Task.CompletedTask; }, primary: true);
    }

    private static readonly (string, string[])[] Groups =
    {
        ("通用", new[]
        {
            "BreezeLauncher.exe              正常启动",
            "BreezeLauncher.exe --help       显示本说明",
        }),
        ("排障（需先设置环境变量 QC_DEV=1）", new[]
        {
            "--selftest <目录>   核心链路自检：Java 探测、版本清单、下载、NBT、迁移等",
            "--launchtest <目录> 真装一个原版版本并真拉起一次游戏",
            "--servertest <目录> 服务端全流程：下载 → EULA → 启动 → 指令 → 停服",
            "--linktest <目录>   联机组件：下载 → 启动 → 接口 → 退出",
            "--shots <目录>      逐页导出界面截图（开发验收用）",
        }),
        ("环境变量", new[]
        {
            "QC_HOME=<目录>  把设置、日志、账号等数据换到指定目录",
            "QC_DEV=1        启用上面的排障入口",
        }),
    };

    public static Task ShowAsync(Window owner) => new HelpDialog().ShowDialog(owner);
}
