using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views;

namespace Quartzcraft.Views.Home;

/// <summary>
/// 首页「游戏日历」：按 PlayLog 的真实记录渲染当月热力图，
/// 点某一天在下方列出当天玩过的实例和总时长。
/// </summary>
public sealed class HomeCalendarPanel : StackPanel
{
    private readonly AppServices _app;
    private DateTime _month;
    private DateTime _selected;

    private static readonly string[] WeekNames = { "一", "二", "三", "四", "五", "六", "日" };
    private static readonly string[] WeekFullNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

    public HomeCalendarPanel(AppServices app)
    {
        _app = app;
        Spacing = 12;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        var today = DateTime.Today;
        _month = new DateTime(today.Year, today.Month, 1);
        _selected = today;
    }

    /// <summary>重建整个区块（月份切换 / 点选日期 / 首页刷新都会走这里）。</summary>
    public void Refresh()
    {
        Children.Clear();

        var today = DateTime.Today;
        var log = _app.Plays;
        var monthStart = _month;
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);

        // 选中的日期必须落在当前展示的月份里，且不能是未来。
        var maxSelectable = monthEnd < today ? monthEnd : today;
        if (_selected < monthStart || _selected > monthEnd)
            _selected = maxSelectable >= monthStart ? maxSelectable : monthStart;

        var monthMinutes = 0;
        var monthDays = 0;
        for (var d = monthStart; d <= monthEnd; d = d.AddDays(1))
        {
            var m = log.MinutesOn(d);
            if (m <= 0) continue;
            monthDays++;
            monthMinutes += m;
        }

        Children.Add(BuildHeader(monthDays, monthMinutes));

        if (log.TotalDays == 0)
        {
            // 外层已经有卡片了，这里直接用 EmptyState，不再套第二层
            Children.Add(Ui.EmptyState(
                HomeIcons.Calendar,
                "还没有游玩记录",
                "启动一次游戏后，日历会自动点亮当天，并按游玩时长上色。"));
            return;
        }

        var body = new StackPanel { Spacing = 12 };
        if (monthDays == 0)
        {
            var empty = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            empty.Children.Add(Ui.Icon(HomeIcons.Clock, 13, "TextMutedBrush"));
            empty.Children.Add(new TextBlock
            {
                Text = "本月还没有游玩记录，换个月份看看，或启动一次游戏。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            body.Children.Add(empty);
        }

        body.Children.Add(BuildWeekHeader());
        body.Children.Add(BuildMonthGrid(monthStart, monthEnd, today, log));
        body.Children.Add(BuildLegend());
        body.Children.Add(Ui.Hairline());
        body.Children.Add(BuildDayDetail(_selected, log));
        Children.Add(Ui.Card(body));
    }

    private Control BuildHeader(int monthDays, int monthMinutes)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 8, 2, 0) };

        var title = new StackPanel { Spacing = 2 };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(Ui.Icon(HomeIcons.Calendar, 15, "AccentBrush"));
        line.Children.Add(new TextBlock { Text = "游戏日历", FontSize = 15, FontWeight = FontWeight.SemiBold });
        title.Children.Add(line);
        title.Children.Add(new TextBlock
        {
            Text = monthDays == 0
                ? $"{_month:yyyy年M月} · 暂无记录"
                : $"{_month:yyyy年M月} · 玩了 {monthDays} 天 · 共 {MinutesText(monthMinutes)}",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        head.Children.Add(title);

        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var prev = NavButton(HomeIcons.ChevronLeft, "上个月");
        prev.Click += (_, _) => ChangeMonth(-1);
        nav.Children.Add(prev);
        var next = NavButton(HomeIcons.ChevronRight, "下个月");
        next.IsEnabled = _month < new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        next.Click += (_, _) => ChangeMonth(1);
        nav.Children.Add(next);
        Grid.SetColumn(nav, 1);
        head.Children.Add(nav);

        return head;
    }

    private static Button NavButton(string icon, string tip)
    {
        var button = new Button
        {
            Classes = { "icon" },
            Width = 28,
            Height = 28,
            Content = Ui.Icon(icon, 14, "TextSecondaryBrush"),
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    private void ChangeMonth(int delta)
    {
        var target = _month.AddMonths(delta);
        var current = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        if (target > current) return;
        _month = target;
        var today = DateTime.Today;
        var max = _month.AddMonths(1).AddDays(-1);
        if (max > today) max = today;
        _selected = max >= _month ? max : _month;
        Refresh();
    }

    private static Control BuildWeekHeader()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"), Margin = new Thickness(0, 2, 0, 0) };
        for (var i = 0; i < WeekNames.Length; i++)
        {
            var text = new TextBlock
            {
                Text = WeekNames[i],
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }
        return grid;
    }

    private Control BuildMonthGrid(DateTime monthStart, DateTime monthEnd, DateTime today, PlayLog log)
    {
        var accent = (Ui.Res("AccentBrush") as ISolidColorBrush)?.Color ?? Color.Parse("#4ADE80");
        var offset = ((int)monthStart.DayOfWeek + 6) % 7;
        var days = monthEnd.Day;
        var rows = (offset + days + 6) / 7;

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"),
            RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", rows))),
        };

        for (var i = 0; i < offset; i++)
        {
            // 月初之前的空位保持透明，不画假格子。
            var pad = new Border { Margin = new Thickness(3), MinHeight = 46 };
            Grid.SetColumn(pad, i);
            Grid.SetRow(pad, 0);
            grid.Children.Add(pad);
        }

        for (var d = 1; d <= days; d++)
        {
            var day = new DateTime(monthStart.Year, monthStart.Month, d);
            var index = offset + d - 1;
            var minutes = log.MinutesOn(day);
            var isToday = day == today;
            var isSelected = day == _selected;
            var isFuture = day > today;

            var cell = new Border
            {
                Margin = new Thickness(3),
                MinHeight = 46,
                CornerRadius = new CornerRadius(7),
                Background = isFuture ? Brushes.Transparent : DayBrush(LevelOf(minutes), accent),
                BorderThickness = new Thickness(isSelected ? 2 : isToday ? 1.4 : 0.8),
                BorderBrush = isSelected ? Ui.Res("AccentBrush")
                    : isToday ? Ui.Res("TextPrimaryBrush")
                    : Ui.Res("BorderBrushSoft"),
                Opacity = isFuture ? 0.35 : 1,
                Cursor = isFuture ? new Cursor(StandardCursorType.Arrow) : new Cursor(StandardCursorType.Hand),
            };

            var content = new Grid();
            content.Children.Add(new TextBlock
            {
                Text = d.ToString(),
                FontSize = 11,
                FontWeight = isToday || isSelected ? FontWeight.Bold : FontWeight.Normal,
                Foreground = Ui.Res("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(7, 5, 0, 0),
            });
            if (minutes > 0)
            {
                content.Children.Add(new TextBlock
                {
                    Text = CompactMinutes(minutes),
                    FontSize = 9.5,
                    Foreground = Ui.Res("TextMutedBrush"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 6, 4),
                });
            }
            cell.Child = content;

            ToolTip.SetTip(cell, isFuture
                ? $"{day:M月d日} 还没到"
                : minutes > 0 ? $"{day:yyyy年M月d日} 游玩了 {MinutesText(minutes)}" : $"{day:M月d日} 没有游玩");

            if (!isFuture)
            {
                cell.PointerPressed += (_, e) =>
                {
                    e.Handled = true;
                    _selected = day;
                    Refresh();
                };
            }

            Grid.SetColumn(cell, index % 7);
            Grid.SetRow(cell, index / 7);
            grid.Children.Add(cell);
        }

        return grid;
    }

    private Control BuildLegend()
    {
        var accent = (Ui.Res("AccentBrush") as ISolidColorBrush)?.Color ?? Color.Parse("#4ADE80");
        var legend = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        legend.Children.Add(new TextBlock
        {
            Text = "少",
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        for (var i = 0; i <= 4; i++)
        {
            legend.Children.Add(new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(3),
                Background = DayBrush(i, accent),
                BorderThickness = new Thickness(i == 0 ? 0.8 : 0),
                BorderBrush = Ui.Res("BorderBrushSoft"),
            });
        }
        legend.Children.Add(new TextBlock
        {
            Text = "多",
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return legend;
    }

    private Control BuildDayDetail(DateTime day, PlayLog log)
    {
        var total = log.MinutesOn(day);
        var panel = new Border
        {
            Classes = { "card2" },
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var body = new StackPanel { Spacing = 9 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock
        {
            Text = $"{day:M月d日} {WeekFullNames[((int)day.DayOfWeek + 6) % 7]}",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        left.Children.Add(new TextBlock
        {
            Text = "当天游玩明细",
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        head.Children.Add(left);

        var totalText = new TextBlock
        {
            Text = total > 0 ? MinutesText(total) : "没有记录",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = total > 0 ? Ui.Res("AccentBrush") : Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(totalText, 1);
        head.Children.Add(totalText);
        body.Children.Add(head);

        if (total <= 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "这一天没有游玩记录。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
            });
            panel.Child = body;
            return panel;
        }

        var items = InstancesOn(day);
        if (items.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "当天只保存了总时长，没有实例明细（来自更早版本的游玩记录）。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
            });
            panel.Child = body;
            return panel;
        }

        foreach (var (name, minutes) in items)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            row.Children.Add(new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = Ui.Res("Panel2Brush"),
                Child = Ui.Icon(Ico.Cube, 13, "TextSecondaryBrush"),
            });
            var display = _app.Instances.FindByName(name)?.DisplayName ?? name;
            var nameText = new TextBlock
            {
                Text = display,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 6, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            ToolTip.SetTip(nameText, name);
            Grid.SetColumn(nameText, 1);
            row.Children.Add(nameText);

            var timeText = new TextBlock
            {
                Text = minutes is { } m ? MinutesText(m) : "时长未拆分",
                FontSize = 11.5,
                Foreground = Ui.Res("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(timeText, 2);
            row.Children.Add(timeText);

            body.Children.Add(row);
        }

        panel.Child = body;
        return panel;
    }

    /// <summary>当天玩过的实例。优先用 PlayLog 的按实例明细；旧数据退回最近记录 / 实例统计。</summary>
    private List<(string Name, int? Minutes)> InstancesOn(DateTime day)
    {
        var result = new List<(string Name, int? Minutes)>();

        var sessions = _app.Plays.SessionsOn(day);
        if (sessions.Count > 0)
        {
            foreach (var group in sessions.GroupBy(s => s.Instance)
                         .OrderByDescending(g => g.Sum(x => x.Minutes)))
                result.Add((group.Key, group.Sum(x => x.Minutes)));
            return result;
        }

        var recent = _app.Recent.All.Where(e => e.LastPlayed.Date == day).ToList();
        if (recent.Count > 0)
        {
            foreach (var name in recent.Select(e => e.Instance)
                         .Where(n => !string.IsNullOrWhiteSpace(n))
                         .Distinct())
                result.Add((name, null));
            return result;
        }

        foreach (var instance in _app.Instances.Instances)
        {
            if (_app.Stats.Items.TryGetValue(InstanceStats.Key(instance), out var entry) &&
                entry.LastLaunch?.Date == day && !result.Any(r => r.Name == instance.Name))
                result.Add((instance.Name, null));
        }
        return result;
    }

    private static IBrush DayBrush(int level, Color accent)
    {
        if (level <= 0) return Ui.Res("Panel2Brush");
        var alpha = level switch { 1 => 0.16, 2 => 0.30, 3 => 0.46, 4 => 0.62, _ => 0.78 };
        return new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), accent.R, accent.G, accent.B));
    }

    private static int LevelOf(int minutes) => minutes switch
    {
        <= 0 => 0,
        <= 30 => 1,
        <= 90 => 2,
        <= 180 => 3,
        <= 300 => 4,
        _ => 5,
    };

    private static string CompactMinutes(int minutes) =>
        minutes >= 60 ? $"{minutes / 60.0:0.#}h" : $"{minutes}m";

    private static string MinutesText(int minutes)
    {
        if (minutes < 60) return $"{minutes} 分钟";
        return minutes % 60 == 0 ? $"{minutes / 60} 小时" : $"{minutes / 60} 小时 {minutes % 60} 分";
    }
}
