using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>实例库：左侧实例卡片列表，右侧实例详情（概览 / 世界 / 资源包 / 光影 / 模组 / 日志 / 截图 / 服务器 / 联机）。</summary>
public sealed class InstancesPage : PageBase
{
    private readonly Border _detailPanel = new() { Classes = { "card" }, Padding = new Thickness(0) };
    private readonly TextBox _search = new() { Watermark = "搜索实例…", MinHeight = 34 };
    private McInstance? _selected;
    private int _tabIndex;
    /// <summary>搜索防抖：每按一个键就全量重渲染列表，实例多时会明显卡顿。</summary>
    private Avalonia.Threading.DispatcherTimer? _searchDebounce;

    /// <summary>渲染代际：每次重画总览就 +1，旧的分批补帧任务发现代际变了就自己退出。</summary>
    private int _renderGen;
    private readonly StackPanel _detailContent = new() { Spacing = 12 };
    private readonly ScrollViewer _detailScroll;
    private Control? _emptyView;

    // 两级视图：总览（实例网格） / 管理（详情）
    private bool _inManageView;
    private Control? _detailHost;
    private Control? _overviewGrid;
    private readonly StackPanel _overviewPanel = new() { Spacing = 12 };

    // 实例库总览的视图状态：分组标签、排序方式、分组过滤、紧凑/卡片
    private string? _activeGroup;
    private int _overviewSort;
    private int _overviewGroupFilter;
    private bool _overviewCompact;

    /// <summary>
    /// 实例详情页的标签页。
    /// 已去掉「概览」—— 头部已经显示版本 / 加载器 / 内存等关键信息，
    /// 再给一页重复罗列只是占地方。
    /// </summary>
    private static readonly (string Title, string Icon)[] Tabs =
    {
        ("世界", Ico.Globe), ("资源包", Ico.Layers), ("光影", Ico.Sparkle),
        ("模组", Ico.Mod), ("日志", Ico.Console), ("截图", Ico.Camera), ("服务器", Ico.Server),
        ("联机", Ico.Users), ("版本", Ico.Install),
    };

    /// <summary>标签标题（截图文件名要用）。</summary>
    public static int TabCount => Tabs.Length;

    public static string TabTitle(int index) =>
        index >= 0 && index < Tabs.Length ? Tabs[index].Title : index.ToString();

    /// <summary>开发用：切到指定子页并等待渲染完成。</summary>
    public async Task ShowTabForShotsAsync(int index)
    {
        // 截图 / 自检要直接看子页，必须先切到管理视图，
        // 否则会拍到总览（两级视图改造后容易漏这一步）。
        _inManageView = true;
        _tabIndex = Math.Clamp(index, 0, Tabs.Length - 1);
        await RenderDetailAsync();
        ApplyViewMode();
    }

    public InstancesPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        // 视图偏好从设置恢复：排序 / 分组筛选 / 卡片或紧凑
        _overviewSort = App.Settings.InstanceSort;
        _overviewGroupFilter = App.Settings.InstanceGroupFilter;
        _overviewCompact = App.Settings.InstanceCompact;
        // 外层：总览 / 管理 两种视图叠在同一格，用可见性切换
        var root = new Grid();

        // ---------- 总览视图：只有一个实例网格 ----------
        _overviewGrid = new ScrollViewer
        {
            Content = _overviewPanel,
            Padding = new Thickness(28, 8, 28, 28),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        root.Children.Add(_overviewGrid);

        // ---------- 管理视图：只显示当前实例，不再保留左侧实例列表 ----------
        // 用户要求：实例库只看实例；点进某个实例后只显示它自己的管理信息，
        // 不要再把其它实例列在左边（那是「版本管理」和「实例库」混在一起）。
        var detailScroll = new ScrollViewer { Content = _detailContent, Padding = new Thickness(4) };
        _detailScroll = detailScroll;
        _detailPanel.Child = detailScroll;
        var detailHost = new Border
        {
            Background = Ui.Res("PanelBrush"),
            CornerRadius = new CornerRadius(18),
            Margin = new Thickness(24, 8, 24, 24),
            Child = _detailPanel,
        };
        _detailHost = detailHost;
        root.Children.Add(detailHost);

        Content = root;
        _search.TextChanged += (_, _) => DebounceSearch();
        ApplyViewMode();
    }

    /// <summary>
    /// 当前是否处在「实例管理」视图（false = 实例库总览）。
    ///
    /// 用户反馈：实例库一进来就是左右分栏、右边直接摊开某实例的管理页，
    /// 信息过载。现在改成两级：
    ///   · 实例库 → 只有实例网格（卡片列表），一眼看全；
    ///   · 点某个实例 → 才进入实例管理（左边列表收起为窄栏、右边是详情页）。
    /// 这样「总览」和「管理」是两次明确的进入动作，不会一进来就迷路。
    /// </summary>

    /// <summary>进入实例管理视图。</summary>
    private void EnterManageView(McInstance instance)
    {
        _inManageView = true;
        _selected = instance;
        App.Settings.SelectedInstance = instance.Name;
        App.Settings.Save();
        ApplyViewMode();
        _ = RenderDetailAsync();
    }

    /// <summary>返回实例库总览。</summary>
    private void ExitManageView()
    {
        _inManageView = false;
        ApplyViewMode();
    }

    /// <summary>根据视图模式切换左右两栏的可见性。</summary>
    private void ApplyViewMode()
    {
        if (_detailHost is null || _overviewGrid is null) return;
        // 管理视图：整页只显示当前实例详情；总览视图：整页只显示实例网格。
        // 两者是互斥的整页切换，不再有「左边列表 + 右边详情」的并排布局。
        _detailHost.IsVisible = _inManageView;
        _overviewGrid.IsVisible = !_inManageView;
    }


    private void ShowMoreMenu(Button anchor)
    {
        var menu = new MenuFlyout();
        var addFolder = new MenuItem { Header = "添加游戏目录…" };
        addFolder.Click += (_, _) => _ = AddGameDirAsync();
        menu.Items.Add(addFolder);
        var import = new MenuItem { Header = "导入实例压缩包…" };
        import.Click += (_, _) => _ = ImportInstanceAsync();
        menu.Items.Add(import);
        var modpack = new MenuItem { Header = "导入整合包（.mrpack / CurseForge）…" };
        modpack.Click += (_, _) => _ = ImportModpackAsync();
        menu.Items.Add(modpack);
        var refresh = new MenuItem { Header = "重新扫描" };
        refresh.Click += (_, _) => _ = RefreshAsync();
        menu.Items.Add(refresh);
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "打开游戏目录" };
        open.Click += (_, _) => global::Quartzcraft.App.OpenUrl(App.CurrentGameDir);
        menu.Items.Add(open);
        menu.ShowAt(anchor);
    }

    /// <summary>离开页面时停掉搜索防抖计时器。</summary>
    public override void OnNavigatedAway()
    {
        _searchDebounce?.Stop();
        _searchDebounce = null;
    }

    public override async Task LoadAsync()
    {
        // 从侧边栏点「实例库」进来 → 先在总览（只看实例网格），
        // 点具体实例才进管理页。这样不会一进来就被详情页的信息淹没。
        _inManageView = false;
        await RefreshAsync();
        ApplyViewMode();
    }

    public async Task RefreshAsync()
    {
        await App.Instances.ScanAsync();
        App.Servers.Discover();
        if (_selected is not null)
            _selected = App.Instances.Find(_selected.GameDir, _selected.Name) ?? App.Instances.Instances.FirstOrDefault();
        _selected ??= App.Instances.Instances.FirstOrDefault();
        await RenderListAsync();
        if (_inManageView) await RenderDetailAsync();
        ApplyViewMode();
    }

    /// <summary>从侧边栏 / 首页「实例管理」直接进入某个实例的管理页。</summary>
    public async Task OpenInstanceAsync(McInstance instance)
    {
        _selected = App.Instances.Find(instance.GameDir, instance.Name) ?? instance;
        _tabIndex = 0;
        _inManageView = true;
        App.Settings.SelectedInstance = instance.Name;
        App.Settings.Save();
        await RenderListAsync();
        await RenderDetailAsync();
        ApplyViewMode();
    }
    public void RefreshConsole()
    {
        if (_tabIndex == 4) _ = RenderDetailAsync();
    }

    // ---------------------------------------------------------------- 列表


    /// <summary>
    /// 实例库总览：把每个实例摊成一张大卡片（图标 + 名称 + 版本 + 最近游玩 + 启动按钮）。
    /// 点击卡片任意位置进入「实例管理」，点卡片上的「直接启动」则不进管理页直接开游戏。
    /// </summary>
    private void RenderOverview()
    {
        // 每次重画都推进代际：上一次还没补完的分批任务会自动作废
        var gen = ++_renderGen;

        _overviewPanel.Children.Clear();

        var keyword = _search.Text?.Trim() ?? "";
        var all = App.Instances.Instances
            .Where(i => string.IsNullOrEmpty(keyword)
                        || i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (i.DisplayName ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (i.Group ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => App.Stats.Get(i).LastLaunch ?? DateTime.MinValue)
            .ThenBy(i => i.DisplayName ?? i.Name, StringComparer.CurrentCulture)
            .ToList();

        // ---------- 顶部标签栏：全部实例 / 整合包 / 服务器 / 自定义 ----------
        // 分组标签由实例自己的 Group 字段驱动；不写死分类，用户设了分组就出现。
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var groups = new List<string>();
        foreach (var g in App.Instances.Instances
                     .Select(i => i.Group?.Trim() ?? "")
                     .Where(g => g.Length > 0)
                     .Distinct(StringComparer.CurrentCultureIgnoreCase))
            groups.Add(g);

        Control MakeTab(string label, bool active, Action onClick)
        {
            var btn = new Button
            {
                Classes = { "tab" },
                Background = active ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
                BorderBrush = active ? Ui.Res("AccentBrush") : Brushes.Transparent,
                Content = new TextBlock { Text = label, FontSize = 12.5 },
            };
            btn.Click += (_, _) => onClick();
            return btn;
        }

        tabs.Children.Add(MakeTab("全部实例", _activeGroup is null, () => { _activeGroup = null; RenderOverview(); }));
        foreach (var g in groups)
        {
            var captured = g;
            tabs.Children.Add(MakeTab(g, _activeGroup == captured, () =>
            {
                _activeGroup = _activeGroup == captured ? null : captured;
                RenderOverview();
            }));
        }
        _overviewPanel.Children.Add(tabs);

        // ---------- 搜索行 + 右侧动作按钮 ----------
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 12, 0, 0) };

        var searchBox = new TextBox
        {
            Watermark = "搜索",
            MinHeight = 34,
            Text = keyword,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        searchBox.TextChanged += (_, _) => _search.Text = searchBox.Text;
        Grid.SetColumn(searchBox, 0);
        searchRow.Children.Add(searchBox);

        var newGroup = Ui.Button("新建分组", b => { _ = CreateGroupAsync(); }, icon: Ui.Icon(Ico.Plus, 13));
        newGroup.Margin = new Thickness(0, 0, 8, 0);
        newGroup.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(newGroup, 1);
        searchRow.Children.Add(newGroup);

        var create = Ui.Button("创建新实例", b => { _ = CreateInstanceAsync(); }, accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
        create.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(create, 2);
        searchRow.Children.Add(create);
        _overviewPanel.Children.Add(searchRow);

        // ---------- 工具行：排序 / 筛选 / 分组 / 视图 ----------
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 12, 0, 12),
        };

        var sort = new ComboBox
        {
            MinHeight = 30,
            Width = 110,
            SelectedIndex = _overviewSort,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new List<string> { "名称", "最近游玩", "版本", "内存" },
        };
        sort.SelectionChanged += (_, _) =>
        {
            if (sort.SelectedIndex < 0 || sort.SelectedIndex == _overviewSort) return;
            _overviewSort = sort.SelectedIndex;
                App.Settings.InstanceSort = _overviewSort;   // 记住用户的选择，下次进来不用重设
                App.Settings.Save();
            RenderOverview();
        };
        tools.Children.Add(sort);

        tools.Children.Add(new Border
        {
            Width = 1,
            Height = 18,
            Background = Ui.Res("BorderBrushSoft"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0),
        });

        var groupFilter = new ComboBox
        {
            MinHeight = 30,
            Width = 120,
            SelectedIndex = 0,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new List<string> { "分组：全部", "只看已分组", "只看未分组" },
        };
        groupFilter.SelectionChanged += (_, _) =>
        {
            if (groupFilter.SelectedIndex < 0 || groupFilter.SelectedIndex == _overviewGroupFilter) return;
            _overviewGroupFilter = groupFilter.SelectedIndex;
                App.Settings.InstanceGroupFilter = _overviewGroupFilter;
                App.Settings.Save();
            RenderOverview();
        };
        tools.Children.Add(groupFilter);

        var viewToggle = new Button
        {
            Classes = { "icon" },
            Content = Ui.Icon(_overviewCompact ? Ico.Layers : Ico.Library, 15),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(viewToggle, _overviewCompact ? "切换到卡片视图" : "切换到紧凑列表");
            viewToggle.Click += (_, _) =>
            {
                _overviewCompact = !_overviewCompact;
                App.Settings.InstanceCompact = _overviewCompact;
                App.Settings.Save();
                RenderOverview();
            };
        tools.Children.Add(viewToggle);

        _overviewPanel.Children.Add(tools);

        // ---------- 实例列表 ----------
        // 按分组过滤（标签栏与下拉框叠加生效）
        var filtered = all.Where(i =>
        {
            if (_activeGroup is not null)
                return string.Equals((i.Group ?? "").Trim(), _activeGroup, StringComparison.CurrentCultureIgnoreCase);
            return _overviewGroupFilter switch
            {
                1 => !string.IsNullOrWhiteSpace(i.Group),
                2 => string.IsNullOrWhiteSpace(i.Group),
                _ => true,
            };
        }).ToList();

        filtered = _overviewSort switch
        {
            1 => filtered.OrderByDescending(i => App.Stats.Get(i).LastLaunch ?? DateTime.MinValue).ToList(),
            2 => filtered.OrderBy(i => i.VersionId ?? "", StringComparer.CurrentCultureIgnoreCase).ToList(),
            3 => filtered.OrderByDescending(i => i.MemoryMb ?? 0).ToList(),
            _ => filtered.OrderBy(i => i.DisplayName ?? i.Name, StringComparer.CurrentCulture).ToList(),
        };

        if (filtered.Count == 0)
        {
            _overviewPanel.Children.Add(Ui.Card(Ui.EmptyState(Ico.Library,
                all.Count == 0 ? "还没有实例" : "这个分类下没有实例",
                all.Count == 0
                    ? "新建一个原版实例开始，下载器会自动补齐所有游戏文件。"
                    : "换个标签或清空搜索条件试试。",
                all.Count == 0 ? "新建实例" : null,
                all.Count == 0 ? b => { _ = CreateInstanceAsync(); } : null), "16"));
            return;
        }

        if (_overviewCompact)
        {
            // 紧凑列表：一行一个实例，适合实例很多时快速扫
            var list = new StackPanel { Spacing = 6 };
            AddBatched(list, filtered, i => OverviewRow(i), gen);
            _overviewPanel.Children.Add(list);
        }
        else
        {
            // 卡片流：与截图一致，每个实例一张横向小卡片，自动换行
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            AddBatched(wrap, filtered, i => OverviewCard(i), gen);
            _overviewPanel.Children.Add(wrap);
        }
    }

    /// <summary>按当前排序/分组状态取实例列表（供子视图复用）。</summary>
    /// <summary>
    /// 分批添加子控件，避免一次性创建上百个卡片把 UI 线程卡住。
    ///
    /// 每个卡片要建图标、若干文本块、按钮和事件订阅。实例多的时候
    /// （50+）一次性全部创建会让切到实例库明显停顿。
    /// 这里先同步添加第一批（让用户立刻看到内容），剩下的用 Dispatcher
    /// 按帧分批补齐 —— 视觉上是「列表快速填充」，而不是「界面卡住一秒」。
    /// </summary>
    private void AddBatched<T>(
        Panel host,
        IReadOnlyList<T> items,
        Func<T, Control> factory,
        int gen,
        int firstBatch = 12,
        int batchSize = 10)
    {
        if (items.Count == 0) return;

        // 第一批同步加，保证首屏立刻有内容
        var first = Math.Min(firstBatch, items.Count);
        for (var i = 0; i < first; i++) host.Children.Add(factory(items[i]));
        if (items.Count <= firstBatch) return;

        // 剩余的分帧补
        var cursor = first;
        void Pump()
        {
            // 页面切走、或用户又触发了新一轮渲染 → 这次补帧作废
            if (gen != _renderGen) return;
            var end = Math.Min(cursor + batchSize, items.Count);
            for (; cursor < end; cursor++)
            {
                try { host.Children.Add(factory(items[cursor])); }
                catch { /* 单个卡片失败不影响其它 */ }
            }
            if (cursor < items.Count)
                Avalonia.Threading.Dispatcher.UIThread.Post(Pump, Avalonia.Threading.DispatcherPriority.Background);
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(Pump, Avalonia.Threading.DispatcherPriority.Background);
    }

    private List<McInstance> OverviewInstances()
    {
        var keyword = _search.Text?.Trim() ?? "";
        return App.Instances.Instances
            .Where(i => string.IsNullOrEmpty(keyword)
                        || i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (i.DisplayName ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>紧凑视图里的一行。</summary>
    private Control OverviewRow(McInstance instance)
    {
        var stats = App.Stats.Get(instance);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

        var icon = new Views.Controls.InstanceIcon(28, instance.VersionId, instance.Type, instance.Loaders);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var text = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = instance.DisplayName ?? instance.Name,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = $"{instance.VersionId} · {instance.LoaderText}",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var when = new TextBlock
        {
            Text = stats.LastLaunch is { } last ? Fmt.TimeAgo(last) : "未启动",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        Grid.SetColumn(when, 2);
        grid.Children.Add(when);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var play = new Button { Classes = { "sm" }, Padding = new Thickness(9, 4), Content = Ui.Icon(Ico.Play, 13, "TextPrimaryBrush") };
        ToolTip.SetTip(play, "直接启动");
        play.Click += async (_, _) => await Shell.LaunchAsync(instance, new LaunchOptions());
        actions.Children.Add(play);
        var manage = new Button { Classes = { "sm" }, Padding = new Thickness(9, 4), Content = new TextBlock { Text = "管理", FontSize = 11.5 } };
        manage.Click += (_, _) => EnterManageView(instance);
        actions.Children.Add(manage);
        Grid.SetColumn(actions, 3);
        grid.Children.Add(actions);

        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Padding = new Thickness(12, 9),
            Child = grid,
        };
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, e) =>
        {
            if (e.Source is Button) return;
            EnterManageView(instance);
        };
        return card;
    }


    /// <summary>总览里的一张实例卡片。</summary>

    /// <summary>加载器 → 徽标图片（沿用 Assets/icons 里已有的各加载器官网图标）。</summary>
    private static Avalonia.Media.Imaging.Bitmap? LoaderBadge(IReadOnlyList<string> loaders)
    {
        foreach (var l in loaders)
        {
            var key = l.ToLowerInvariant();
            var asset = key switch
            {
                var s when s.Contains("fabric") => "icons/fabric.png",
                var s when s.Contains("quilt") => "icons/quilt.png",
                var s when s.Contains("neoforge") => "icons/neoforge.png",
                var s when s.Contains("forge") => "icons/forge.png",
                _ => null,
            };
            if (asset is not null)
            {
                var img = Ui.Img(asset);
                if (img is not null) return img;
            }
        }
        return null;
    }

    private Control OverviewCard(McInstance instance)
    {
        var stats = App.Stats.Get(instance);

        var stack = new StackPanel { Spacing = 8 };

        // 顶部：方块图标 +（有加载器时叠加加载器徽标）+ 名称 / 版本
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        // 方块图标 + 右下角加载器徽标：
        // 草方块只代表「纯原版」；装了 Fabric/Forge 的实例在右下角叠一个加载器图标，
        // 一眼就能区分「原版」和「模组版」，不用靠读文字。
        // 方块 + 加载器角标统一由 InstanceIcon 负责（与侧边栏快捷入口同一个控件），
        // 避免两处各画一套、结果一处有角标一处没有。
        var iconBox = new Views.Controls.InstanceIcon(
            40, instance.VersionId, instance.Type, instance.Loaders);
        iconBox.VerticalAlignment = VerticalAlignment.Top;
        top.Children.Add(iconBox);

        var names = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 0, 0) };
        names.Children.Add(new TextBlock
        {
            Text = instance.DisplayName ?? instance.Name,
            FontSize = 14, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190,
        });
        names.Children.Add(new TextBlock
        {
            Text = $"{instance.VersionId} · {instance.LoaderText}",
            FontSize = 11, Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190,
        });
        Grid.SetColumn(names, 1);
        top.Children.Add(names);
        stack.Children.Add(top);

        // 最近游玩
        stack.Children.Add(new TextBlock
        {
            Text = stats.LastLaunch is { } last ? "最后游玩 " + Fmt.TimeAgo(last) : "还没启动过",
            FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush"),
        });

        // 操作
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
        var play = new Button
        {
            Classes = { "sm" },
            Padding = new Thickness(10, 5),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 4,
                Children =
                {
                    Ui.Icon(Ico.Play, 13, "TextPrimaryBrush"),
                    new TextBlock { Text = "直接启动", FontSize = 11.5 },
                },
            },
        };
        play.Click += async (_, _) => await Shell.LaunchAsync(instance, new LaunchOptions());
        actions.Children.Add(play);

        var manage = new Button { Classes = { "sm" }, Padding = new Thickness(10, 5), Content = new TextBlock { Text = "管理", FontSize = 11.5 } };
        manage.Click += (_, _) => EnterManageView(instance);
        actions.Children.Add(manage);
        stack.Children.Add(actions);

        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Width = 246,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14),
            Child = stack,
        };
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, e) =>
        {
            // 点卡片空白处 = 进入管理（按钮自己处理点击，不会冒泡到这里）
            if (e.Source is Button) return;
            EnterManageView(instance);
        };
        return card;
    }

    /// <summary>
    /// 刷新实例库总览。
    ///
    /// 两级视图改造后，管理页不再有「左侧实例列表」，
    /// 所以这里只需要重画总览网格；旧的列表渲染逻辑已删除。
    /// </summary>
    /// <summary>
    /// 搜索输入防抖：200ms 内的连续输入只触发一次重渲染。
    ///
    /// 之前每按一个键就全量重建实例列表（每个卡片都要建图标、文本、按钮），
    /// 实例多的时候打字会明显卡顿。
    /// </summary>
    private void DebounceSearch()
    {
        _searchDebounce?.Stop();
        _searchDebounce = new Avalonia.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(240),
        };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce?.Stop();
            _searchDebounce = null;
            _ = RenderListAsync();
        };
        _searchDebounce.Start();
    }

    private Task RenderListAsync()
    {
        RenderOverview();
        return Task.CompletedTask;
    }



    /// <summary>新建一个分组标签（分组名只是实例上的一个字符串，不需要额外容器）。</summary>
    /// <summary>
    /// 新建分组标签。
    ///
    /// 分组名只是实例上的一个字符串，不需要额外容器；建完后直接把当前实例归进去。
    /// 注意：只在「确实在管理某个实例」时才自动归属。
    /// 总览视图下 _selected 可能还留着上次管理过的那个实例，
    /// 这时静默把它归进新分组会让用户莫名其妙（他可能只是想建个空分组）。
    /// </summary>
    private async Task CreateGroupAsync()
    {
        var name = await Views.Dialogs.TextInputDialog.ShowAsync(Shell, "新建分组",
            "分组名（例如「整合包」「服务器」「测试」）。建好后在实例菜单里「设置分组」即可归入。", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmed = name.Trim();

        // 只有当前正处在管理视图、且确实选中了实例时，才顺手归属
        if (_inManageView && _selected is not null)
        {
            _selected.Group = trimmed;
            App.Game.SaveInstanceMetadata(_selected);
            Toast.Show(this, $"已新建分组「{trimmed}」并把 {_selected.DisplayName ?? _selected.Name} 归入",
                ToastKind.Success, 2600);
        }
        else
        {
            Toast.Show(this, $"分组「{trimmed}」已就绪，可在实例菜单里「设置分组」归入", ToastKind.Info, 3200);
        }

        _activeGroup = trimmed;
        RenderOverview();
    }

    /// <summary>实例卡片副标题：最近游玩的显示累计时长，从没启动过的退回「最近活动」。</summary>
    private string InstanceSubtitle(McInstance instance)
    {
        var stats = App.Stats.Get(instance);
        var parts = new List<string>();
        if (stats.Seconds > 0) parts.Add("累计 " + InstanceStats.DescribeSeconds(stats.Seconds));
        else if (stats.Launches > 0) parts.Add($"启动 {stats.Launches} 次");
        if (stats.LastLaunch is { } last) parts.Add(Fmt.TimeAgo(last) + "玩过");
        else if (stats.Seconds <= 0 && instance.LastModified is { } lm) parts.Add("最近活动 " + Fmt.TimeAgo(lm));
        if (parts.Count == 0) parts.Add("还没启动过");
        return string.Join("  ·  ", parts);
    }

    private async Task SetGroupAsync(McInstance instance)
    {
        var name = await TextInputDialog.ShowAsync(Shell, "设置分组", "分组名（例如「整合包」「测试」）", instance.Group ?? "");
        if (name is null) return;
        instance.Group = name;
        App.Game.SaveInstanceMetadata(instance);
        await RenderListAsync();
        Toast.Show(this, $"已归入「{name}」", ToastKind.Success, 2200);
    }

    private async Task ClearGroupAsync(McInstance instance)
    {
        instance.Group = null;
        App.Game.SaveInstanceMetadata(instance);
        await RenderListAsync();
        Toast.Show(this, "已移出分组", ToastKind.Success, 2200);
    }


    private static Border MiniTag(string text, string fgKey, string bgKey) => new()
    {
        Background = Ui.Res(bgKey),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(5, 1),
        Child = new TextBlock { Text = text, FontSize = 10.5, Foreground = Ui.Res(fgKey), VerticalAlignment = VerticalAlignment.Center },
    };

    // ---------------------------------------------------------------- 详情

    private async Task RenderDetailAsync()
    {
        _detailContent.Children.Clear();
        if (_selected is null)
        {
            _emptyView ??= new ScrollViewer { Content = Ui.EmptyState(Ico.Cube, "未选择实例") };
            _detailPanel.Child = _emptyView;
            return;
        }
        _detailPanel.Child = _detailScroll;

        var instance = _selected;
        _detailContent.Children.Add(BuildDetailHeader(instance));
        _detailContent.Children.Add(BuildTabBar());
        _detailContent.Children.Add(new Border { Classes = { "hairline" } });

        try
        {
            var body = _tabIndex switch
            {
                0 => WorldTab(instance),
            1 => TextureTab(instance, "resourcepacks", "资源包"),
            2 => TextureTab(instance, "shaderpacks", "光影"),
            3 => ModTab(instance),
            4 => LogTab(instance),
            5 => ScreenshotTab(instance),
            6 => InstanceServerTab(instance),
            7 => InstanceLinkTab(instance),
            8 => VersionTab(instance),
            _ => WorldTab(instance),
            };
            _detailContent.Children.Add(body);
            // 切标签时只让正文淡入，标题和标签栏保持不动，眼睛不用重新找位置
            Anim.Enter(body, offsetY: 6, durationMs: 170);
        }
        catch (Exception ex)
        {
            Log.Error("Instances", $"渲染实例详情失败：{ex.Message}");
            _detailContent.Children.Add(Ui.Wrap("加载失败：" + ex.Message, 12, "DangerBrush"));
        }
        await Task.CompletedTask;
    }

    private Control BuildDetailHeader(McInstance instance)
    {
        // 改成上下两层：标题/标签占满一行，操作按钮另起一行右对齐。
        // 原来标题和「启动」按钮在同一 Grid 行里抢宽度，右侧详情区只有 ~400px 时，
        // 标题会被挤成「1.21.11...」，看着像名字丢了。
        var root = new StackPanel { Spacing = 4, Margin = new Thickness(22, 16, 22, 8) };

        root.Children.Add(new TextBlock
        {
            Text = instance.DisplayName ?? instance.Name,
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });

        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tagRow.Children.Add(MiniTag(instance.LoaderText, "AccentBrush", "AccentBrushSofter"));
        tagRow.Children.Add(MiniTag(instance.Type == "release" ? "正式版" : instance.Type, "TextSecondaryBrush", "Panel2Brush"));
        root.Children.Add(tagRow);

        root.Children.Add(new TextBlock
        {
            Text = InstanceSubtitle(instance),
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var folder = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Folder, 15) };
        ToolTip.SetTip(folder, "打开实例目录");
        folder.Click += (_, _) => global::Quartzcraft.App.OpenUrl(instance.Dir);
        actions.Children.Add(folder);

        var pin = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Heart, 15, App.Recent.IsPinned($"instance|{instance.GameDir}|{instance.Name}|") ? "AccentBrush" : "TextSecondaryBrush") };
        ToolTip.SetTip(pin, "固定到首页");
        pin.Click += (_, _) =>
        {
            App.Recent.TogglePin(new RecentEntry { Kind = "instance", GameDir = instance.GameDir, Instance = instance.Name, Target = "", Title = instance.DisplayName ?? instance.Name, Subtitle = instance.Name });
            _ = RenderDetailAsync();
        };
        actions.Children.Add(pin);

        var edit = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Edit, 15) };
        ToolTip.SetTip(edit, "编辑实例信息");
        edit.Click += async (_, _) => await EditInstanceAsync(instance);
        actions.Children.Add(edit);

        var more = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.More, 18) };
        ToolTip.SetTip(more, "更多");
        more.Click += (_, _) => ShowInstanceMenu(more, instance);
        actions.Children.Add(more);

        var running = App.Launch.IsRunningInstance(instance);
        var launch = new Button
        {
            Classes = { "primary" },
            Padding = new Thickness(18, 9),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    Ui.Icon(running ? Ico.Stop : Ico.Play, 14, "TextPrimaryBrush"),
                    new TextBlock
                    {
                        Text = running ? "结束游戏" : "启动",
                        FontWeight = FontWeight.Bold,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
        if (running) launch.Background = Ui.Res("DangerBrush");
        launch.Click += async (_, _) => await Shell.ToggleGameAsync(instance);
        actions.Children.Add(launch);

        root.Children.Add(actions);
        return root;
    }

    private Control BuildTabBar()
    {
        // 单行横向滚动：以前用 WrapPanel，窄一点就折成两行，最后一项孤零零挂在下面。
        // 现在固定一行，窗口再窄也只滚动、不换行（滚轮也直接映射成横向滚动）。
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(18, 0, 18, 0) };
        for (var i = 0; i < Tabs.Length; i++)
        {
            var index = i;
            var selected = index == _tabIndex;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(Ui.Icon(Tabs[i].Icon, 13, selected ? "AccentBrush" : "TextMutedBrush"));
            content.Children.Add(new TextBlock
            {
                Text = Tabs[i].Title,
                FontSize = 11.5,
                Foreground = selected ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush"),
                FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var button = new Button
            {
                Content = content,
                Classes = { "ghost" },
                Padding = new Thickness(7, 5),
                Background = selected ? Ui.Res("AccentBrushSofter") : Brushes.Transparent,
            };
            button.Click += async (_, _) =>
            {
                _tabIndex = index;
                await RenderDetailAsync();
            };
            row.Children.Add(button);
        }

        var scroll = new ScrollViewer
        {
            Content = row,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        scroll.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y == 0) return;
            scroll.Offset = new Vector(Math.Max(0, scroll.Offset.X - e.Delta.Y * 48), 0);
            e.Handled = true;
        };
        return scroll;
    }

    private void ShowInstanceMenu(Button anchor, McInstance instance)
    {
        var menu = new MenuFlyout();
        void Add(string header, Func<Task> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => _ = action();
            menu.Items.Add(item);
        }

        if (!instance.IsExternal) Add("重命名", () => RenameAsync(instance));
        if (instance.IsExternal)
            Add("复制为独立副本（放进本启动器目录）", () => CopySharedToLocalAsync(instance));
        else
            Add("复制实例", () => DuplicateAsync(instance));
        Add("导出为压缩包", () => ExportAsync(instance));
        Add("导出启动配方…", () => ExportRecipeAsync(instance));
        Add("导入启动配方…", () => ImportRecipeAsync(instance));
        Add("升级到新版本…", () => UpgradeAsync(instance));
        Add("设置分组…", () => SetGroupAsync(instance));
        if (!string.IsNullOrWhiteSpace(instance.Group))
            Add("移出分组", () => ClearGroupAsync(instance));
        Add("实例设置", () => EditInstanceAsync(instance));
        menu.Items.Add(new Separator());
        Add(instance.IsExternal ? "打开原位置目录" : "打开实例目录", () =>
        {
            global::Quartzcraft.App.OpenUrl(instance.Dir);
            return Task.CompletedTask;
        });
        menu.Items.Add(new Separator());
        Add(instance.IsExternal ? "移除引用（保留原文件）" : "删除实例", () => DeleteAsync(instance));
        menu.ShowAt(anchor);
    }

    // ---------------------------------------------------------------- 版本管理

    /// <summary>
    /// 版本管理从实例库里独立出来：列表只负责「有哪些实例」，点进某个实例才看到它的版本。
    /// 共享版本（引用原位置）在版本名后面挂一个黄色「共享」小字，避免误以为文件在启动器目录里。
    /// </summary>
    private Control VersionTab(McInstance instance)
    {
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 26) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(instance.VersionId) ? instance.Name : instance.VersionId,
            FontSize = 30,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (instance.IsExternal)
        {
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.Parse("#F2C94C")),
                Padding = new Thickness(8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "共享",
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = new SolidColorBrush(Color.Parse("#3A2A00")),
                },
            });
        }
        root.Children.Add(titleRow);

        root.Children.Add(Ui.Wrap(instance.IsExternal
            ? "共享版本：文件就在原位置，启动器只引用、不复制。升级 / 改动会直接写进那个目录。"
            : "独立版本：文件在启动器自己的 versions 目录下，删除实例不会影响其它启动器。",
            12, "TextSecondaryBrush"));

        var info = new StackPanel { Spacing = 8 };
        info.Children.Add(InfoRow("版本 ID", instance.Name, trim: true));
        info.Children.Add(InfoRow("加载器", instance.LoaderText));
        info.Children.Add(InfoRow("版本类型", instance.Type));
        info.Children.Add(InfoRow("版本目录", instance.Dir, trim: true));
        info.Children.Add(InfoRow("游戏目录", instance.GameDir, trim: true));
        info.Children.Add(InfoRow("磁盘占用", instance.SizeBytes > 0
            ? $"{instance.SizeBytes / 1024d / 1024d:0.0} MB"
            : "尚未统计"));
        root.Children.Add(Ui.Card(info, "16"));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Ui.Button("升级到新版本…", b => { _ = UpgradeAsync(instance); }, accent: true,
            icon: Ui.Icon(Ico.Trend, 14, "TextPrimaryBrush")));
        actions.Children.Add(Ui.Button("打开版本目录", b => { global::Quartzcraft.App.OpenUrl(instance.Dir); },
            icon: Ui.Icon(Ico.Folder, 14)));
        actions.Children.Add(Ui.Button("复制版本 ID", b =>
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;
            _ = clip.SetTextAsync(instance.Name);
            Toast.Show(this, "已复制版本 ID", ToastKind.Info, 1800);
        }, icon: Ui.Icon(Ico.Copy, 14)));
        root.Children.Add(actions);

        return root;
    }

    // ---------------------------------------------------------------- 概览



    /// <summary>
    /// 概览里的一行「标签 : 值」。
    ///
    /// 值必须能换行，不能只靠省略号：两栏并排时右侧详情区只有 ~400px，
    /// 路径类内容（D:\.minecraft\versions\1.21.11-Fabric 0.19.3）用省略号截断后
    /// 只剩 "D:\mine..."，等于什么都没说。宁可占两行也要把关键信息露出来。
    /// </summary>
    private static Control InfoRow(string label, string value, bool trim = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("88,*") };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 8, 0),
            TextWrapping = TextWrapping.NoWrap,
        });
        var v = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = Ui.Res("TextPrimaryBrush"),
            // 路径这类「一长串没有空格」的值：用省略号收成一行，完整内容挂 tooltip。
            // 强行换行会把 3 行路径铺满半个卡片，比省略号更难读。
            TextWrapping = trim ? TextWrapping.NoWrap : TextWrapping.Wrap,
            TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Top,
            // 极长的单段（无空格的路径）也允许被强制断开
        };
        ToolTip.SetTip(v, value);
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        return grid;
    }

    // ---------------------------------------------------------------- 世界

    private Control WorldTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var worlds = App.Worlds.Scan(instance);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"共 {worlds.Count} 个世界  ·  读取真实的游戏模式、难度与种子",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var open = Ui.Button("打开存档文件夹", _ => global::Quartzcraft.App.OpenUrl(Path.Combine(instance.ContentRoot, "saves")), icon: Ui.Icon(Ico.Folder, 14));
        Grid.SetColumn(open, 1);
        header.Children.Add(open);
        stack.Children.Add(header);

        if (worlds.Count == 0)
        {
            stack.Children.Add(Ui.Card(Ui.EmptyState(Ico.Globe, "还没有世界"), "16"));
            return stack;
        }

        var wrap = new WrapPanel();
        foreach (var world in worlds)
            wrap.Children.Add(WorldCard(instance, world));
        stack.Children.Add(wrap);
        return stack;
    }

    private Control WorldCard(McInstance instance, WorldService.WorldInfo world)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("72,*") };
        Control icon = File.Exists(world.IconPath) && ImageUtil.LoadThumbnail(world.IconPath, 128) is { } thumb
            ? new Image { Source = thumb, Stretch = Stretch.Uniform }
            : Ui.Icon(Ico.Globe, 30, "AccentBrush");

        content.Children.Add(new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("Panel2Brush"),
            ClipToBounds = true,
            Child = icon,
        });

        var info = new StackPanel { Spacing = 4, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = world.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 });
        var meta = new WrapPanel();
        if (world.Version is { } ver) meta.Children.Add(MiniTag(ver, "TextSecondaryBrush", "PanelBrush"));
        if (world.GameMode is { } gm) meta.Children.Add(MiniTag(gm, "AccentBrush", "AccentBrushSofter"));
        if (world.Difficulty is { } df) meta.Children.Add(MiniTag(df, "TextSecondaryBrush", "PanelBrush"));
        if (world.AllowCommands) meta.Children.Add(MiniTag("允许作弊", "WarningBrush", "PanelBrush"));
        if (world.Hardcore) meta.Children.Add(MiniTag("极限", "DangerBrush", "PanelBrush"));
        info.Children.Add(meta);
        info.Children.Add(new TextBlock
        {
            Text = $"最近游玩 {Fmt.TimeAgo(world.LastPlayed)} · {Fmt.Size(world.SizeBytes)} · 种子 {world.Seed}",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 320,
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var play = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "进入", FontSize = 11.5 } };
        play.Click += async (_, _) =>
        {
            App.Recent.RecordWorld(instance, world.Folder, world.Name, world.Version);
            await Shell.LaunchAsync(instance, new LaunchOptions { QuickPlayWorld = world.Folder });
        };
        buttons.Children.Add(play);

        var settings = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "世界设置", FontSize = 11.5 } };
        settings.Click += async (_, _) => await OpenWorldSettingsAsync(instance, world);
        buttons.Children.Add(settings);

        var more = new Button { Classes = { "sm" }, Content = Ui.Icon(Ico.More, 14) };
        more.Click += (_, _) =>
        {
            var menu = new MenuFlyout();
            var openDir = new MenuItem { Header = "打开目录" };
            openDir.Click += (_, _) => global::Quartzcraft.App.OpenUrl(world.Path);
            menu.Items.Add(openDir);
            var copy = new MenuItem { Header = "复制世界" };
            copy.Click += (_, _) =>
            {
                WorldService.CopyWorld(world.Path);
                _ = RenderDetailAsync();
            };
            menu.Items.Add(copy);

            var backup = new MenuItem { Header = "备份世界（zip）" };
            backup.Click += async (_, _) =>
            {
                try
                {
                    var file = WorldBackups.Create(world.Path);
                    Toast.Show(this, $"已备份：{Path.GetFileName(file)}", ToastKind.Success, 5000);
                }
                catch (Exception ex) { Toast.Show(this, "备份失败：" + ex.Message, ToastKind.Error, 6000); }
                await Task.CompletedTask;
            };
            menu.Items.Add(backup);

            var backups = WorldBackups.List(world.Path);
            if (backups.Count > 0)
            {
                var restore = new MenuItem { Header = $"从备份还原（{backups.Count} 个）" };
                foreach (var info in backups.Take(8))
                {
                    var item = new MenuItem { Header = $"{info.LastWriteTime:MM-dd HH:mm} · {Fmt.Size(info.Length)}" };
                    var path = info.FullName;
                    item.Click += async (_, _) =>
                    {
                        var name = Path.GetFileName(path);
                        if (!await ConfirmDialog.ShowAsync(Shell, "还原存档",
                                $"用「{name}」覆盖「{world.Name}」？\n当前存档会先备份成「-还原前」，还原失败会自动退回。", "还原")) return;
                        try
                        {
                            WorldBackups.Restore(path, world.Path);
                            Toast.Show(this, "已还原存档", ToastKind.Success);
                            await RenderDetailAsync();
                        }
                        catch (Exception ex) { Toast.Show(this, "还原失败：" + ex.Message, ToastKind.Error, 7000); }
                    };
                    restore.Items.Add(item);
                }
                menu.Items.Add(restore);
            }

            var openBackups = new MenuItem { Header = "打开备份文件夹" };
            openBackups.Click += (_, _) => global::Quartzcraft.App.OpenUrl(WorldBackups.Folder(world.Path));
            menu.Items.Add(openBackups);
            var delete = new MenuItem { Header = "删除（回收站）" };
            delete.Click += async (_, _) =>
            {
                if (await ConfirmDialog.ShowAsync(Shell, "删除世界", $"确定把「{world.Name}」移入回收站吗？", "删除"))
                {
                    WorldService.DeleteWorld(world.Path);
                    Toast.Show(this, "世界已移入回收站", ToastKind.Success);
                    await RenderDetailAsync();
                }
            };
            menu.Items.Add(delete);
            menu.ShowAt(more);
        };
        buttons.Children.Add(more);
        info.Children.Add(buttons);
        Grid.SetColumn(info, 1);
        content.Children.Add(info);

        return new Border
        {
            Classes = { "card", "hovercard" },
            Width = 420,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14),
            Child = content,
        };
    }

    private async Task OpenWorldSettingsAsync(McInstance instance, WorldService.WorldInfo world)
    {
        try
        {
            var settings = App.Worlds.ReadSettings(world.Path);
            var dialog = new WorldSettingsDialog(App, settings, instance);
            await dialog.ShowDialog(Shell);
            if (dialog.Saved)
            {
                Toast.Show(this, "世界设置已保存（level.dat 已读回校验，旧文件已备份）", ToastKind.Success);
                await RenderDetailAsync();
            }
        }
        catch (Exception ex)
        {
            Toast.Show(this, ex.Message, ToastKind.Error);
        }
    }

    // ---------------------------------------------------------------- 资源包 / 光影

    private Control TextureTab(McInstance instance, string subDir, string label)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var packs = App.Textures.ScanPacks(instance, subDir)
            .Where(p => subDir == "resourcepacks" || p.Kind == "shader" || p.Path.Contains("shader", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var dir = Path.Combine(instance.ContentRoot, subDir);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"共 {packs.Count} 个{label}，{packs.Count(p => p.Enabled)} 个已启用",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var open = Ui.Button("打开文件夹", _ => global::Quartzcraft.App.OpenUrl(dir), icon: Ui.Icon(Ico.Folder, 14));
        Grid.SetColumn(open, 1);
        header.Children.Add(open);

        var update = Ui.Button("检查更新", async b =>
        {
            // 检查要发几十个网络请求（每个模组一次），按钮必须禁用：
            // 否则用户重复点击会触发多个并发检查，既浪费流量又可能状态错乱。
            b.IsEnabled = false;
            try { await CheckPackUpdatesAsync(instance, subDir, label); }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Refresh, 14));
        ToolTip.SetTip(update, "按安装记录与包内元信息比对 Modrinth 上的最新版本");
        Grid.SetColumn(update, 2);
        update.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(update);

        var add = Ui.Button("安装", b => { _ = InstallPackAsync(instance, subDir); }, accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
        Grid.SetColumn(add, 3);
        add.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(add);
        stack.Children.Add(header);

        if (packs.Count == 0)
        {
            stack.Children.Add(Ui.Card(Ui.EmptyState(Ico.Layers, $"没有{label}"), "16"));
            return stack;
        }

        foreach (var pack in packs)
            stack.Children.Add(PackRow(instance, pack, subDir));
        return stack;
    }

    /// <summary>
    /// 单个资源包 / 光影包的一行：包图标 + 名称 + 格式 + 开关 + 删除。
    /// 图标优先用包里自带的 pack.png（大多数资源包都会带），没有才回落到内置图标。
    /// </summary>
    private Control PackRow(McInstance instance, TextureService.PackInfo pack, string subDir)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        var iconBox = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("AccentBrushSofter"),
            ClipToBounds = true,
            Child = Ui.Icon(pack.Kind == "shader" ? Ico.Sparkle : Ico.Layers, 18, "AccentBrush"),
        };
        if (pack.Thumbnail is { } thumb)
        {
            var img = new Image { Source = thumb, Stretch = Stretch.UniformToFill, Width = 44, Height = 44 };
            Avalonia.Media.RenderOptions.SetBitmapInterpolationMode(img, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
            iconBox.Child = img;
        }
        grid.Children.Add(iconBox);

        var info = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = Ui.Ellipsis(pack.Name, 48), FontSize = 13, FontWeight = FontWeight.SemiBold });

        var metaParts = new List<string> { pack.FileName, Fmt.Size(pack.SizeBytes) };
        if (pack.PackFormat is { } f) metaParts.Add($"格式 {f}");
        if (pack.DeclaredVersionRange is { } range) metaParts.Add(range);
        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 460,
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var toggle = new ToggleSwitch { IsChecked = pack.Enabled, OnContent = "", OffContent = "" };
        toggle.IsCheckedChanged += (_, _) =>
        {
            var want = toggle.IsChecked == true;
            if (want == pack.Enabled) return;
            TextureService.SetEnabled(pack, want);
            Toast.Show(this, want ? "已启用" : "已禁用", ToastKind.Info, 1600);
            _ = RenderDetailAsync();
        };
        actions.Children.Add(toggle);

        // 单个包的「检查更新」：只查这一个，结果直接弹出来
        var update = new Button { Classes = { "sm" }, Padding = new Thickness(9, 4) };
        update.Content = new TextBlock { Text = "更新", FontSize = 11.5 };
        update.Click += async (_, _) => await CheckSinglePackAsync(instance, pack, subDir);
        actions.Children.Add(update);

        var del = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Trash, 15, "DangerBrush") };
        ToolTip.SetTip(del, "删除（回收站）");
        del.Click += async (_, _) =>
        {
            if (await ConfirmDialog.ShowAsync(Shell, "删除", $"确定删除「{pack.FileName}」？", "删除"))
            {
                App.Updater.Forget(instance, pack.FileName, subDir == "shaderpacks" ? "shader" : "resourcepack");
                IoEx.MoveToRecycleBin(pack.Path);
                await RenderDetailAsync();
            }
        };
        actions.Children.Add(del);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border { Classes = { "card2" }, Child = grid, Opacity = pack.Enabled ? 1 : 0.62 };
    }

    private async Task CheckSinglePackAsync(McInstance instance, TextureService.PackInfo pack, string subDir)
    {
        var kind = subDir == "shaderpacks" ? "shader" : "resourcepack";
        try
        {
            var all = await App.Updater.CheckAsync(instance, kind);
            var hit = all.FirstOrDefault(c => string.Equals(c.FileName, pack.FileName, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                Toast.Show(this, "没有在检查结果里找到这个文件", ToastKind.Info);
                return;
            }
            if (!hit.Identified)
            {
                Toast.Show(this, $"{pack.Name}：{hit.Note}", ToastKind.Info, 7000);
                return;
            }
            if (!hit.HasUpdate)
            {
                Toast.Show(this, $"{pack.Name} 已是最新（{hit.CurrentVersionLabel}）", ToastKind.Success, 4000);
                return;
            }
            var ok = await ConfirmDialog.ShowAsync(Shell, "发现新版本",
                $"{hit.Title}\n当前 {hit.CurrentVersionLabel} → 最新 {hit.LatestVersionLabel}\n\n现在更新吗？旧文件会被替换，失败会自动回滚。",
                "更新");
            if (!ok) return;
            var result = await App.Updater.ApplyAsync(instance, hit);
            Toast.Show(this, result.Message, result.Ok ? ToastKind.Success : ToastKind.Error, 6000);
            await RenderDetailAsync();
        }
        catch (Exception ex)
        {
            Toast.Show(this, "检查失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    /// <summary>整页检查更新：列出可更新的包，勾选后批量替换。</summary>
    private async Task CheckPackUpdatesAsync(McInstance instance, string subDir, string label)
    {
        var kind = subDir == "shaderpacks" ? "shader" : "resourcepack";
        string? previous = null;
        Toast.Show(this, $"正在检查{label}更新…", ToastKind.Info, 2200);
        try
        {
            var all = await App.Updater.CheckAsync(instance, kind, msg => Log.Info("Update", msg));
            var updatable = all.Where(c => c.Identified && c.HasUpdate).ToList();

            if (updatable.Count == 0)
            {
                var unknown = all.Count(c => !c.Identified);
                Toast.Show(this,
                    unknown > 0
                        ? $"没有发现可更新的{label}（{unknown} 个来源无法识别，已跳过）"
                        : $"{label}全部是最新版本",
                    ToastKind.Success, 5000);
                return;
            }

            var ok = await ConfirmDialog.ShowAsync(Shell, $"{label}更新",
                $"发现 {updatable.Count} 个可更新的{label}：\n" +
                string.Join("\n", updatable.Take(8).Select(c => $"· {c.Title}  {c.CurrentVersionLabel} → {c.LatestVersionLabel}")) +
                (updatable.Count > 8 ? $"\n…还有 {updatable.Count - 8} 个" : "") +
                "\n\n继续会逐个下载并替换旧文件，失败会自动回滚。",
                "全部更新");
            if (!ok) return;

            var done = 0;
            var failed = 0;
            foreach (var candidate in updatable)
            {
                var result = await App.Updater.ApplyAsync(instance, candidate);
                if (result.Ok) done++; else failed++;
                Log.Info("Update", result.Message);
            }
            Toast.Show(this,
                failed == 0 ? $"已更新 {done} 个{label}" : $"更新完成 {done} 个，失败 {failed} 个（详见启动器日志）",
                failed == 0 ? ToastKind.Success : ToastKind.Warning, 6000);
            await RenderDetailAsync();
            _ = previous;
        }
        catch (Exception ex)
        {
            Toast.Show(this, "检查更新失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async Task InstallPackAsync(McInstance instance, string subDir)
    {
        var file = await FilePicker.PickFileAsync(Shell, "选择资源包 / 光影包", "压缩包", "*.zip", "*.jar");
        if (file is null) return;
        var dest = Path.Combine(instance.ContentRoot, subDir);
        Directory.CreateDirectory(dest);
        File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        Toast.Show(this, "已安装", ToastKind.Success);
        await RenderDetailAsync();
    }

    // ---------------------------------------------------------------- 模组

    /// <summary>
    /// 前置模组面板：Fabric API / QSL / Architectury 这类「不装就崩在 NoClassDefFoundError」的库。
    ///
    /// 这块单独做，是因为模组列表本身看不出依赖关系：用户装完 Sodium 看到 mods 里有个 jar 就以为完事，
    /// 进游戏崩在 Fabric API 缺失上。面板直接把「建议装、装没装」摆出来，一键补齐。
    /// </summary>
    private Control DependencyPanel(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 10 };
        // 只根据**模组实际声明**的缺失依赖来提示，不用内置推荐列表。
        // 之前用 DependencyInstaller.RecommendedFor（一份固定的「常见前置」清单），
        // 于是即使用户的模组根本不需要某个库，也会被提示「未安装」—— 这就是
        // 「不必要的前置怎么还待在那」的来源。
        var defs = DependencyInstaller.MissingFor(instance);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                Ui.Icon(Ico.Link, 15, "AccentBrush"),
                new TextBlock { Text = "前置模组", FontSize = 13.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            },
        });
        if (defs.Count == 0)
        {
            titles.Children.Add(new TextBlock
            {
                Text = instance.Loaders.Count == 0
                    ? "当前实例是原版，没有加载器，装不了模组。"
                    : "当前加载器没有公认的必需前置，按需安装下面的库即可。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
                MaxWidth = 560,
            });
        }
        else
        {
            var missing = defs.Count(d => !DependencyInstaller.IsInstalled(instance, d));
            titles.Children.Add(new TextBlock
            {
                Text = missing == 0
                    ? $"{instance.LoaderText} 的常见前置都已就位。"
                    : $"检测到 {missing} 个未安装的前置。缺 Fabric API 时，Fabric 模组会直接崩溃。",
                FontSize = 11.5,
                Foreground = missing == 0 ? Ui.Res("TextMutedBrush") : Ui.Res("WarningBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
                MaxWidth = 560,
            });
        }
        header.Children.Add(titles);

        if (defs.Count > 0)
        {
            var bulk = Ui.Button("一键补齐基础前置", b => _ = InstallEssentialsAsync(instance),
                accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
            bulk.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(bulk, 1);
            header.Children.Add(bulk);
        }
        stack.Children.Add(header);

        foreach (var def in defs)
        {
            var installed = DependencyInstaller.InstalledFileName(instance, def);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            row.Children.Add(new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(9),
                Background = installed is null ? Ui.Res("AccentBrushSofter") : Ui.Res("SuccessBrush"),
                Opacity = installed is null ? 1 : 0.18,
                Child = Ui.Icon(installed is null ? Ico.Link : Ico.Check, 15, installed is null ? "AccentBrush" : "SuccessBrush"),
            });

            var info = new StackPanel { Spacing = 2, Margin = new Thickness(11, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            nameRow.Children.Add(new TextBlock { Text = def.DisplayName, FontSize = 12.5, FontWeight = FontWeight.Medium });
            nameRow.Children.Add(new TextBlock
            {
                Text = installed is null ? "未安装" : "已安装",
                FontSize = 10.5,
                Foreground = installed is null ? Ui.Res("TextMutedBrush") : Ui.Res("SuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock
            {
                Text = installed ?? def.Description,
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 420,
            });
            Grid.SetColumn(info, 1);
            row.Children.Add(info);

            var action = new Button { Classes = { "sm" }, Padding = new Thickness(10, 4) };
            action.Content = new TextBlock
            {
                Text = installed is null ? "安装" : "重装",
                FontSize = 11.5,
                Foreground = installed is null ? Brushes.White : Ui.Res("TextSecondaryBrush"),
            };
            if (installed is null) action.Classes.Add("primary");
            action.Click += async (_, _) =>
            {
                action.IsEnabled = false;
                var original = action.Content;
                action.Content = new TextBlock { Text = "安装中…", FontSize = 11.5 };
                try
                {
                    var outcome = await App.Depends.InstallAsync(instance, def, force: installed is not null);
                    Toast.Show(this, outcome.Message,
                        outcome.Ok ? (outcome.Skipped ? ToastKind.Info : ToastKind.Success) : ToastKind.Warning, 6000);
                }
                finally
                {
                    action.IsEnabled = true;
                    action.Content = original;
                    await RenderDetailAsync();
                }
            };
            Grid.SetColumn(action, 2);
            row.Children.Add(action);

            stack.Children.Add(new Border { Classes = { "card2" }, Child = row });
        }

        if (defs.Count > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "只安装勾选的项。",
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.3,   // 中文长句需要更宽松的行高
            });
        }
        return Ui.Card(stack, "16");
    }

    private async Task InstallEssentialsAsync(McInstance instance)
    {
        try
        {
            var results = await App.Depends.InstallEssentialsAsync(instance,
                msg => Log.Info("Depends", msg));
            if (results.Count == 0)
            {
                Toast.Show(this, "没有需要补的前置", ToastKind.Info);
                return;
            }
            foreach (var r in results)
            {
                Toast.Show(this, r.Message, r.Ok ? ToastKind.Success : ToastKind.Warning, 6000);
            }
        }
        catch (Exception ex)
        {
            Toast.Show(this, "安装前置失败：" + ex.Message, ToastKind.Error, 6000);
        }
        finally
        {
            await RenderDetailAsync();
        }
    }

    /// <summary>
    /// 模组体检结果卡片。
    ///
    /// 分级显示：错误（会崩）在前、警告（可能出问题）在后，每条都给出「怎么办」。
    /// 全部正常时只留一行绿色的「依赖关系正常」，不占版面。
    /// </summary>
    /// <summary>
    /// 模组依赖图卡片。
    ///
    /// 体检告诉你「缺什么」，这张卡告诉你「关系长什么样」：
    ///   · 核心前置：被很多模组依赖的（删了会崩一片）
    ///   · 孤岛模组：没有任何东西依赖它的（可能删得掉）
    ///   · 缺失项：声明了但找不到的
    /// </summary>
    /// <summary>
    /// 实例快照区：创建 / 回滚 / 删除快照。
    ///
    /// 快照只记「配置 + 模组清单」，不复制 jar 本体（体积太大）。
    /// 所以回滚的语义是恢复配置并告诉你缺哪些模组，界面上必须说清楚。
    /// </summary>
    private Control BuildSnapshotSection(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 8 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Icon(Ico.Clock, 14, "AccentBrush"));
        head.Children.Add(new TextBlock
        {
            Text = "实例快照",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        stack.Children.Add(new TextBlock
        {
            Text = "记录当前版本 / 加载器 / 模组清单。回滚只恢复配置，不会找回删掉的模组文件。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
        });

        var listHost = new StackPanel { Spacing = 6 };
        var hint = new TextBlock { FontSize = 11, Foreground = Ui.Res("TextMutedBrush") };

        void Refresh()
        {
            listHost.Children.Clear();
            var all = InstanceSnapshot.List(instance);
            if (all.Count == 0)
            {
                hint.Text = "还没有快照。建议在装/卸模组之前先创建一个。";
                return;
            }
            hint.Text = $"共 {all.Count} 个快照（最多保留 10 个）";
            foreach (var snap in all) listHost.Children.Add(BuildSnapshotRow(instance, snap, Refresh));
        }

        var create = Ui.Button("创建快照", async b =>
        {
            b.IsEnabled = false;
            try
            {
                var name = await Views.Dialogs.TextInputDialog.ShowAsync(Shell, "创建实例快照",
                    "给这个快照写个备注（例如「装钠之前」）", "");
                if (name is null) return;
                await InstanceSnapshot.CreateAsync(instance, name);
                Refresh();
                Toast.Show(Shell, "快照已创建", ToastKind.Success, 2000);
            }
            catch (Exception ex) { Toast.Show(Shell, "创建失败：" + ex.Message, ToastKind.Error); }
            finally { b.IsEnabled = true; }
        }, accent: true, icon: Ui.Icon(Ico.Plus, 13, "TextPrimaryBrush"));

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(create);
        row.Children.Add(hint);
        stack.Children.Add(row);

        Refresh();
        stack.Children.Add(listHost);
        return Ui.Card(stack, "14");
    }

    private Control BuildSnapshotRow(McInstance instance, InstanceSnapshot.Manifest snap, Action onChanged)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = snap.Name,
            FontSize = 12,
            FontWeight = FontWeight.Medium,
        });
        text.Children.Add(new TextBlock
        {
            Text = snap.Describe(),
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        grid.Children.Add(text);

        var rollback = Ui.Button("回滚", async b =>
        {
            b.IsEnabled = false;
            try
            {
                var (ok, missing, msg) = InstanceSnapshot.RollbackConfig(App, instance, snap);
                if (!ok)
                {
                    Toast.Show(Shell, msg, ToastKind.Error, 4000);
                    return;
                }

                Toast.Show(Shell, msg, missing.Count > 0 ? ToastKind.Warning : ToastKind.Success, 5000);
                if (missing.Count > 0)
                {
                    var tips = string.Join("\n", missing.Take(8));
                    await Views.Dialogs.TextInputDialog.ShowAsync(Shell, "以下模组需要重新安装",
                        tips + (missing.Count > 8 ? $"\n…共 {missing.Count} 个" : ""), "");
                }
                _ = RenderDetailAsync();
            }
            catch (Exception ex) { Toast.Show(Shell, "回滚失败：" + ex.Message, ToastKind.Error); }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Refresh, 13));
        Grid.SetColumn(rollback, 1);
        rollback.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(rollback);

        var del = Ui.Button("", b =>
        {
            if (!InstanceSnapshot.Delete(instance, snap.Id)) return;
            onChanged();
        }, icon: Ui.Icon(Ico.Trash, 13));
        ToolTip.SetTip(del, "删除这个快照");
        Grid.SetColumn(del, 2);
        del.Margin = new Thickness(6, 0, 0, 0);
        grid.Children.Add(del);

        return new Border
        {
            Padding = new Thickness(10, 7),
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            Child = grid,
        };
    }

    /// <summary>
    /// 模组依赖图卡片。
    ///
    /// 设计目标（用户反馈「不够直观」后重做）：
    ///   · 之前只平铺「A → B」的边列表，用户看完还是不知道「我装的 Sodium 到底要什么」
    ///   · 现在按**每个模组一张小卡**列出它依赖谁，一眼对得上自己装过的东西
    ///   · 同时保留「谁被最多人依赖」（核心前置）视图，用于判断哪些不能删
    /// </summary>
    private Control ModGraphCard(ModGraph.Graph graph)
    {
        var stack = new StackPanel { Spacing = 12 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Icon(Ico.Link, 14, "AccentBrush"));
        head.Children.Add(new TextBlock
        {
            Text = "依赖关系",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock
        {
            Text = graph.Describe(),
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        });
        stack.Children.Add(head);

        if (graph.Nodes.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "还没有模组，装几个之后这里会显示依赖关系。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
            });
            return Ui.Card(stack, "14");
        }

        var nameOf = graph.Nodes.ToDictionary(n => n.Id, n => n.Name, StringComparer.OrdinalIgnoreCase);

        // ================= 视图 1：每个模组依赖什么 =================
        // 这是用户最想看的：「我装的 X 需要哪些前置」
        var withDeps = graph.Nodes
            .Where(n => n.DependsOn.Count > 0)
            .OrderByDescending(n => n.DependsOn.Count)
            .ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (withDeps.Count > 0)
        {
            stack.Children.Add(SectionLabel("每个模组需要什么", Ico.Package));

            var rows = new StackPanel { Spacing = 4 };
            foreach (var node in withDeps.Take(30))
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };

                // 左边：模组名（带内嵌标记）
                var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new TextBlock
                {
                    Text = node.Name,
                    FontSize = 11.5,
                    FontWeight = FontWeight.Medium,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 210,
                });
                if (node.FromEmbedded)
                    left.Children.Add(new TextBlock
                    {
                        Text = "内嵌于 " + (node.EmbeddedIn ?? "?"),
                        FontSize = 9.5,
                        Foreground = Ui.Res("TextMutedBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 210,
                    });
                row.Children.Add(left);

                // 右边：依赖的前置，每个一个 chip
                var chips = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                foreach (var depId in node.DependsOn.Take(6))
                {
                    var depName = nameOf.TryGetValue(depId, out var dn) ? dn : depId;
                    // 缺失的用红字，找得到的用普通色
                    var exists = graph.Nodes.Any(n =>
                        n.Id.Equals(depId, StringComparison.OrdinalIgnoreCase));
                    chips.Children.Add(new Border
                    {
                        Classes = { "pill" },
                        Margin = new Thickness(0, 0, 4, 2),
                        Background = Ui.Res(exists ? "Panel2Brush" : "DangerBrushSofter"),
                        Child = new TextBlock
                        {
                            Text = depName,
                            FontSize = 10,
                            Foreground = Ui.Res(exists ? "TextSecondaryBrush" : "DangerBrush"),
                        },
                    });
                }
                if (node.DependsOn.Count > 6)
                    chips.Children.Add(new TextBlock
                    {
                        Text = $"+{node.DependsOn.Count - 6}",
                        FontSize = 10,
                        Foreground = Ui.Res("TextMutedBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                Grid.SetColumn(chips, 1);
                row.Children.Add(chips);

                rows.Children.Add(row);
            }
            if (withDeps.Count > 30)
                rows.Children.Add(new TextBlock
                {
                    Text = $"…还有 {withDeps.Count - 30} 个模组有依赖",
                    FontSize = 10.5,
                    Foreground = Ui.Res("TextMutedBrush"),
                });
            stack.Children.Add(rows);
        }

        // ================= 视图 2：核心前置 =================
        var core = graph.CoreMods(6).ToList();
        if (core.Count > 0)
        {
            stack.Children.Add(SectionLabel("被依赖最多（这些不能删）", Ico.Shield));
            var wrap = new WrapPanel();
            foreach (var n in core)
            {
                var badge = new Border
                {
                    Classes = { "pill" },
                    Margin = new Thickness(0, 0, 6, 4),
                    Background = Ui.Res("AccentBrushSofter"),
                    Child = new TextBlock
                    {
                        Text = $"{n.Name}  ←  {n.DependedBy.Count} 个模组",
                        FontSize = 10.5,
                        Foreground = Ui.Res("AccentBrush"),
                    },
                };
                ToolTip.SetTip(badge, "依赖它的模组：\n" +
                    string.Join("\n", n.DependedBy.Take(10).Select(id => "· " + (nameOf.TryGetValue(id, out var x) ? x : id))));
                wrap.Children.Add(badge);
            }
            stack.Children.Add(wrap);
        }

        // ================= 缺失项 =================
        if (graph.Missing.Count > 0)
        {
            stack.Children.Add(SectionLabel("声明了但找不到", Ico.Warn));
            var wrap = new WrapPanel();
            foreach (var id in graph.Missing.Take(20))
                wrap.Children.Add(new Border
                {
                    Classes = { "pill" },
                    Margin = new Thickness(0, 0, 6, 4),
                    Background = Ui.Res("DangerBrushSofter"),
                    Child = new TextBlock { Text = id, FontSize = 10.5, Foreground = Ui.Res("DangerBrush") },
                });
            stack.Children.Add(wrap);
        }

        // ================= 孤立模组 =================
        var isolated = graph.Isolated().Take(6).ToList();
        if (isolated.Count > 0)
        {
            stack.Children.Add(SectionLabel("没有模组依赖它（独立功能，正常）", Ico.Info));
            var wrap = new WrapPanel();
            foreach (var n in isolated)
                wrap.Children.Add(new Border
                {
                    Classes = { "pill" },
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock
                    {
                        Text = n.Name,
                        FontSize = 10.5,
                        Foreground = Ui.Res("TextSecondaryBrush"),
                    },
                });
            stack.Children.Add(wrap);
        }

        return Ui.Card(stack, "14");
    }

    /// <summary>卡片内的小节标题。</summary>
    private static Control SectionLabel(string text, string icon)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(Ui.Icon(icon, 12, "TextMutedBrush"));
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private Control ModHealthCard(McInstance instance, ModHealth.Report report)
    {
        var stack = new StackPanel { Spacing = 8 };

        if (!report.HasProblems)
        {
            var ok = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            ok.Children.Add(Ui.Icon(Ico.Check, 14, "SuccessBrush"));
            ok.Children.Add(new TextBlock
            {
                Text = report.Headline,
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return ok;
        }

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Icon(report.ErrorCount > 0 ? Ico.Warn : Ico.Info, 15,
            report.ErrorCount > 0 ? "DangerBrush" : "WarningBrush"));
        head.Children.Add(new TextBlock
        {
            Text = report.Headline,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        // 错误优先，其次警告；同类里按类型聚在一起
        var ordered = report.Issues
            .Where(i => i.Level != ModHealth.Severity.Info)
            .OrderBy(i => i.Level == ModHealth.Severity.Error ? 0 : 1)
            .ThenBy(i => i.Kind)
            .Take(12);

        foreach (var issue in ordered)
        {
            var row = new StackPanel { Spacing = 2 };

            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            line.Children.Add(new Border
            {
                Background = Ui.Res(issue.Level == ModHealth.Severity.Error ? "DangerBrush" : "WarningBrush"),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = issue.Kind,
                    FontSize = 9.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                },
            });
            line.Children.Add(new TextBlock
            {
                Text = issue.FileName,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 420,
            });
            row.Children.Add(line);

            row.Children.Add(new TextBlock
            {
                Text = issue.Message,
                FontSize = 11,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,   // 中文长句需要更宽松的行高
                MaxWidth = 560,
            });

            if (!string.IsNullOrWhiteSpace(issue.FixHint))
                row.Children.Add(new TextBlock
                {
                    Text = "→ " + issue.FixHint,
                    FontSize = 11,
                    Foreground = Ui.Res("AccentBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17,   // 中文长句需要更宽松的行高
                    MaxWidth = 560,
                });

            stack.Children.Add(row);
        }

        return Ui.Card(stack, "14");
    }

    private Control ModTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var modsDir = Path.Combine(instance.ContentRoot, "mods");
        var files = Directory.Exists(modsDir)
            ? Directory.EnumerateFiles(modsDir).Where(f => f.EndsWith(".jar") || f.EndsWith(".jar.disabled") || f.EndsWith(".zip"))
                .Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).OrderBy(n => n).ToList()
            : new List<string>();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"已安装 {files.Count} 个模组，{files.Count(f => !f.EndsWith(".disabled"))} 个启用 · {instance.LoaderText}",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var open = Ui.Button("打开文件夹", _ => global::Quartzcraft.App.OpenUrl(modsDir), icon: Ui.Icon(Ico.Folder, 14));
        Grid.SetColumn(open, 1);
        header.Children.Add(open);

        var update = Ui.Button("检查更新", async b =>
        {
            // 检查要发几十个网络请求（每个模组一次），按钮必须禁用：
            // 否则用户重复点击会触发多个并发检查，既浪费流量又可能状态错乱。
            b.IsEnabled = false;
            try { await CheckModUpdatesAsync(instance); }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Refresh, 14));
        ToolTip.SetTip(update, "按安装记录与模组自身声明的 ID 比对 Modrinth 最新版本");
        Grid.SetColumn(update, 2);
        update.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(update);

        var add = Ui.Button("安装模组", b => { _ = InstallModAsync(instance); }, accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
        Grid.SetColumn(add, 3);
        add.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(add);
        stack.Children.Add(header);

        // 模组体检：启动前先把「缺前置 / 重复 / 空 jar / 版本不符」摆出来。
        // 这些是崩溃日志里最难自查的几类问题，放在最上面比藏在列表里有用。
        var healthHost = new StackPanel { Spacing = 8 };
        // 体检要扫所有 jar，先放骨架屏占位，避免这块空白一秒
        healthHost.Children.Add(Ui.LoadingLine("正在检查模组…"));
        stack.Children.Add(healthHost);
        _ = Task.Run(async () =>
        {
            var report = await ModHealth.InspectAsync(instance);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                healthHost.Children.Clear();
                healthHost.Children.Add(ModHealthCard(instance, report));
            });
        });

        // 前置模组面板放在列表上方：缺 Fabric API 时，用户最先该看到的就是这一块
        stack.Children.Add(DependencyPanel(instance));

        // 依赖图：谁依赖谁、哪些是核心前置、哪些是孤岛
        var graphHost = new StackPanel { Spacing = 8 };
        graphHost.Children.Add(Ui.LoadingLine("正在分析依赖…"));
        stack.Children.Add(graphHost);
        _ = Task.Run(async () =>
        {
            try
            {
                var graph = await ModGraph.BuildAsync(instance);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    graphHost.Children.Add(ModGraphCard(graph)));
            }
            catch (Exception ex) { Log.Debug("Mod", "依赖图构建失败：" + ex.Message); }
        });

        // 实例快照：装模组前后留个存档点，出事能退回配置
        stack.Children.Add(BuildSnapshotSection(instance));

        if (files.Count == 0)
        {
            stack.Children.Add(Ui.Card(Ui.EmptyState(Ico.Mod, "还没有模组"), "16"));
            return stack;
        }

        foreach (var file in files)
        {
            var enabled = !file.EndsWith(".disabled");
            var baseName = enabled ? file : file[..^".disabled".Length];
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            grid.Children.Add(new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(9),
                Background = Ui.Res("AccentBrushSofter"),
                Child = Ui.Icon(Ico.Puzzle, 15, "AccentBrush"),
            });
            var info = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = Ui.Ellipsis(baseName, 56), FontSize = 12.5, FontWeight = FontWeight.Medium });
            info.Children.Add(new TextBlock
            {
                Text = enabled ? "已启用" : "已禁用",
                FontSize = 11,
                Foreground = enabled ? Ui.Res("SuccessBrush") : Ui.Res("TextMutedBrush"),
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var toggle = new ToggleSwitch { IsChecked = enabled, OnContent = "", OffContent = "" };
            toggle.IsCheckedChanged += (_, _) =>
            {
                var want = toggle.IsChecked == true;
                if (want == enabled) return;
                GameService.SetModEnabled(instance, baseName, want);
                _ = RenderDetailAsync();
            };
            actions.Children.Add(toggle);
            var del = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Trash, 15, "DangerBrush") };
            del.Click += async (_, _) =>
            {
                if (await ConfirmDialog.ShowAsync(Shell, "删除模组", $"确定删除「{baseName}」？", "删除"))
                {
                    IoEx.MoveToRecycleBin(Path.Combine(modsDir, enabled ? baseName : baseName + ".disabled"));
                    await RenderDetailAsync();
                }
            };
            actions.Children.Add(del);
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);

            stack.Children.Add(new Border { Classes = { "card2" }, Child = grid, Opacity = enabled ? 1 : 0.6 });
        }
        return stack;
    }

    private async Task CheckModUpdatesAsync(McInstance instance)
    {
        Toast.Show(this, "正在检查模组更新…", ToastKind.Info, 2200);
        try
        {
            var all = await App.Updater.CheckAsync(instance, "mod", msg => Log.Info("Update", msg));
            var updatable = all.Where(c => c.Identified && c.HasUpdate).ToList();
            var unknown = all.Count(c => !c.Identified);

            if (updatable.Count == 0)
            {
                Toast.Show(this,
                    unknown > 0
                        ? $"没有可更新的模组（{unknown} 个读不出来源，已跳过）"
                        : "所有模组都是最新版本",
                    ToastKind.Success, 5000);
                return;
            }

            var ok = await ConfirmDialog.ShowAsync(Shell, "模组更新",
                $"发现 {updatable.Count} 个可更新的模组：\n" +
                string.Join("\n", updatable.Take(8).Select(c => $"· {c.Title}  {c.CurrentVersionLabel} → {c.LatestVersionLabel}")) +
                (updatable.Count > 8 ? $"\n…还有 {updatable.Count - 8} 个" : "") +
                "\n\n旧文件会先备份，替换失败自动回滚。",
                "全部更新");
            if (!ok) return;

            var done = 0;
            var failed = 0;
            foreach (var candidate in updatable)
            {
                var result = await App.Updater.ApplyAsync(instance, candidate);
                if (result.Ok) done++; else failed++;
                Log.Info("Update", result.Message);
            }
            Toast.Show(this,
                failed == 0 ? $"已更新 {done} 个模组" : $"更新完成 {done} 个，失败 {failed} 个（详见日志）",
                failed == 0 ? ToastKind.Success : ToastKind.Warning, 6000);
            await RenderDetailAsync();
        }
        catch (Exception ex)
        {
            Toast.Show(this, "检查更新失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async Task InstallModAsync(McInstance instance)
    {
        var file = await FilePicker.PickFileAsync(Shell, "选择模组文件", "模组", "*.jar");
        if (file is null) return;
        var dest = Path.Combine(instance.ContentRoot, "mods");
        Directory.CreateDirectory(dest);
        File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        Toast.Show(this, "模组已安装", ToastKind.Success);
        await RenderDetailAsync();
    }

    // ---------------------------------------------------------------- 日志

    private Control LogTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var logs = new List<(string Name, string Path)>();
        foreach (var dir in new[] { Path.Combine(instance.ContentRoot, "logs"), Path.Combine(instance.GameDir, "logs") }.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(f);
                if (!name.EndsWith(".log") && !name.EndsWith(".txt") && !name.EndsWith(".gz")) continue;
                if (logs.Any(l => l.Name == name && Path.GetDirectoryName(l.Path) == dir)) continue;
                logs.Add((name, f));
            }
        }
        var crashes = new List<(string Name, string Path)>();
        foreach (var dir in new[] { Path.Combine(instance.ContentRoot, "crash-reports"), Path.Combine(instance.GameDir, "crash-reports") }.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.txt"))
                crashes.Add((Path.GetFileName(f), f));
        }

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"日志 {logs.Count} 个 · 崩溃报告 {crashes.Count} 个",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var openBtn = Ui.Button("打开日志目录", _ => global::Quartzcraft.App.OpenUrl(Path.Combine(instance.ContentRoot, "logs")), icon: Ui.Icon(Ico.Folder, 14));
        Grid.SetColumn(openBtn, 1);
        header.Children.Add(openBtn);
        stack.Children.Add(header);

        var preview = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 360,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace"),
            FontSize = 11.5,
        };

        var pickerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var picker = new ComboBox
        {
            Width = 300,
            ItemsSource = logs.OrderByDescending(l => l.Name == "latest.log").ThenByDescending(l => l.Name).Select(l => l.Name).ToList(),
        };
        string? currentPath = null;
        void LoadLog(string name)
        {
            var item = logs.FirstOrDefault(l => l.Name == name);
            if (item.Path is null) return;
            currentPath = item.Path;
            try
            {
                var lines = File.ReadAllLines(item.Path);
                preview.Text = string.Join(Environment.NewLine, lines.TakeLast(800));
                preview.CaretIndex = preview.Text?.Length ?? 0;
            }
            catch (Exception ex) { preview.Text = "读取失败：" + ex.Message; }
        }
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is string name) LoadLog(name);
        };
        if (logs.Count > 0)
        {
            var preferred = logs.FirstOrDefault(l => l.Name == "latest.log");
            var startName = preferred.Name ?? logs.OrderByDescending(l => l.Name).First().Name;
            picker.SelectedItem = startName;
            LoadLog(startName);
        }
        pickerRow.Children.Add(new TextBlock { Text = "日志文件", FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
        pickerRow.Children.Add(picker);

        if (crashes.Count > 0)
        {
            var crashPicker = new ComboBox { Width = 300, ItemsSource = crashes.Select(c => c.Name).ToList() };
            crashPicker.SelectionChanged += (_, _) =>
            {
                if (crashPicker.SelectedItem is not string name) return;
                var item = crashes.FirstOrDefault(c => c.Name == name);
                if (item.Path is null) return;
                picker.SelectedItem = null;
                currentPath = item.Path;
                try { preview.Text = File.ReadAllText(item.Path); } catch (Exception ex) { preview.Text = ex.Message; }
            };
            pickerRow.Children.Add(new TextBlock { Text = "崩溃报告", FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
            pickerRow.Children.Add(crashPicker);
        }
        stack.Children.Add(pickerRow);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var copy = Ui.Button("复制当前日志", async _ =>
        {
            var text = preview.Text ?? "";
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
            Toast.Show(this, "已复制到剪贴板", ToastKind.Success, 1800);
        }, icon: Ui.Icon(Ico.Copy, 14));
        actions.Children.Add(copy);
        var refresh = Ui.Button("刷新", b => { _ = RenderDetailAsync(); }, icon: Ui.Icon(Ico.Refresh, 14));
        actions.Children.Add(refresh);
        var del = Ui.Button("删除选中日志", async _ =>
        {
            if (currentPath is null) return;
            if (!await ConfirmDialog.ShowAsync(Shell, "删除日志", "确定把选中的日志移入回收站吗？", "删除")) return;
            IoEx.MoveToRecycleBin(currentPath);
            await RenderDetailAsync();
        }, icon: Ui.Icon(Ico.Trash, 14));
        actions.Children.Add(del);
        stack.Children.Add(actions);
        stack.Children.Add(preview);
        return stack;
    }

    // ---------------------------------------------------------------- 截图

    private Control ScreenshotTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var shots = new List<FileInfo>();
        foreach (var dir in new[] { Path.Combine(instance.ContentRoot, "screenshots"), Path.Combine(instance.GameDir, "screenshots") }.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            shots.AddRange(new DirectoryInfo(dir).EnumerateFiles("*.png"));
        }

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"共 {shots.Count} 张截图 · 缩略图按宽降采样，不会占满内存",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var open = Ui.Button("打开截图目录", _ => global::Quartzcraft.App.OpenUrl(Path.Combine(instance.ContentRoot, "screenshots")), icon: Ui.Icon(Ico.Folder, 14));
        Grid.SetColumn(open, 1);
        header.Children.Add(open);
        stack.Children.Add(header);

        if (shots.Count == 0)
        {
            stack.Children.Add(Ui.Card(Ui.EmptyState(Ico.Camera, "还没有截图"), "16"));
            return stack;
        }

        var wrap = new WrapPanel();
        foreach (var shot in shots.OrderByDescending(s => s.LastWriteTime).Take(120))
            wrap.Children.Add(ScreenshotTile(instance, shot));
        stack.Children.Add(wrap);
        return stack;
    }

    private Control ScreenshotTile(McInstance instance, FileInfo shot)
    {
        var bmp = App.Textures.LoadThumbnail(shot.FullName, 340);
        var imageBox = new Border
        {
            Height = 128,
            Width = 214,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("Panel2Brush"),
            ClipToBounds = true,
            Child = bmp is null ? Ui.Icon(Ico.Image, 24, "TextMutedBrush") : new Image { Source = bmp, Stretch = Stretch.UniformToFill },
        };
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(imageBox);
        stack.Children.Add(new TextBlock { Text = Ui.Ellipsis(shot.Name, 30), FontSize = 11, Foreground = Ui.Res("TextMutedBrush") });

        var card = new Border { Classes = { "card2" }, Child = stack, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8) };
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, _) =>
        {
            var panel = new StackPanel { Spacing = 10, MaxWidth = 900 };
            panel.Children.Add(new Image { Source = ImageUtil.Load(shot.FullName), MaxWidth = 880, MaxHeight = 520 });
            var details = new TextBlock
            {
                Text = $"{shot.Name} · {Fmt.Size(shot.Length)} · {shot.LastWriteTime:yyyy-MM-dd HH:mm}",
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
            };
            panel.Children.Add(details);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var copy = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "复制图片", FontSize = 11.5 } };
            copy.Click += async (_, _) =>
            {
                try
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb && ImageUtil.Load(shot.FullName) is { } img)
                    {
                        var ms = new System.IO.MemoryStream();
                        img.Save(ms);
                        ms.Position = 0;
                        // Avalonia 11.3 起 DataObject/SetDataObjectAsync 标记过时，
                        // 但新的 DataTransfer API 在跨平台剪贴板上仍有兼容问题，这里沿用旧通道。
#pragma warning disable CS0618
                        var payload = new Avalonia.Input.DataObject();
                        payload.Set("PNG", ms);
                        await cb.SetDataObjectAsync(payload);
#pragma warning restore CS0618
                        Toast.Show(this, "截图已复制到剪贴板", ToastKind.Success, 1600);
                    }
                }
                catch (Exception ex) { Toast.Show(this, ex.Message, ToastKind.Error); }
            };
            actions.Children.Add(copy);

            var copyPath = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "复制路径", FontSize = 11.5 } };
            copyPath.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(shot.FullName);
                Toast.Show(this, "路径已复制", ToastKind.Success, 1600);
            };
            actions.Children.Add(copyPath);

            var locate = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "定位文件", FontSize = 11.5 } };
            locate.Click += (_, _) => global::Quartzcraft.App.OpenUrl(shot.DirectoryName!);
            actions.Children.Add(locate);

            var rename = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "重命名", FontSize = 11.5 } };
            rename.Click += async (_, _) =>
            {
                var name = await TextInputDialog.ShowAsync(Shell, "重命名截图", "文件名", Path.GetFileNameWithoutExtension(shot.Name));
                if (!string.IsNullOrWhiteSpace(name))
                {
                    try
                    {
                        File.Move(shot.FullName, Path.Combine(shot.DirectoryName!, name.Trim() + ".png"), false);
                        Toast.Show(this, "已重命名", ToastKind.Success, 1600);
                        await RenderDetailAsync();
                    }
                    catch (Exception ex) { Toast.Show(this, ex.Message, ToastKind.Error); }
                }
            };
            actions.Children.Add(rename);

            var del = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "删除", FontSize = 11.5, Foreground = Ui.Res("DangerBrush") } };
            del.Click += async (_, _) =>
            {
                IoEx.MoveToRecycleBin(shot.FullName);
                Toast.Show(this, "已移入回收站", ToastKind.Success, 1600);
                await RenderDetailAsync();
            };
            actions.Children.Add(del);
            panel.Children.Add(actions);

            new Flyout { Content = panel }.ShowAt(card);
        };
        return card;
    }

    // ---------------------------------------------------------------- 服务器

    private Control InstanceServerTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var entries = App.Servers.Store.Servers.Where(s => s.Instance == instance.Name && s.GameDir == instance.GameDir).ToList();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock { Text = "本地服务器", FontSize = 14, FontWeight = FontWeight.SemiBold });
        text.Children.Add(new TextBlock
        {
            Text = "创建在 版本目录/server/ 下。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21.7,   // 中文长句需要更宽松的行高
            MaxWidth = 520,
        });
        header.Children.Add(text);
        var create = Ui.Button("创建服务器", _ => Shell.Navigate(NavKey.Server), accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
        Grid.SetColumn(create, 1);
        create.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(create);
        stack.Children.Add(header);

        foreach (var entry in entries)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock { Text = $"{entry.Type} {entry.McVersion}", FontSize = 12.5, FontWeight = FontWeight.Medium });
            info.Children.Add(new TextBlock { Text = entry.Dir, FontSize = 11, Foreground = Ui.Res("TextMutedBrush") });
            row.Children.Add(info);
            var go = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "管理", FontSize = 11.5 } };
            go.Click += (_, _) => Shell.Navigate(NavKey.Server);
            Grid.SetColumn(go, 1);
            row.Children.Add(go);
            stack.Children.Add(new Border { Classes = { "card2" }, Child = row });
        }

        var servers = ServerListReader.Read(instance);
        if (servers.Count > 0)
        {
            stack.Children.Add(new TextBlock { Text = "服务器列表（servers.dat）", Classes = { "section" }, Margin = new Thickness(0, 6, 0, 0) });
            foreach (var server in servers)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock { Text = server.Name, FontSize = 12.5, FontWeight = FontWeight.Medium });
                info.Children.Add(new TextBlock { Text = server.Ip, FontSize = 11, Foreground = Ui.Res("TextMutedBrush") });
                row.Children.Add(info);
                var play = new Button { Classes = { "sm" }, Content = new TextBlock { Text = "进入服务器", FontSize = 11.5 } };
                play.Click += async (_, _) =>
                {
                    App.Recent.RecordServer(instance, server.Ip, server.Name);
                    await Shell.LaunchAsync(instance, new LaunchOptions { ServerAddress = server.Ip });
                };
                Grid.SetColumn(play, 1);
                row.Children.Add(play);
                stack.Children.Add(new Border { Classes = { "card2" }, Child = row });
            }
        }

        if (entries.Count == 0 && servers.Count == 0)
            stack.Children.Add(Ui.Card(Ui.EmptyState(Ico.Server, "还没有本地服务器", null, "去服务器页", _ => Shell.Navigate(NavKey.Server)), "16"));
        return stack;
    }

    // ---------------------------------------------------------------- 联机

    private Control InstanceLinkTab(McInstance instance)
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(22, 0, 22, 22) };
        var card = new StackPanel { Spacing = 10 };
        card.Children.Add(new TextBlock { Text = "使用当前实例开黑", FontSize = 14, FontWeight = FontWeight.SemiBold });
        card.Children.Add(new TextBlock
        {
            Text = "由第三方工具「陶瓦联机」提供，本启动器只调用其本机接口。先在「联机」页安装并启动它。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21.7,   // 中文长句需要更宽松的行高
            MaxWidth = 620,
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var go = Ui.Button("前往联机页", _ => Shell.Navigate(NavKey.Link), accent: true, icon: Ui.Icon(Ico.Users, 14, "TextPrimaryBrush"));
        row.Children.Add(go);
        if (!string.IsNullOrEmpty(App.Settings.LastRoomCode))
        {
            var copy = Ui.Button("复制房间码：" + App.Settings.LastRoomCode, async _ =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(App.Settings.LastRoomCode ?? "");
                Toast.Show(this, "房间码已复制", ToastKind.Success, 1600);
            }, icon: Ui.Icon(Ico.Copy, 14));
            row.Children.Add(copy);
        }
        card.Children.Add(row);
        stack.Children.Add(Ui.Card(card, "16"));
        stack.Children.Add(new TextBlock
        {
            Text = TerracottaService.Notice,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16.3,   // 中文长句需要更宽松的行高
            MaxWidth = 660,
        });
        return stack;
    }

    // ---------------------------------------------------------------- 生命周期动作

    private async Task CreateInstanceAsync()
    {
        // 与侧边栏加号一致：先选「直接安装 / 导入版本」
        var imported = await Views.Dialogs.AddGameDialog.ShowAndRunAsync(Shell, App);
        if (imported is null) return;
        Toast.Show(this, $"实例「{imported.DisplayName ?? imported.Name}」添加成功", ToastKind.Success);
        _selected = App.Instances.Find(imported.GameDir, imported.Name);
        await RefreshAsync();
    }

    private async Task EditInstanceAsync(McInstance instance)
    {
        var dialog = new InstanceSettingsDialog(App, instance);
        var ok = await dialog.ShowDialog<bool>(Shell);
        if (!ok) return;
        App.Game.SaveInstanceMetadata(instance);
        Toast.Show(this, "实例设置已保存", ToastKind.Success);
        await RefreshAsync();
    }

    private async Task RenameAsync(McInstance instance)
    {
        var name = await TextInputDialog.ShowAsync(Shell, "重命名实例", "新的实例名", instance.Name);
        if (string.IsNullOrWhiteSpace(name) || name == instance.Name) return;
        try
        {
            await App.Instances.RenameAsync(instance, name.Trim());
            Toast.Show(this, "已重命名", ToastKind.Success);
            await RefreshAsync();
        }
        catch (Exception ex) { Toast.Show(this, ex.Message, ToastKind.Error); }
    }

    /// <summary>
    /// 导出「启动配方」：一份几 KB 的 JSON，只含配置与模组清单，不含 jar。
    /// 适合发给朋友「照这个配」，对方导入后启动器会自动对齐版本与参数。
    /// </summary>
    private async Task ExportRecipeAsync(McInstance instance)
    {
        try
        {
            var recipe = LaunchRecipe.FromInstance(instance);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var suggested = Path.Combine(desktop,
                (instance.DisplayName ?? instance.Name) + LaunchRecipe.FileSuffix);

            var path = await Core.FilePicker.SaveFileAsync(Shell, "保存启动配方", suggested, "启动配方", "json");
            if (string.IsNullOrWhiteSpace(path)) return;

            if (await LaunchRecipe.SaveAsync(recipe, path!))
            {
                var open = await Views.Dialogs.ConfirmDialog.ShowAsync(Shell, "已导出启动配方",
                    $"配方包含：\n{LaunchRecipe.Summarize(recipe)}\n\n" +
                    "注意：配方不含 mod jar 本体，对方导入后需要自己装同样的模组。\n\n" +
                    $"保存位置：\n{path}\n\n要打开所在文件夹吗？", "打开文件夹");
                if (open && Path.GetDirectoryName(path) is { } dir)
                    global::Quartzcraft.App.OpenUrl(dir);
            }
            else Toast.Show(Shell, "导出失败，详见日志", ToastKind.Error);
        }
        catch (Exception ex)
        {
            Log.Error("Recipe", ex.Message);
            Toast.Show(Shell, "导出配方失败：" + ex.Message, ToastKind.Error);
        }
    }

    /// <summary>
    /// 导入「启动配方」到当前实例。
    ///
    /// 只覆盖配置类字段（内存 / 参数 / 标题 / 服务器 / 隔离），
    /// 不动存档、账号与图标；导入后列出「对方有而你没有」的模组文件名。
    /// </summary>
    private async Task ImportRecipeAsync(McInstance instance)
    {
        try
        {
            var path = await Core.FilePicker.PickFileAsync(Shell, "选择启动配方", "启动配方", "json");
            if (string.IsNullOrWhiteSpace(path)) return;

            var recipe = await LaunchRecipe.LoadAsync(path!);
            if (recipe is null)
            {
                Toast.Show(Shell, "这个文件不是有效的启动配方", ToastKind.Error);
                return;
            }

            var preview = LaunchRecipe.Summarize(recipe);
            var confirm = await Views.Dialogs.ConfirmDialog.ShowAsync(Shell, "导入启动配方",
                $"{preview}\n\n" +
                $"目标实例：{instance.DisplayName ?? instance.Name}（当前 {instance.VersionId}）\n\n" +
                "导入会覆盖当前实例的内存、参数、窗口标题、默认服务器与隔离设置。\n" +
                "存档、账号、图标不受影响。\n\n确认导入吗？", "确认导入");
            if (!confirm) return;

            var changed = LaunchRecipe.ApplyTo(recipe, instance);
            App.Game.SaveInstanceMetadata(instance);

            var missing = LaunchRecipe.MissingMods(recipe, instance);
            var msg = changed.Count > 0
                ? "已应用：" + string.Join("、", changed)
                : "配方里没有需要修改的配置项";

            if (missing.Count > 0)
            {
                var list = string.Join("\n", missing.Take(12).Select(m => "  · " + m));
                if (missing.Count > 12) list += $"\n  … 还有 {missing.Count - 12} 个";
                msg += $"\n\n配方里还有 {missing.Count} 个模组本地没有：\n{list}\n\n" +
                       "这些需要你自己去下载（启动器不代下，避免装来路不明的 jar）。";
            }
            else if (recipe.Mods.Count > 0)
            {
                msg += "\n\n模组清单与本地一致，可以直接启动。";
            }

            await Views.Dialogs.ConfirmDialog.ShowAsync(Shell, "导入完成", msg, "知道了");
            await RenderDetailAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Recipe", ex.Message);
            Toast.Show(Shell, "导入配方失败：" + ex.Message, ToastKind.Error);
        }
    }

    private async Task DuplicateAsync(McInstance instance)
    {
        var name = await TextInputDialog.ShowAsync(Shell, "复制实例", "新实例名", instance.Name + "-副本");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await App.Instances.DuplicateAsync(instance, name.Trim());
            Toast.Show(this, "实例已复制", ToastKind.Success);
            await RefreshAsync();
        }
        catch (Exception ex) { Toast.Show(this, ex.Message, ToastKind.Error); }
    }

    private async Task ExportAsync(McInstance instance)
    {
        var path = await FilePicker.SaveFileAsync(Shell, "导出实例", instance.Name + ".zip", "压缩包", "*.zip");
        if (path is null) return;
        try
        {
            await App.Instances.ExportAsync(instance, path);
            Toast.Show(this, "已导出：" + path, ToastKind.Success);
        }
        catch (Exception ex) { Toast.Show(this, ex.Message, ToastKind.Error); }
    }

    private async Task DeleteAsync(McInstance instance)
    {
        if (instance.IsExternal)
        {
            if (!await ConfirmDialog.ShowAsync(Shell, "移除引用",
                $"「{instance.DisplayName ?? instance.Name}」是引用原位置的版本，移除后实例库里不再显示它，\n原位置的文件不会被删除。", "移除引用")) return;
            await App.Instances.DeleteAsync(instance);
            Toast.Show(this, "已移除引用（原文件未动）", ToastKind.Success);
            _selected = null;
            await RefreshAsync();
            return;
        }
        if (!await ConfirmDialog.ShowAsync(Shell, "删除实例", $"确定把「{instance.DisplayName ?? instance.Name}」移入回收站吗？\n游戏根目录里的共享资源不会被删除。", "移入回收站")) return;
        await App.Instances.DeleteAsync(instance);
        Toast.Show(this, "实例已移入回收站", ToastKind.Success);
        _selected = null;
        await RefreshAsync();
    }

    private async Task UpgradeAsync(McInstance instance)
    {
        // 共享实例的版本文件在原位置：升级会把新版本装进别人的游戏目录。
        // 这不是不能做，但得让人知道自己动的是哪个目录。
        if (instance.IsExternal &&
            !await ConfirmDialog.ShowAsync(Shell, "升级共享实例",
                $"「{instance.DisplayName ?? instance.Name}」的文件在原位置：\n{instance.GameDir}\n\n" +
                "升级会把新版本安装到这个目录里，其他启动器也会看到它。\n" +
                "如果只想给自己装一份，请先用「复制为独立副本」。", "仍然升级")) return;

        var dialog = new UpgradeDialog(App, instance);
        var result = await dialog.ShowDialog<bool>(Shell);
        if (result) await RefreshAsync();
    }

    /// <summary>把共享实例整个复制进本启动器目录，得到一个不再依赖原位置的独立实例。</summary>
    private async Task CopySharedToLocalAsync(McInstance instance)
    {
        var target = Paths.PortableGameDir;
        var existing = Path.Combine(target, "versions", instance.Name);
        if (Directory.Exists(existing))
        {
            Toast.Show(this, $"本启动器目录里已经有同名版本「{instance.Name}」了", ToastKind.Warning);
            return;
        }
        if (!await ConfirmDialog.ShowAsync(Shell, "复制为独立副本",
                $"会把「{instance.DisplayName ?? instance.Name}」完整复制到：\n{target}\n\n" +
                "之后它和原位置互不影响，原位置的文件保持不动。", "开始复制")) return;

        Toast.Show(this, $"正在复制 {instance.Name} …", ToastKind.Info, 2000);
        try
        {
            await App.Instances.ImportCopyAsync(instance.Dir, target);
            if (!App.Settings.GameDirs.Any(d => string.Equals(d, target, StringComparison.OrdinalIgnoreCase)))
            {
                App.Settings.GameDirs.Add(target);
                App.Settings.Save();
            }
            await RefreshAsync();
            Toast.Show(this, "已复制为独立实例", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(this, ex.Message, ToastKind.Error, 6000);
        }
    }

    /// <summary>补全缺失的 libraries / 客户端 jar / 资源索引；不会改动模组和存档。</summary>
    private async Task CompleteFilesAsync(McInstance instance)
    {
        Toast.Show(this, "正在检查游戏文件…", ToastKind.Info, 2500);
        try
        {
            var (fixedCount, failed) = await FileVerifier.RepairAsync(App, instance, msg => Log.Info("Verify", msg));
            if (fixedCount == 0 && failed == 0)
                Toast.Show(this, "游戏文件完整，没有需要补全的内容", ToastKind.Success, 4500);
            else if (failed == 0)
                Toast.Show(this, $"已补全 {fixedCount} 个文件", ToastKind.Success, 4500);
            else
                Toast.Show(this, $"补全了 {fixedCount} 个，仍有 {failed} 个失败，详情见下载任务", ToastKind.Warning, 7000);
        }
        catch (Exception ex)
        {
            Log.Error("Verify", ex.ToString());
            Toast.Show(this, "检查失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }


    private async Task ImportInstanceAsync()
    {
        var file = await FilePicker.PickFileAsync(Shell, "导入实例", "实例压缩包", "*.zip");
        if (file is null) return;
        try
        {
            await App.Instances.ImportAsync(file, App.CurrentGameDir);
            Toast.Show(this, "导入完成", ToastKind.Success);
            await RefreshAsync();
        }
        catch (Exception ex) { Toast.Show(this, "导入失败：" + ex.Message, ToastKind.Error, 6000); }
    }

    /// <summary>导入整合包：会自动装好对应的加载器版本，并建一个独立实例。</summary>
    private async Task ImportModpackAsync()
    {
        var file = await FilePicker.PickFileAsync(Shell, "导入整合包", "整合包", "*.mrpack", "*.zip");
        if (file is null) return;

        var kind = ModpackInstaller.DetectKind(file);
        if (kind is null)
        {
            Toast.Show(this, "这个压缩包不是整合包（缺 modrinth.index.json 或 manifest.json）", ToastKind.Warning, 6000);
            return;
        }

        Toast.Show(this, $"正在安装 {Path.GetFileName(file)}，大包需要几分钟…", ToastKind.Info, 5000);
        try
        {
            var installer = new ModpackInstaller(App);
            var result = kind == "mrpack"
                ? await installer.InstallMrpackAsync(file, line => Log.Info("Modpack", line))
                : await installer.InstallCursePackAsync(file, line => Log.Info("Modpack", line));
            Toast.Show(this, result.Message, result.Ok ? ToastKind.Success : ToastKind.Error, result.Ok ? 7000 : 9000);
            if (result.Ok)
            {
                await RefreshAsync();
                var created = App.Instances.FindByName(result.InstanceName);
                if (created is not null) await OpenInstanceAsync(created);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Modpack", ex.ToString());
            Toast.Show(this, "整合包安装失败：" + ex.Message, ToastKind.Error, 8000);
        }
    }

    private async Task AddGameDirAsync()
    {
        var dir = await FilePicker.PickFolderAsync(Shell, "选择 .minecraft 目录");
        if (dir is null) return;
        if (!File.Exists(Path.Combine(dir, "launcher_profiles.json")) && !Directory.Exists(Path.Combine(dir, "versions")))
        {
            Toast.Show(this, "该目录不像有效的游戏目录（缺少 versions 文件夹）", ToastKind.Warning);
            return;
        }
        if (!App.Settings.GameDirs.Contains(dir))
        {
            App.Settings.GameDirs.Add(dir);
            App.Settings.Save();
        }
        await RefreshAsync();
    }
}
