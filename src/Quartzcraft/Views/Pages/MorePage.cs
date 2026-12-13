using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 「更多功能」聚合页。
///
/// 把低频但重要的六个模块（种子地图 / 区块编辑 / 投影预览 / 假人 BOT /
/// 文件编辑器 / Breeze 助手）收进来，左栏导航才不会被十几个图标塞满。
///
/// 每个入口是一张带图标、标题、一句话说明的卡片 —— 用户不用先记住图标含义。
/// </summary>
public sealed class MorePage : PageBase
{
    public MorePage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var root = new StackPanel
        {
            Spacing = 16,
            Margin = new Thickness(28, 4, 28, 28),
        };

        // ---------- 标题 ----------
        var head = new StackPanel { Spacing = 3 };
        head.Children.Add(new TextBlock
        {
            Text = "更多功能",
            FontSize = 21,
            FontWeight = FontWeight.SemiBold,
        });
        head.Children.Add(new TextBlock
        {
            Text = "这些模块平时不常用，但需要时很有用。点卡片进入。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 32.6,   // 中文长句需要更宽松的行高
            MaxWidth = 620,
        });
        root.Children.Add(head);

        // ---------- 卡片网格 ----------
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, title, icon, desc) in MainWindow.MoreItems)
            wrap.Children.Add(Card(key, title, icon, desc));
        root.Children.Add(wrap);

        Content = new ScrollViewer
        {
            Content = root,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    public override Task LoadAsync() => Task.CompletedTask;

    private Control Card(NavKey key, string title, string icon, string desc)
    {
        var stack = new StackPanel { Spacing = 8 };

        // 图标徽章
        var badge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("AccentBrushSoft"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Ui.Icon(icon, 18, "AccentBrush"),
        };
        stack.Children.Add(badge);

        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
        });

        stack.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            MaxWidth = 236,
            MinHeight = 34,
        });

        var open = new TextBlock
        {
            Text = "进入 →",
            FontSize = 11.5,
            Foreground = Ui.Res("AccentBrush"),
        };
        stack.Children.Add(open);

        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Width = 268,
            Padding = new Thickness(15, 13),
            Margin = new Thickness(0, 0, 12, 12),
            Child = stack,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        card.PointerPressed += (_, _) => Shell.Navigate(key);
        return card;
    }
}
