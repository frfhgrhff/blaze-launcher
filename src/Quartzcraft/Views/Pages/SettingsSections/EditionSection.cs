using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages.SettingsSections;

/// <summary>
/// Java / 基岩版模式切换。两套模式互不影响：切到基岩后 Java 实例、种子地图、区块编辑、
/// 投影、假人 BOT、联机、服务器这些模块会隐藏，导航直接换成基岩版页面。
/// </summary>
public static class EditionSection
{
    public static Control Build(AppServices app, Action onChanged)
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new TextBlock { Text = "游戏版本类型", FontSize = 15, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(new TextBlock
        {
            Text = "Java 版与基岩版存档、模组、服务端都不通用。切换后只显示当前模式可用的模块，随时可以切回来。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23.2,   // 中文长句需要更宽松的行高
            MaxWidth = 460,
        });

        var bedrock = BedrockService.IsBedrockEdition(app.Settings.Edition);

        Control Card(string title, string note, string key, bool selected)
        {
            var content = new StackPanel { Spacing = 2 };
            content.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = selected ? Ui.Res("AccentBrush") : Ui.Res("TextPrimaryBrush"),
            });
            content.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,   // 中文长句需要更宽松的行高
                MaxWidth = 200,
            });

            var border = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 12),
                Background = selected ? Ui.Res("AccentBrushSofter") : Ui.Res("Panel2Brush"),
                BorderBrush = selected ? Ui.Res("AccentBrush") : Ui.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                Child = content,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Width = 220,
            };
            border.PointerPressed += (_, _) =>
            {
                if (string.Equals(app.Settings.Edition, key, StringComparison.OrdinalIgnoreCase)) return;
                app.Settings.Edition = key;
                try { app.Settings.Save(); } catch { }
                onChanged();
            };
            return border;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(Card("Java 版", "实例、模组、投影、种子地图、本地服务器", "java", !bedrock));
        row.Children.Add(Card("基岩版", "Minecraft for Windows、.mcaddon、基岩存档", "bedrock", bedrock));
        stack.Children.Add(row);

        if (bedrock)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "当前为基岩版模式：Java 专属模块已隐藏。基岩版需要在 Microsoft Store 安装后才能启动。",
                FontSize = 11,
                Foreground = Ui.Res("WarningBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,   // 中文长句需要更宽松的行高
                MaxWidth = 460,
            });
        }

        return Ui.Card(stack, "18");
    }
}
