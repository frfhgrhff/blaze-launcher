using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Home;

/// <summary>
/// 首页顶部的「最近游玩」区块。容器本身常驻首页，刷新只重建内容，
/// 所以无论下面统计 / 截图 / 日历怎么变化，它都固定在首页顶部，顺序不会乱。
/// 数据只读 RecentService（真实启动记录）和实例扫描结果，没有记录就显示空状态。
/// </summary>
public sealed class HomeRecentPanel : StackPanel
{
    private readonly AppServices _app;
    private readonly MainWindow _shell;
    private readonly Action _reload;

    public HomeRecentPanel(AppServices app, MainWindow shell, Action reload)
    {
        _app = app;
        _shell = shell;
        _reload = reload;
        Spacing = 12;
        HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>按 RecentService 的当前内容重建。固定项和最近项顺序固定：先固定，后最近。</summary>
    public void Refresh()
    {
        Children.Clear();

        var pinned = _app.Recent.Pinned.ToList();
        var recent = _app.Recent.Recent.Take(6).ToList();

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 8, 2, 0) };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "最近游玩", FontSize = 15, FontWeight = FontWeight.SemiBold });
        title.Children.Add(new TextBlock
        {
            Text = "固定在首页顶部，点一下就能直接启动",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        head.Children.Add(title);

        var count = new TextBlock
        {
            Text = recent.Count == 0 ? "暂无记录" : $"最近 {recent.Count} 条",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(count, 1);
        head.Children.Add(count);
        Children.Add(head);

        if (pinned.Count > 0)
        {
            Children.Add(SubHeader("固定到首页", $"{pinned.Count} 个"));
            Children.Add(BuildEntryGrid(pinned));
        }

        if (recent.Count > 0)
        {
            if (pinned.Count > 0) Children.Add(SubHeader("最近启动", "按最后游玩时间排序"));
            Children.Add(BuildEntryGrid(recent));
        }
        else if (pinned.Count == 0)
        {
            Children.Add(Ui.Card(Ui.EmptyState(
                HomeIcons.Clock,
                "还没有游玩记录",
                "启动一次游戏后，这里会显示实例名、版本和最后游玩时间。",
                "新建实例",
                _ => _shell.Navigate(NavKey.Instances))));
        }
    }

    private static Control SubHeader(string text, string? hint = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 4, 2, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var h = new TextBlock
            {
                Text = hint,
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(h, 1);
            grid.Children.Add(h);
        }
        return grid;
    }

    /// <summary>用等宽星号列排卡片：不写死卡片宽度，父容器变宽变窄都能自适应。</summary>
    private Control BuildEntryGrid(IReadOnlyList<RecentEntry> entries)
    {
        var columns = Math.Clamp(entries.Count, 1, 3);
        var rows = (entries.Count + columns - 1) / columns;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns))),
            RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", rows))),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        for (var i = 0; i < entries.Count; i++)
        {
            var card = BuildCard(entries[i]);
            card.Margin = new Thickness(0, 0, 12, 12);
            Grid.SetColumn(card, i % columns);
            Grid.SetRow(card, i / columns);
            grid.Children.Add(card);
        }
        return grid;
    }

    private Control BuildCard(RecentEntry entry)
    {
        var instance = _app.Instances.FindByName(entry.Instance);
        var display = instance?.DisplayName ?? entry.Title;
        if (string.IsNullOrWhiteSpace(display)) display = entry.Instance;

        var body = new StackPanel { Spacing = 7 };

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var icon = entry.Kind switch { "world" => Ico.Globe, "server" => Ico.Globe, _ => Ico.Cube };
        top.Children.Add(new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            Child = Ui.Icon(icon, 15, "TextSecondaryBrush"),
        });

        var name = new TextBlock
        {
            Text = Ui.Ellipsis(display, 22),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 4, 0),
        };
        ToolTip.SetTip(name, display);
        Grid.SetColumn(name, 1);
        top.Children.Add(name);

        var pin = new Button
        {
            Classes = { "icon" },
            Width = 26,
            Height = 26,
            Content = Ui.Icon(Ico.Heart, 14, entry.Pinned ? "AccentBrush" : "TextMutedBrush"),
        };
        ToolTip.SetTip(pin, entry.Pinned ? "取消固定" : "固定到首页");
        pin.Click += (_, _) =>
        {
            _app.Recent.TogglePin(entry);
            _reload();
        };
        Grid.SetColumn(pin, 2);
        top.Children.Add(pin);
        body.Children.Add(top);

        body.Children.Add(new TextBlock
        {
            Text = $"实例 {entry.Instance} · {entry.KindLabel}",
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        ToolTip.SetTip(body.Children[^1], entry.Instance);

        var version = instance?.VersionId;
        if (string.IsNullOrWhiteSpace(version)) version = instance?.InheritsFrom;
        var loader = instance?.LoaderText;
        var versionText = string.IsNullOrWhiteSpace(version)
            ? $"版本 {Ui.Ellipsis(entry.Extra ?? "未知", 16)}"
            : $"版本 {version}" + (string.IsNullOrWhiteSpace(loader) || loader == "原版" ? "" : $" · {loader}");
        body.Children.Add(new TextBlock
        {
            Text = versionText,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });

        var played = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        played.Children.Add(Ui.Icon(HomeIcons.Clock, 12, "TextMutedBrush"));
        played.Children.Add(new TextBlock
        {
            Text = "最后游玩 " + PlayedText(entry.LastPlayed),
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        body.Children.Add(played);
        ToolTip.SetTip(played, entry.LastPlayed.ToString("yyyy年M月d日 HH:mm:ss"));

        var launch = new Button
        {
            Classes = { "primary" },
            Padding = new Thickness(12, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Ui.Icon(HomeIcons.Play, 12, "AccentTextBrush"),
                    new TextBlock
                    {
                        Text = entry.Kind == "instance" ? "直接启动" : "进入",
                        FontSize = 12,
                        Foreground = Ui.Res("AccentTextBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
        ToolTip.SetTip(launch, instance is null ? "实例已不在，点击刷新列表" : $"启动 {display}");
        launch.Click += async (_, _) => await LaunchAsync(entry, instance);
        body.Children.Add(launch);

        return new Border
        {
            Classes = { "card", "hovercard" },
            Padding = new Thickness(14),
            Child = body,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private async Task LaunchAsync(RecentEntry entry, McInstance? instance)
    {
        if (instance is null)
        {
            // 实例可能被删了 / 改名了：刷新一次，让首页回到真实状态，不拿旧记录硬启动。
            _reload();
            return;
        }
        await _shell.LaunchAsync(instance, new LaunchOptions
        {
            QuickPlayWorld = entry.Kind == "world" ? entry.Target : null,
            ServerAddress = entry.Kind == "server" ? entry.Target : null,
        });
    }

    private static string PlayedText(DateTime time)
    {
        var today = DateTime.Today;
        if (time.Date == today) return "今天 " + time.ToString("HH:mm");
        if (time.Date == today.AddDays(-1)) return "昨天 " + time.ToString("HH:mm");
        return time.Year == today.Year
            ? time.ToString("M月d日 HH:mm")
            : time.ToString("yyyy年M月d日");
    }
}