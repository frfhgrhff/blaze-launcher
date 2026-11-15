using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>首页：当前实例大卡、固定 / 最近游玩、账号与快速入口。</summary>
public sealed class HomePage : PageBase
{
    private readonly StackPanel _root = new() { Spacing = 16 };
    private readonly StackPanel _statsHost = new();
    private McInstance? _selected;
    private ScrollViewer _scroll = null!;

    public HomePage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        outer.Children.Add(BuildHeader());
        _scroll = new ScrollViewer
        {
            Content = _root,
            Padding = new Thickness(28, 4, 28, 28),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        outer.Children.Add(_scroll);
        Grid.SetRow(_scroll, 1);
        Content = outer;

        App.Java.Updated += OnJavaUpdated;
    }

    private Control BuildHeader()
    {
        var refreshBtn = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Refresh, 17) };
        ToolTip.SetTip(refreshBtn, "刷新实例");
        refreshBtn.Click += async (_, _) => await ReloadAsync();

        var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(28, 8, 28, 12) };
        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock { Text = Greeting(), FontSize = 22, FontWeight = FontWeight.Bold });
        left.Children.Add(new TextBlock
        {
            Text = "选择实例后即可一键启动，所有数据都保存在本机。",
            FontSize = 12.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        panel.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(BuildAccountChip());
        right.Children.Add(refreshBtn);
        Grid.SetColumn(right, 1);
        panel.Children.Add(right);
        return panel;
    }

    private static string Greeting()
    {
        var h = DateTime.Now.Hour;
        return h switch
        {
            < 5 => "夜深了，注意休息",
            < 11 => "早上好",
            < 14 => "中午好",
            < 18 => "下午好",
            _ => "晚上好"
        };
    }

    private Control BuildAccountChip()
    {
        var account = App.Accounts.Current;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // 有皮肤就显示裁好的 2D 头像（带帽子层），没有就退回史蒂夫（SkinService 已内置兜底）
        Control avatarChild = App.Skins.Avatar is { } avatarBmp
            ? new Image { Source = avatarBmp, Stretch = Stretch.Uniform, Width = 30, Height = 30 }
            : new TextBlock
            {
                Text = account?.Initial ?? "?",
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Ui.Res("AccentBrush"),
            };

        var avatar = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Background = Ui.Res("AccentBrushSoft"),
            ClipToBounds = true,
            Child = avatarChild,
        };
        panel.Children.Add(avatar);
        panel.Children.Add(Ui.Text(account?.Name ?? "暂无账号", 12.5, "TextSecondaryBrush"));
        var b = new Button { Content = panel, Classes = { "ghost" }, Padding = new Thickness(6, 4) };
        ToolTip.SetTip(b, account is null ? "点这里添加账号" : "管理账号");
        b.Click += (_, _) => Shell.OnAddAccount(null, new Avalonia.Interactivity.RoutedEventArgs());
        return b;
    }

    public override async Task LoadAsync()
    {
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        _root.Children.Clear();
        var instances = await App.Instances.ScanAsync();
        _selected ??= App.Instances.FindByName(App.Settings.SelectedInstance ?? "") ?? instances.FirstOrDefault();

        _root.Children.Add(BuildHero(_selected));
        if (App.FirstRun.Problems.Count > 0) _root.Children.Add(BuildHealthCard());

        // 固定到首页 / 最近游玩
        var pinned = App.Recent.Pinned.ToList();
        var recent = App.Recent.Recent.ToList();
        if (pinned.Count > 0)
        {
            _root.Children.Add(SectionHeader("固定到首页", "长按卡片下方的心形即可固定"));
            _root.Children.Add(BuildRecentRow(pinned));
        }
        if (recent.Count > 0)
        {
            _root.Children.Add(SectionHeader("最近游玩", "实例 / 世界 / 服务器都会自动记录"));
            _root.Children.Add(BuildRecentRow(recent.Take(6).ToList()));
        }

        _statsHost.Children.Clear();
        _statsHost.Children.Add(BuildStats(instances));
        _root.Children.Add(_statsHost);

        _root.Children.Add(await BuildScreenshotCenterAsync(instances));

        _root.Children.Add(BuildCalendar());

        if (instances.Count == 0)
        {
            _root.Children.Add(Ui.Card(Ui.EmptyState(Ico.Cube, "还没有任何实例",
                "去「实例库」创建一个原版或 Fabric / Forge / NeoForge 实例，或者把实例文件夹添加到启动器。",
                "前往实例库", _ => Shell.Navigate(NavKey.Instances))));
        }
        else
        {
            _root.Children.Add(BuildTips());
        }
    }

    /// <summary>Java 是后台探测的，探测完成后单独刷新统计卡，避免「Java 运行时 0」一直挂着。</summary>
    public void OnJavaUpdated()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) return;
            _statsHost.Children.Clear();
            _statsHost.Children.Add(BuildStats(App.Instances.Instances));
        });
    }

    /// <summary>底部提示：把新手最容易踩的三个坑直接写出来，顺便补齐页面下方的视觉留白。</summary>
    private Control BuildTips()
    {
        var card = Ui.Card(new StackPanel { Spacing = 12 });
        var body = (StackPanel)card.Child!;
        body.Children.Add(new TextBlock { Text = "上手提示", FontSize = 13, FontWeight = FontWeight.SemiBold });

        var tips = new (string Icon, string Title, string Text)[]
        {
            (Ico.Java, "Java 版本要对得上", "1.20.5 之后需要 Java 21，1.17~1.20.4 需要 Java 17。设置里可以指定具体路径，不必改系统环境变量。"),
            (Ico.Memory, "内存别一把梭", "给 4~8 GB 通常就够；分配过大反而会让 GC 停顿变长。实例设置里可以单独覆盖。"),
            (Ico.Trend, "升级前先迁移", "实例库右上角「升级」会自动装新版本并把世界、配置、模组复制过去，旧实例原样保留。"),
        };
        foreach (var (icon, title, text) in tips)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            var badge = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                Background = Ui.Res("Panel2Brush"),
                VerticalAlignment = VerticalAlignment.Top,
                Child = Ui.Icon(icon, 15, "TextSecondaryBrush"),
            };
            row.Children.Add(badge);
            var stack = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 0, 0) };
            stack.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeight.SemiBold });
            stack.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
            body.Children.Add(row);
        }
        return card;
    }

    /// <summary>目录体检没通过时把原因摊开说，别让用户只看到「安装失败」四个字。</summary>
    private Control BuildHealthCard()
    {
        var body = new StackPanel { Spacing = 10 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        head.Children.Add(Ui.Icon(Ico.Warn, 17, "DangerBrush"));
        head.Children.Add(new TextBlock
        {
            Text = "目录体检没通过",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        body.Children.Add(head);

        foreach (var p in App.FirstRun.Problems)
        {
            body.Children.Add(new TextBlock
            {
                Text = "· " + p,
                FontSize = 11.5,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Ui.Button("修复目录权限", btn =>
        {
            var fixedAny = false;
            foreach (var dir in App.Settings.GameDirs.ToList())
                if (FsGuard.TryGrant(dir)) fixedAny = true;
            FsGuard.TryGrant(Paths.DataDir);
            Toast.Show(this, fixedAny ? "已尝试补权限，重启启动器后生效" : "补权限没成功，请把启动器加入安全软件白名单", fixedAny ? ToastKind.Info : ToastKind.Warning, 6000);
            _ = ReloadAsync();
        }, accent: true, icon: Ui.Icon(Ico.Shield, 14, "TextPrimaryBrush")));
        actions.Children.Add(Ui.Button("打开数据目录", _ => global::Quartzcraft.App.OpenUrl(Paths.DataDir), icon: Ui.Icon(Ico.Folder, 14)));
        body.Children.Add(actions);

        return Ui.Card(body);
    }

    private Control SectionHeader(string title, string hint)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 8, 2, 0) };
        grid.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold });
        var h = new TextBlock { Text = hint, FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(h, 1);
        grid.Children.Add(h);
        return grid;
    }

    // ---------------------------------------------------------------- Hero

    private Control BuildHero(McInstance? instance)
    {
        // 右栏给快速入口，固定 300px 就够；剩下的全给主卡。
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,300") };
        var card = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(20),
            MinHeight = 232,
            ClipToBounds = true,
        };
        // 列定义必须大写 Auto：写成 "auto" 不被解析，第二列会按 0 宽处理。
        // 封面设成 Auto 而不是固定宽度，让文字栏能拿到尽量多的剩余空间。
        var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };

        var left = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        if (instance is null)
        {
            left.Children.Add(new TextBlock { Text = "准备出发", FontSize = 30, FontWeight = FontWeight.Bold });
            left.Children.Add(new TextBlock
            {
                Text = "还没有可启动的实例。创建一个吧。",
                FontSize = 13,
                Foreground = Ui.Res("TextSecondaryBrush"),
            });
        }
        else
        {
            var tags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            tags.Children.Add(Ui.Pill(instance.LoaderText, "AccentBrush", "AccentBrushSofter"));
            tags.Children.Add(Ui.Pill(instance.Type == "release" ? "正式版" : instance.Type == "snapshot" ? "快照" : instance.Type));
            if (App.Recent.IsPinned($"instance|{instance.GameDir}|{instance.Name}|"))
                tags.Children.Add(Ui.Pill("已固定", "AccentBrush", "AccentBrushSofter"));
            left.Children.Add(tags);

            // 字号跟着可用宽度走：Hero 左栏在中窄窗口下只有 ~330px，
            // 原来固定 30px + MaxWidth 520，长实例名必然被截成「1.21.11-…」。
            var titleSize = (instance.DisplayName ?? instance.Name).Length > 14 ? 22.0 : 28.0;
            left.Children.Add(new TextBlock
            {
                Text = instance.DisplayName ?? instance.Name,
                FontSize = titleSize,
                FontWeight = FontWeight.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });
            left.Children.Add(new TextBlock
            {
                Text = $"{instance.Name} · {(instance.LastModified is { } lm ? "上次活动 " + Fmt.TimeAgo(lm) : "创建于 " + Fmt.TimeAgo(instance.ReleaseTime ?? DateTime.Now))}",
                FontSize = 12,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });

            // 用 WrapPanel 而不是横向 StackPanel：窗口窄时按钮自动折行，
            // 横向面板会把「启动游戏」挤出卡片边界直接看不见。
            var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var running = App.Launch.IsRunningInstance(instance);
            var play = new Button
            {
                Classes = { "primary" },
                Padding = new Thickness(24, 12),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        Ui.Icon(running ? Ico.Stop : Ico.Play, 15, "TextPrimaryBrush"),
                        new TextBlock
                        {
                            Text = running ? "结束游戏" : "启动游戏",
                            FontSize = 14.5,
                            FontWeight = FontWeight.Bold,
                            VerticalAlignment = VerticalAlignment.Center,
                            Foreground = Brushes.White,
                        },
                    },
                },
            };
            if (running)
            {
                // 运行中用暖色，和「启动」在视觉上区分开
                play.Background = Ui.Res("DangerBrush");
                ToolTip.SetTip(play, "游戏正在运行，点这里结束进程");
            }
            play.Click += async (_, _) => await Shell.ToggleGameAsync(instance);
            play.Margin = new Thickness(0, 0, 10, 8);
            buttons.Children.Add(play);

            var manage = Ui.Button("实例管理", _ => Shell.Navigate(NavKey.Instances, _selected), icon: Ui.Icon(Ico.Folder, 15));
            manage.Margin = new Thickness(0, 0, 10, 8);
            buttons.Children.Add(manage);

            var change = new Button { Classes = { "ghost" }, Content = new TextBlock { Text = "切换实例 ▾", FontSize = 12.5 }, Margin = new Thickness(0, 0, 0, 8) };
            change.Click += (_, _) => ShowInstancePicker(change);
            buttons.Children.Add(change);
            left.Children.Add(buttons);
        }

        inner.Children.Add(left);

        var art = new Border
        {
            Width = 180,
            Height = 190,
            CornerRadius = new CornerRadius(18),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(14, 0, 0, 0),
            ClipToBounds = true,
        };
        art.Child = BuildArt(instance);
        Grid.SetColumn(art, 1);
        inner.Children.Add(art);
        card.Child = inner;

        var right = BuildQuickActions();
        Grid.SetColumn(right, 1);
        right.Margin = new Thickness(16, 0, 0, 0);

        grid.Children.Add(card);
        grid.Children.Add(right);
        return grid;
    }

    private Control BuildArt(McInstance? instance)
    {
        if (instance?.BackgroundImage is { } bg && File.Exists(bg) && ImageUtil.Load(bg) is { } bitmap)
            return new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        if (instance?.IconPath is { } icon && File.Exists(icon) && ImageUtil.Load(icon) is { } iconBmp)
            return new Image { Source = iconBmp, Stretch = Stretch.Uniform, Margin = new Thickness(18) };

        // 默认：像素水晶渲染
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 10 };
        var badge = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(28),
            Background = Ui.Res("AccentBrushSofter"),
            Child = Ui.Icon(Ico.Cube, 46, "AccentBrush"),
        };
        panel.Children.Add(badge);
        panel.Children.Add(new TextBlock { Text = instance is null ? "Blaze Launcher" : (instance.JarText()), HorizontalAlignment = HorizontalAlignment.Center, Classes = { "faint" } });
        return panel;
    }

    private Control BuildQuickActions()
    {
        var panel = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Stretch };
        panel.Children.Add(QuickAction(Ico.Install, "安装版本", "原版 / Fabric / Forge / 快照", () => Shell.OnAddGame(null, new Avalonia.Interactivity.RoutedEventArgs())));
        panel.Children.Add(QuickAction(Ico.Server, "本地服务器", "一键创建并管理服务端", () => Shell.Navigate(NavKey.Server)));
        panel.Children.Add(QuickAction(Ico.Users, "陶瓦联机", "和好友一起玩，无需公网 IP", () => Shell.Navigate(NavKey.Link)));
        return panel;
    }

    private Control QuickAction(string icon, string title, string subtitle, Action onClick)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        panel.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("AccentBrushSofter"),
            Child = Ui.Icon(icon, 19, "AccentBrush"),
        });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        text.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        panel.Children.Add(text);

        var border = new Border { Classes = { "card", "hovercard" }, Child = panel, Padding = new Thickness(14) };
        border.PointerPressed += (_, _) => onClick();
        border.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        return border;
    }

    // ---------------------------------------------------------------- 最近游玩

    private Control BuildRecentRow(List<RecentEntry> entries)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var entry in entries)
            wrap.Children.Add(BuildRecentCard(entry));
        return wrap;
    }

    private Control BuildRecentCard(RecentEntry entry)
    {
        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Width = 236,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14),
        };
        var stack = new StackPanel { Spacing = 8 };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("auto,*,auto") };
        var icon = entry.Kind switch { "world" => Ico.Globe, "server" => Ico.Globe, _ => Ico.Cube };
        top.Children.Add(new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("AccentBrushSofter"),
            Child = Ui.Icon(icon, 17, "AccentBrush"),
        });
        stack.Children.Add(top);

        stack.Children.Add(new TextBlock { Text = Ui.Ellipsis(entry.Title, 18), FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock
        {
            Text = $"{entry.KindLabel} · {Ui.Ellipsis(entry.Subtitle ?? "", 22)}",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,auto") };
        var play = new Button
        {
            Classes = { "sm" },
            Padding = new Thickness(10, 5),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { Ui.Icon(Ico.Play, 12, "TextPrimaryBrush"), new TextBlock { Text = "进入", FontSize = 12 } },
            },
        };
        play.Click += async (_, _) => await PlayRecentAsync(entry);
        actions.Children.Add(play);

        var pin = new Button { Classes = { "icon" }, Width = 28, Height = 28, Content = Ui.Icon(Ico.Heart, 15, entry.Pinned ? "AccentBrush" : "TextMutedBrush") };
        ToolTip.SetTip(pin, entry.Pinned ? "取消固定" : "固定到首页");
        pin.Click += (_, _) =>
        {
            App.Recent.TogglePin(entry);
            _ = ReloadAsync();
        };
        Grid.SetColumn(pin, 1);
        actions.Children.Add(pin);
        stack.Children.Add(actions);

        card.Child = stack;
        return card;
    }

    private async Task PlayRecentAsync(RecentEntry entry)
    {
        var instance = App.Instances.FindByName(entry.Instance);
        if (instance is null)
        {
            await ReloadAsync();
            return;
        }
        await Shell.LaunchAsync(instance, new LaunchOptions
        {
            QuickPlayWorld = entry.Kind == "world" ? entry.Target : null,
            ServerAddress = entry.Kind == "server" ? entry.Target : null,
        });
    }

    // ---------------------------------------------------------------- 截图中心

    /// <summary>截图中心：汇总各实例 screenshots 目录的截图，按实例 → 存档归档，可放大查看。</summary>
    private async Task<Control> BuildScreenshotCenterAsync(List<McInstance> instances)
    {
        var shots = new List<ScreenshotService.Shot>();
        try
        {
            shots = await Task.Run(() => new ScreenshotService().ScanAll(instances));
        }
        catch (Exception ex) { Log.Warn("Shots", "扫描截图失败：" + ex.Message); }

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(2, 8, 2, 0) };
        head.Children.Add(new TextBlock { Text = "截图中心", FontSize = 15, FontWeight = FontWeight.SemiBold });
        var viewAll = Ui.Button("查看全部", btn => _ = Views.Dialogs.ScreenshotBrowserDialog.ShowAsync(Shell, App, null), icon: Ui.Icon(Ico.Image, 14));
        Grid.SetColumn(viewAll, 1);
        head.Children.Add(viewAll);

        var card = Ui.Card(new StackPanel { Spacing = 10 });
        var body = (StackPanel)card.Child!;
        body.Children.Add(head);
        body.Children.Add(new TextBlock
        {
            Text = shots.Count == 0
                ? "在游戏里按 F2 拍摄的截图会出现在这里，按实例与存档归档。"
                : $"共 {shots.Count} 张截图，来自 {shots.Select(s => s.InstanceName).Distinct().Count()} 个实例。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        if (shots.Count > 0)
        {
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var shot in shots.Take(10))
                wrap.Children.Add(BuildShotThumb(shot, shots));
            body.Children.Add(wrap);
        }
        return card;
    }

    private Control BuildShotThumb(ScreenshotService.Shot shot, List<ScreenshotService.Shot> list)
    {
        var stack = new StackPanel { Spacing = 4 };
        Control content = ImageUtil.LoadThumbnail(shot.Path, 300) is { } bmp
            ? new Image { Source = bmp, Stretch = Stretch.UniformToFill, Width = 168, Height = 94 }
            : new Panel { Children = { Ui.Icon(Ico.Image, 26, "TextMutedBrush") } };
        stack.Children.Add(new Border
        {
            Width = 168,
            Height = 94,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            ClipToBounds = true,
            Child = content,
        });
        stack.Children.Add(new TextBlock
        {
            Text = Ui.Ellipsis(shot.FileName, 20),
            FontSize = 10.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 10, 10),
            Child = stack,
        };
        card.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        card.PointerPressed += (_, _) =>
        {
            var index = list.IndexOf(shot);
            if (index >= 0)
                _ = Views.Dialogs.ScreenshotViewerWindow.ShowAsync(Shell, shot, list, index, () => _ = ReloadAsync());
        };
        ToolTip.SetTip(card, $"{shot.FileName}\n{shot.InstanceName} · {shot.WorldText}\n{shot.TakenAt:yyyy年M月d日 HH:mm}");
        return card;
    }

    // ---------------------------------------------------------------- 游戏日历

    private static readonly string[] WeekNames = { "一", "二", "三", "四", "五", "六", "日" };

    /// <summary>一格 = 一天，颜色深浅 = 当天玩得多久。最后一行固定是本周，向右是过去。</summary>
    private static IBrush DayBrush(int level, Color accent)
    {
        if (level <= 0) return Ui.Res("Panel2Brush");
        var a = level switch { 1 => 0.26, 2 => 0.46, 3 => 0.70, _ => 1.0 };
        return new SolidColorBrush(Color.FromArgb((byte)Math.Round(a * 255), accent.R, accent.G, accent.B));
    }

    private static int LevelOf(int minutes) => minutes switch
    {
        <= 0 => 0,
        <= 30 => 1,
        <= 90 => 2,
        <= 180 => 3,
        _ => 4,
    };

    private Control BuildCalendar()
    {
        var log = App.Plays;
        var accent = (Ui.Res("AccentBrush") as ISolidColorBrush)?.Color ?? Color.Parse("#4ADE80");

        var body = new StackPanel { Spacing = 12 };

        // 头部：标题 + 三个小指标
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleStack = new StackPanel { Spacing = 3 };
        titleStack.Children.Add(new TextBlock { Text = "游戏日历", FontSize = 13, FontWeight = FontWeight.SemiBold });
        titleStack.Children.Add(new TextBlock
        {
            Text = "标记每天有没有打开游戏，颜色越亮玩得越久。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        head.Children.Add(titleStack);

        var stats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (label, value) in new (string, string)[]
                 {
                     ("累计", $"{log.TotalDays} 天"),
                     ("连续", $"{log.CurrentStreak()} 天"),
                     ("近 30 天", $"{log.PlayedInLast(30)} 天"),
                 })
        {
            var one = new StackPanel { Spacing = 1 };
            one.Children.Add(new TextBlock { Text = value, FontSize = 15, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Right });
            one.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush"), HorizontalAlignment = HorizontalAlignment.Right });
            stats.Children.Add(one);
        }
        Grid.SetColumn(stats, 1);
        head.Children.Add(stats);
        body.Children.Add(head);

        // 网格：列 = 周，行 = 周一…周日
        const int weeks = 36;
        const double cell = 14;
        const double gap = 3;
        var today = DateTime.Today;
        // 找到本周周一，再往前退 (weeks-1) 周作为第一列的周一
        var thisMonday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var firstMonday = thisMonday.AddDays(-7 * (weeks - 1));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
        };

        // 星期标签列（和日期格子同一行，才能逐行对齐）
        var dayLabels = new StackPanel { Spacing = gap, Margin = new Thickness(0, 0, 8, 0) };
        foreach (var name in WeekNames)
        {
            dayLabels.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 10,
                Height = cell,
                Width = 14,
                Foreground = Ui.Res("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        Grid.SetRow(dayLabels, 1);
        grid.Children.Add(dayLabels);

        // 月份标签行 + 日期格子
        var monthRow = new Canvas { Height = 14, Width = weeks * (cell + gap) };
        var cells = new Canvas { Width = weeks * (cell + gap), Height = 7 * (cell + gap) };
        var lastMonth = -1;
        var lastLabelCol = -9;
        for (var w = 0; w < weeks; w++)
        {
            var monday = firstMonday.AddDays(w * 7);
            // 月份一变就贴标签，但至少隔 3 列，否则"5月""6月"会挤在一起
            if (monday.Month != lastMonth && w - lastLabelCol >= 3)
            {
                lastMonth = monday.Month;
                lastLabelCol = w;
                var label = new TextBlock { Text = $"{monday.Month}月", FontSize = 10, Foreground = Ui.Res("TextMutedBrush") };
                Canvas.SetLeft(label, w * (cell + gap));
                monthRow.Children.Add(label);
            }
            for (var d = 0; d < 7; d++)
            {
                var day = monday.AddDays(d);
                var minutes = log.MinutesOn(day);
                var level = LevelOf(minutes);
                var isToday = day == today;
                var isFuture = day > today;

                var box = new Border
                {
                    Width = cell,
                    Height = cell,
                    CornerRadius = new CornerRadius(4),
                    Background = isFuture ? Brushes.Transparent : DayBrush(level, accent),
                    BorderThickness = new Thickness(isToday ? 1.4 : 0),
                    BorderBrush = isToday ? Ui.Res("TextPrimaryBrush") : Brushes.Transparent,
                    Opacity = isFuture ? 0.25 : 1,
                };
                if (!isFuture)
                {
                    box.BorderThickness = new Thickness(isFuture ? 0 : 0.8);
                    box.BorderBrush = level == 0
                        ? Ui.Res("BorderBrushSoft")
                        : new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B));
                }
                ToolTip.SetTip(box, isFuture
                    ? $"{day:M月d日} 还没到"
                    : minutes > 0 ? $"{day:yyyy年M月d日} 游玩了 {minutes} 分钟" : $"{day:M月d日} 没有游玩");
                Canvas.SetLeft(box, w * (cell + gap));
                Canvas.SetTop(box, d * (cell + gap));
                cells.Children.Add(box);
            }
        }
        Grid.SetColumn(monthRow, 1);
        grid.Children.Add(monthRow);
        Grid.SetColumn(cells, 1);
        Grid.SetRow(cells, 1);
        grid.Children.Add(cells);
        body.Children.Add(grid);

        // 图例
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right };
        legend.Children.Add(new TextBlock { Text = "少", FontSize = 10, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
        for (var i = 0; i <= 4; i++)
            legend.Children.Add(new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(3),
                Background = DayBrush(i, accent),
                BorderThickness = new Thickness(i == 0 ? 0.8 : 0),
                BorderBrush = Ui.Res("BorderBrushSoft"),
            });
        legend.Children.Add(new TextBlock { Text = "多", FontSize = 10, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(legend);

        return Ui.Card(body);
    }


    // ---------------------------------------------------------------- 统计

    private Control BuildStats(List<McInstance> instances)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), Margin = new Thickness(0, 8, 0, 0) };
        var javaCount = App.Java.CachedCount;
        var stats = new (string Label, string Value, string Icon)[]
        {
            ("实例总数", instances.Count.ToString(), Ico.Library),
            ("Java 运行时", javaCount.ToString(), Ico.Java),
            ("已安装服务器", App.Servers.Store.Servers.Count.ToString(), Ico.Server),
            ("启动器数据", Paths.DataDir, Ico.Folder),
        };
        for (var i = 0; i < stats.Length; i++)
        {
            var (label, value, icon) = stats[i];
            var stack = new StackPanel { Spacing = 4 };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(Ui.Icon(icon, 14, "TextMutedBrush"));
            row.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(row);
            var valueText = new TextBlock
            {
                Text = label == "启动器数据" ? System.IO.Path.GetFileName(value.TrimEnd('\\', '/')) : value,
                FontSize = label == "启动器数据" ? 12.5 : 20,
                FontWeight = FontWeight.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            // 卡片宽度放不下完整路径，完整值放提示里
            if (label == "启动器数据") ToolTip.SetTip(valueText, value);
            stack.Children.Add(valueText);
            var card = new Border { Classes = { "card2" }, Child = stack, Margin = new Thickness(i == 0 ? 0 : 10, 0, 0, 0) };
            Grid.SetColumn(card, i);
            grid.Children.Add(card);
        }
        return grid;
    }

    // ---------------------------------------------------------------- 交互

    private void ShowInstancePicker(Button anchor)
    {
        var flyout = new MenuFlyout();
        var instances = App.Instances.Instances;
        if (instances.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = "（没有实例）", IsEnabled = false });
        }
        foreach (var instance in instances)
        {
            var item = new MenuItem { Header = $"{instance.DisplayName ?? instance.Name}  ·  {instance.Name}" };
            item.Click += (_, _) =>
            {
                _selected = instance;
                _ = ReloadAsync();
            };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(anchor);
    }

    private async Task LaunchSelectedAsync(bool server)
    {
        if (_selected is null)
        {
            Shell.Navigate(NavKey.Instances);
            return;
        }
        await Shell.LaunchAsync(_selected, new LaunchOptions
        {
            ServerAddress = server ? _selected.ServerAddress : null,
        });
    }
}

internal static class InstanceTextExtensions
{
    public static string JarText(this McInstance instance) => instance.Loaders.Count == 0 ? "原版 " + (instance.InheritsFrom ?? instance.VersionId) : instance.VersionId;
}
