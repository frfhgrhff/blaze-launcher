using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Home;

namespace Quartzcraft.Views.Pages;

/// <summary>首页：最近游玩、当前实例大卡、账号与快速入口、游戏日历。</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "重载闸门 SemaphoreSlim 是纯托管对象，页面随导航回收，不持有非托管句柄。")]
public sealed class HomePage : PageBase
{
    /// <summary>页面根内容。用固定顺序的宿主容器拼装，刷新时只换内容，不改变区块顺序。</summary>
    private readonly StackPanel _content = new() { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };

    private readonly StackPanel _headerHost = new();
    private readonly HomePinnedPanel _pinnedPanel;   // 固定世界/服务器/实例
    /// <summary>启动结果卡片（失败 / 取消）的固定位置：刷新首页时只重建内容，不重建容器。</summary>
    private readonly StackPanel _bannerHost = new() { Spacing = 10 };
    private readonly StackPanel _statsHost = new();
    private readonly StackPanel _calendarHost = new();
    /// <summary>联网状态条：只在有服务连不上时显示，正常时不占地方。</summary>
    private readonly StackPanel _netHost = new() { Spacing = 8 };
    // （日历仍在下方单独显示）
    private readonly HomeCalendarPanel _calendarPanel;
    private McInstance? _selected;
    private LaunchOutcome? _lastOutcome;

    /// <summary>
    /// 刷新串行闸门。首页有多个触发源（刷新按钮、游戏启停、截图删除、启动结果横幅），
    /// 两次 ReloadAsync 交错时会对同一个宿主重复 Add 子控件（“already has a visual parent”），
    /// 而 UI 线程未处理异常会直接结束进程。这里保证同一时刻只有一个刷新在跑；
    /// 后到的请求把序号推大，正在跑的那次跑完就发现序号过期，直接让位给下一轮。
    /// </summary>
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private int _reloadSeq;

    public HomePage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _pinnedPanel = new HomePinnedPanel(app, shell);
        _calendarPanel = new HomeCalendarPanel(app);

        // 顺序固定：标题 → 最近游玩（钉在首页顶部）→ 启动失败卡片 → 实例大卡 → 其余区块。
        // 最近游玩用常驻宿主，刷新只重建宿主内部，所以不会被其它区块挤走。

        // 日历整体包一张卡片：之前只有内部的空状态/日历本体有底色，
        // 「游戏日历」标题直接浮在壁纸上，浅色主题下几乎看不清。
        _calendarHost.Children.Add(Ui.Card(_calendarPanel, "16"));

        _content.Children.Add(_headerHost);
        _content.Children.Add(_pinnedPanel);
        _content.Children.Add(_bannerHost);
        _content.Children.Add(_netHost);


        _content.Children.Add(_calendarHost);

        // 根节点就是滚动容器：内容再长也只在自己这一栏里滚，不会挤压左右两栏。
        // 横向禁用滚动 + Stretch，宽度永远等于页面可用宽度，不写死任何超过父容器的尺寸。
        Content = new ScrollViewer
        {
            Content = _content,
            Padding = new Thickness(28, 4, 28, 28),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        App.Java.Updated += OnJavaUpdated;

        // 启动进度：交给窗口级的独立视图渲染到启动浮层（首页可能被重建，视图只挂一份），
        // 首页自己只负责「失败后留在界面上」的那张卡。
        LaunchProgressView.Attach(app, shell);
        App.Launch.LaunchFinished += OnLaunchFinished;
    }

    public override void OnNavigatedAway()
    {
        // 页面会被回收：结果订阅要解绑，否则旧页面被事件一直拖住。
        App.Launch.LaunchFinished -= OnLaunchFinished;
        App.Java.Updated -= OnJavaUpdated;
        base.OnNavigatedAway();
    }

    /// <summary>
    /// 刷新联网状态条。
    ///
    /// 只在「有服务连不上」时才显示 —— 一切正常时不该在首页占一块位置。
    /// 文案来自 Connectivity.Summary()，会区分「全不通（本地网络）」和
    /// 「部分不通（特定服务被限制）」，比原来各页面各自的「无法连接」有用得多。
    /// </summary>
    private async Task RefreshNetworkAsync()
    {
        try
        {
            var report = await Connectivity.CheckAsync();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _netHost.Children.Clear();
                if (report.AllOk) return;
                _netHost.Children.Add(BuildNetCard(report));
            });
        }
        catch (Exception ex) { Log.Debug("Home", "联网检测失败：" + ex.Message); }
    }

    private Control BuildNetCard(Connectivity.Report report)
    {
        var stack = new StackPanel { Spacing = 7 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        head.Children.Add(Ui.Icon(Ico.Warn, 14, report.AnyOk ? "WarningBrush" : "DangerBrush"));
        head.Children.Add(new TextBlock
        {
            Text = report.AnyOk ? "部分服务连不上" : "网络似乎不通",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        stack.Children.Add(new TextBlock
        {
            Text = report.Summary(),
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
        });

        // 逐条列出各服务的探测结果，用户能一眼看出是哪个挂了
        var detail = new WrapPanel();
        foreach (var p in report.Probes)
        {
            var color = p.Ok ? "SuccessBrush" : "DangerBrush";
            var text = p.Ok ? $"{p.Name} 正常（{p.ElapsedMs} ms）" : $"{p.Name} 不通（{p.Error}）";
            detail.Children.Add(new Border
            {
                Classes = { "pill" },
                Margin = new Thickness(0, 0, 6, 4),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10.5,
                    Foreground = Ui.Res(color),
                },
            });
        }
        stack.Children.Add(detail);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Ui.Button("重新检测", b => _ = RefreshNetworkAsync(), icon: Ui.Icon(Ico.Refresh, 13)));
        actions.Children.Add(Ui.Button("打开下载设置", b => Shell.Navigate(NavKey.Settings), icon: Ui.Icon(Ico.Settings, 13)));
        stack.Children.Add(actions);

        return Ui.Card(stack, "14");
    }

    private Control BuildHeader()
    {
        var refreshBtn = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Refresh, 15) };
        ToolTip.SetTip(refreshBtn, "刷新实例");
        refreshBtn.Click += async (_, _) => await ReloadAsync();

        var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(28, 8, 28, 12) };
        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock { Text = Greeting(), FontSize = 21, FontWeight = FontWeight.SemiBold });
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
        var seq = Interlocked.Increment(ref _reloadSeq);
        await _reloadGate.WaitAsync();
        try
        {
            // 等待期间又来了新的刷新请求：这一轮已经过时，直接让位，避免白跑一次扫描。
            if (seq != Volatile.Read(ref _reloadSeq)) return;

            RefreshLaunchBanner();
            var instances = await App.Instances.ScanAsync();
            _selected ??= App.Instances.FindByName(App.Settings.SelectedInstance ?? "") ?? instances.FirstOrDefault();

            _headerHost.Children.Clear();
            _headerHost.Children.Add(BuildHeader());

            // 最近游玩常驻顶部：只刷新内容，位置永远在标题下方第一块。
            _pinnedPanel.Refresh();

            // 联网状态：只在有服务连不上时才画出来，正常时这块是空的。
            _ = RefreshNetworkAsync();


            // health / stats 区块已从首页移除（首页只留固定世界/服务器/实例 + 日历）






            // 游戏日历按 PlayLog 的真实记录重建（当月热力图 + 当天明细）。
            _calendarPanel.Refresh();
        }
        catch (Exception ex)
        {
            // 刷新失败只影响这一屏，绝不能把异常抛到 UI 线程把启动器带走。
            Log.Warn("Home", "刷新首页失败：" + ex.Message);
        }
        finally
        {
            _reloadGate.Release();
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

    // ---------------------------------------------------------------- 启动结果

    /// <summary>
    /// 启动结束：失败留一张卡片在首页顶部，写明卡在哪个阶段、原因、用时；成功/取消则清掉旧卡片。
    /// 卡片不会自己消失，直到下一次启动或用户点「忽略」。
    /// </summary>
    private void OnLaunchFinished(LaunchOutcome outcome)
    {
        // 取消是用户自己的选择，不必留一张红卡片；只在失败时保留阶段与原因。
        _lastOutcome = outcome.Success || outcome.Cancelled ? null : outcome;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) RefreshLaunchBanner();
        });
    }

    private void RefreshLaunchBanner()
    {
        _bannerHost.Children.Clear();
        if (_lastOutcome is { } outcome && !outcome.Success)
            _bannerHost.Children.Add(BuildLaunchBanner(outcome));
    }

    private Control BuildLaunchBanner(LaunchOutcome outcome)
    {
        var body = new StackPanel { Spacing = 7 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        head.Children.Add(Ui.Icon(Ico.Warn, 15, "DangerBrush"));
        head.Children.Add(new TextBlock
        {
            Text = "上次启动失败",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        body.Children.Add(head);

        var count = outcome.Total > 0 ? $" · {outcome.Done:N0} / {outcome.Total:N0}" : "";
        body.Children.Add(new TextBlock
        {
            Text = $"卡在 阶段 {outcome.StageIndex}/{outcome.StageCount} · {outcome.StageName}{count} · 用时 {outcome.Elapsed.TotalSeconds:0.0}s",
            FontSize = 12,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18.6,   // 中文长句需要更宽松的行高
        });
        body.Children.Add(new TextBlock
        {
            Text = outcome.Detail,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
        });
        if (!string.IsNullOrWhiteSpace(outcome.Error))
            body.Children.Add(new TextBlock
            {
                Text = outcome.Error,
                FontSize = 11.5,
                Foreground = Ui.Res("DangerBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
            });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Ui.Button("查看日志", _ => global::Quartzcraft.App.OpenUrl(Paths.LogsDir),
            icon: Ui.Icon(Ico.Folder, 14)));
        actions.Children.Add(Ui.Button("忽略", _ =>
        {
            _lastOutcome = null;
            RefreshLaunchBanner();
        }));
        body.Children.Add(actions);

        return Ui.Card(body);
    }

    /// <summary>目录体检没通过时把原因摊开说，别让用户只看到「安装失败」四个字。</summary>
    private Control BuildHealthCard()
    {
        var body = new StackPanel { Spacing = 10 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        head.Children.Add(Ui.Icon(Ico.Warn, 15, "DangerBrush"));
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
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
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

    // ---------------------------------------------------------------- Hero

    private Control BuildHero(McInstance? instance)
    {
        // 主卡独占整行，快速入口放到卡片下方做三等分：不再固定 300px 右栏，
        // 窄窗口（基准 1240 的可用宽度）下也不会把标题和按钮挤出去。
        var stack = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        var card = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(11),
            MinHeight = 200,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        // 列定义必须大写 Auto：写成 "auto" 不被解析，第二列会按 0 宽处理。
        // 封面设成 Auto 而不是固定宽度，让文字栏能拿到尽量多的剩余空间。
        var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };

        var left = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        if (instance is null)
        {
            left.Children.Add(new TextBlock { Text = "没有可启动的实例", FontSize = 22, FontWeight = FontWeight.SemiBold });
            var make = new Button
            {
                Classes = { "primary" },
                Padding = new Thickness(18, 10),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"),
                        new TextBlock { Text = "新建实例", FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White },
                    },
                },
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 0),
            };
            make.Click += (_, _) => Shell.Navigate(NavKey.Instances);
            left.Children.Add(make);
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
            Width = 160,
            Height = 170,
            CornerRadius = new CornerRadius(10),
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

        stack.Children.Add(card);
        stack.Children.Add(BuildQuickActions());
        return stack;
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "位图所有权移交给 Image/Border 控件，由控件负责释放，外部再 Dispose 会打断绘制。")]
    private Control BuildArt(McInstance? instance)
    {
        if (instance?.BackgroundImage is { } bg && File.Exists(bg) && ImageUtil.Load(bg) is { } bitmap)
            return new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        if (instance?.IconPath is { } icon && File.Exists(icon) && ImageUtil.Load(icon) is { } iconBmp)
            return new Image { Source = iconBmp, Stretch = Stretch.Uniform, Margin = new Thickness(18) };

        // 默认：像素水晶渲染
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var badge = new Border
        {
            Width = 84,
            Height = 84,
            CornerRadius = new CornerRadius(20),
            Background = Ui.Res("Panel2Brush"),
            Child = Ui.Icon(Ico.Cube, 40, "TextSecondaryBrush"),
        };
        panel.Children.Add(badge);
        return panel;
    }

    private Control BuildQuickActions()
    {
        // 三等分星号列：宽度跟着父容器走，卡片自身不写死宽度。
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var items = new (string Icon, string Title, Action OnClick)[]
        {
            (Ico.Install, "安装版本", () => Shell.OnAddGame(null, new Avalonia.Interactivity.RoutedEventArgs())),
            (Ico.Server, "本地服务器", () => Shell.Navigate(NavKey.Server)),
            (Ico.Users, "陶瓦联机", () => Shell.Navigate(NavKey.Link)),
        };
        for (var i = 0; i < items.Length; i++)
        {
            var card = QuickAction(items[i].Icon, items[i].Title, items[i].OnClick);
            card.Margin = new Thickness(0, 0, i == items.Length - 1 ? 0 : 12, 0);
            Grid.SetColumn(card, i);
            grid.Children.Add(card);
        }
        return grid;
    }

    private Control QuickAction(string icon, string title, Action onClick)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11 };
        panel.Children.Add(new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            Child = Ui.Icon(icon, 15, "TextSecondaryBrush"),
        });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.Medium });
        panel.Children.Add(text);

        var border = new Border { Classes = { "card", "hovercard" }, Child = panel, Padding = new Thickness(14) };
        border.PointerPressed += (_, _) => onClick();
        border.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        return border;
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

        if (shots.Count == 0) return new Panel { IsVisible = false };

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
            Text = $"共 {shots.Count} 张截图",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var shot in shots.Take(10))
            wrap.Children.Add(BuildShotThumb(shot, shots));
        body.Children.Add(wrap);
        return card;
    }

    private Control BuildShotThumb(ScreenshotService.Shot shot, List<ScreenshotService.Shot> list)
    {
        var stack = new StackPanel { Spacing = 4 };
        Control content = ImageUtil.LoadThumbnail(shot.Path, 300) is { } bmp
            ? new Image { Source = bmp, Stretch = Stretch.UniformToFill, Width = 168, Height = 94 }
            : new Panel { Children = { Ui.Icon(Ico.Image, 24, "TextMutedBrush") } };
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
}

internal static class InstanceTextExtensions
{
    public static string JarText(this McInstance instance) => instance.Loaders.Count == 0 ? "原版 " + (instance.InheritsFrom ?? instance.VersionId) : instance.VersionId;
}
