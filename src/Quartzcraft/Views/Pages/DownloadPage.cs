using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 资源下载：模组 / 整合包 / 资源包 / 光影 / 地图 / 投影。
///
/// 数据来源按资源类型分流：Modrinth 的库更大、分页更稳，四类常规资源都走它；
/// 地图和投影只有 CurseForge 有，走社区镜像（不需要用户填 Key）。
/// 列表是"滚到底自动接着加载"，一次 30 条，理论上能一直翻到接口给不出数据为止。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "CancellationTokenSource 在每次重建/导航时取消并释放；页面本身由导航生命周期管理。")]
public sealed class DownloadPage : PageBase
{
    private const int PageSize = 30;

    private sealed record KindDef(string Key, string Title, string Icon, bool CurseForge);

    private static readonly KindDef[] Kinds =
    {
        new("mod", "模组", Ico.Puzzle, false),
        new("modpack", "整合包", Ico.Package, false),
        new("resourcepack", "资源包", Ico.Image, false),
        new("shader", "光影", Ico.Sparkle, false),
        new("world", "地图", Ico.Map, true),
        new("schematic", "投影", Ico.Projector, true),
    };

    private sealed record Entry(
        string Source, string Id, string Slug, string Title, string Author,
        string Description, string? IconUrl, long Downloads, string Kind,
        List<string>? Versions = null, List<string>? Loaders = null, string? IncompatReason = null);

    private readonly StackPanel _kindRow = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBox _search = new() { Watermark = "搜索，例如 sodium、create、冒险地图…", MinHeight = 34 };
    private readonly StackPanel _list = new() { Spacing = 6 };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _cartButton;
    private readonly ScrollViewer _scroll;
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, Height = 3, IsVisible = false };

    // ---- 按实例筛选
    private readonly ComboBox _instanceBox = new() { MinHeight = 34, Width = 220, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _onlyBtn = new() { Classes = { "sm" }, Padding = new Thickness(10, 5), BorderThickness = new Thickness(0) };
    private readonly Button _allBtn = new() { Classes = { "sm" }, Padding = new Thickness(10, 5), BorderThickness = new Thickness(0) };
    private readonly TextBlock _filterHint = new()
    {
        FontSize = 11.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 17.8,   // 中文长句需要更宽松的行高
        Margin = new Thickness(0, 2, 0, 0),
    };
    private readonly List<McInstance> _instanceChoices = new();
    private bool _onlyCompatible = true;
    private string? _filterInstanceName;
    private bool _syncingInstanceBox;
    private bool _hookedInstances;

    // ---- 页面容器与链接下载
    private readonly Border _filterBar;
    private readonly Border _linkHost;
    private readonly TextBox _linkUrls = new() { AcceptsReturn = true, MinHeight = 64, Watermark = "每行一个 http/https 直链，例如 https://cdn.modrinth.com/data/…/xxx.jar" };
    private readonly TextBox _linkName = new() { Watermark = "文件名（可选，留空自动推导）", MinHeight = 34 };
    private readonly TextBox _linkDir = new() { MinHeight = 34 };
    private Button _linkStart = null!;
    private Button _linkPause = null!;
    private Button _linkCancel = null!;
    private readonly TextBlock _linkStatus = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _linkBar = new() { Minimum = 0, Maximum = 100, Height = 6, Value = 0 };
    private DownloadTask? _linkTask;
    private Avalonia.Threading.DispatcherTimer? _linkTimer;

    private KindDef _kind = Kinds[0];
    private string _sort = "downloads";
    private int _offset;
    private bool _loading;
    /// <summary>每次 ReloadAsync 自增；发出去的旧请求回来时凭它判断自己是否已经过期。</summary>
    private int _loadGen;
    private bool _hasMore = true;
    private bool _favoritesOnly;
    private CancellationTokenSource? _cts;

    private static readonly HttpClient ImgHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Dictionary<string, Bitmap?> IconCache = new();
    private static readonly SemaphoreSlim IconGate = new(6);
    private static readonly string IconDir = Path.Combine(Core.Paths.CacheDir, "icons");

    public DownloadPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = "资源下载", FontSize = 21, FontWeight = FontWeight.SemiBold });
        header.Children.Add(titles);

        _cartButton = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(13, 7),
            VerticalAlignment = VerticalAlignment.Center,
            Content = CartContent(),
        };
        _cartButton.Click += (_, _) => ShowCart();

        var linkToggle = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(13, 7),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = HeaderIconText(Ico.Link, "链接下载"),
        };
        linkToggle.Click += (_, _) =>
        {
            _linkHost.IsVisible = !_linkHost.IsVisible;
            if (_linkHost.IsVisible) _linkUrls.Focus();
        };

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };

        // BBSMC（BBSMC.net，中文资源社区）。
        // 它没有公开的 JSON 搜索 API，所以做两种用法：
        //   · 直接打开站点浏览；
        //   · 用当前搜索框的中文词去 BBSMC 查（中文名 → 详情页），
        //     找到就打开对应的资源页，下载仍在官网完成（尊重站点登录与防盗链）。
        var bbsmc = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(13, 7),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = HeaderIconText(Ico.External, "BBSMC"),
        };
        ToolTip.SetTip(bbsmc, "在 BBSMC 中文社区里找同名资源（有搜索词时直接搜）");
        bbsmc.Click += async (_, _) => await OpenBbsmcAsync();
        headerActions.Children.Add(bbsmc);
        headerActions.Children.Add(_cartButton);
        headerActions.Children.Add(linkToggle);
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);

        // 搜索 + 排序
        var sortBox = new ComboBox
        {
            MinHeight = 34,
            Width = 128,
            Margin = new Thickness(8, 0, 0, 0),
            ItemsSource = new[] { "按下载量", "按相关度", "最近更新" },
            SelectedIndex = 0,
        };
        sortBox.SelectionChanged += (_, _) =>
        {
            _sort = sortBox.SelectedIndex switch { 1 => "relevance", 2 => "updated", _ => "downloads" };
            _ = ReloadAsync();
        };

        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        searchRow.Children.Add(_search);
        Grid.SetColumn(sortBox, 1);
        searchRow.Children.Add(sortBox);

        BuildKindRow();

        var toolbar = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 10) };
        toolbar.Children.Add(searchRow);
        toolbar.Children.Add(_kindRow);

        _linkHost = BuildLinkPanel();
        _filterBar = BuildFilterBar();

        _scroll = new ScrollViewer
        {
            Content = _list,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _scroll.ScrollChanged += (_, _) =>
        {
            // 离底 800 像素就预加载下一页，滚动手感不会断
            if (_scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 800)
                _ = LoadMoreAsync();
        };

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        footer.Children.Add(_status);
        var more = new Button { Content = "加载更多", Classes = { "sm" }, Padding = new Thickness(12, 5) };
        more.Click += async (_, _) => await LoadMoreAsync();
        Grid.SetColumn(more, 1);
        footer.Children.Add(more);

        var root = new DockPanel { Margin = new Thickness(22, 8, 22, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        DockPanel.SetDock(_filterBar, Dock.Top);
        root.Children.Add(_filterBar);
        DockPanel.SetDock(_linkHost, Dock.Top);
        root.Children.Add(_linkHost);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        DockPanel.SetDock(_busy, Dock.Top);
        root.Children.Add(_busy);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(_scroll);
        Content = root;

        _search.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) await ReloadAsync();
        };
        _search.TextChanged += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_search.Text)) await ReloadAsync();
        };

        RefreshInstanceChoices();
        UpdateFilterBar();
        _linkDir.Text = DefaultDownloadDir();

        App.Cart.Changed += OnCartChanged;
    }

    private static Control HeaderIconText(string icon, string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(Ui.Icon(icon, 15, "TextSecondaryBrush"));
        panel.Children.Add(new TextBlock { Text = text, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    // ------------------------------------------------------------ 按实例筛选

    /// <summary>过滤条：实例下拉 + 「只看兼容 / 全部版本」分段按钮 + 当前条件摘要。</summary>
    private Border BuildFilterBar()
    {
        var stack = new StackPanel { Spacing = 4 };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Icon(Ico.Layers, 15, "AccentBrush"));
        row.Children.Add(new TextBlock
        {
            Text = "按实例筛选",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(_instanceBox);

        var segmented = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Ui.Res("PanelBrush"),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var segRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        _onlyBtn.Content = "只看兼容";
        _allBtn.Content = "全部版本";
        _onlyBtn.Click += async (_, _) => await SetOnlyCompatibleAsync(true);
        _allBtn.Click += async (_, _) => await SetOnlyCompatibleAsync(false);
        segRow.Children.Add(_onlyBtn);
        segRow.Children.Add(_allBtn);
        segmented.Child = segRow;
        row.Children.Add(segmented);

        stack.Children.Add(row);
        stack.Children.Add(_filterHint);

        _instanceBox.SelectionChanged += (_, _) =>
        {
            if (_syncingInstanceBox) return;
            OnInstanceChanged();
        };

        return new Border
        {
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8),
            Margin = new Thickness(0, 10, 0, 0),
            Child = stack,
        };
    }

    /// <summary>当前过滤目标：优先用户在下拉里选的实例，其次设置里的选中实例，最后第一个。</summary>
    private ResourceTarget? Target => CurrentInstance is { } inst ? ResourceTarget.FromInstance(inst) : null;

    private void RefreshInstanceChoices()
    {
        var all = App.Instances.Instances;
        _syncingInstanceBox = true;
        try
        {
            _instanceChoices.Clear();
            _instanceChoices.AddRange(all);
            _instanceBox.ItemsSource = all.Select(i => $"{i.DisplayName ?? i.Name} · {ResourceTarget.FromInstance(i).Condition}").ToList();

            var wanted = _filterInstanceName ?? App.Settings.SelectedInstance;
            var idx = wanted is null ? -1 : all.FindIndex(i => i.Name == wanted);
            if (idx < 0) idx = all.Count > 0 ? 0 : -1;
            _instanceBox.SelectedIndex = idx;
            _filterInstanceName = idx >= 0 ? all[idx].Name : null;
        }
        finally
        {
            _syncingInstanceBox = false;
        }
    }

    private void OnInstanceChanged()
    {
        if (_instanceBox.SelectedIndex < 0 || _instanceBox.SelectedIndex >= _instanceChoices.Count) return;
        var instance = _instanceChoices[_instanceBox.SelectedIndex];
        _filterInstanceName = instance.Name;
        if (App.Settings.SelectedInstance != instance.Name)
        {
            App.Settings.SelectedInstance = instance.Name;
            try { App.Settings.Save(); } catch { }
        }
        UpdateFilterBar();
        _ = ReloadAsync();
    }

    private async Task SetOnlyCompatibleAsync(bool only)
    {
        if (_onlyCompatible == only) return;
        _onlyCompatible = only;
        UpdateFilterBar();
        await ReloadAsync();
    }

    private void UpdateFilterBar()
    {
        _onlyBtn.Background = _onlyCompatible ? Ui.Res("AccentBrushSoft") : Brushes.Transparent;
        _allBtn.Background = _onlyCompatible ? Brushes.Transparent : Ui.Res("AccentBrushSoft");
        _onlyBtn.Foreground = _onlyCompatible ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush");
        _allBtn.Foreground = _onlyCompatible ? Ui.Res("TextSecondaryBrush") : Ui.Res("AccentBrush");

        var target = Target;
        if (_instanceChoices.Count == 0)
            _filterHint.Text = "还没有实例：先装一个游戏版本，才能按实例筛版本。";
        else if (target is null || target.McVersion.Length == 0)
            _filterHint.Text = "这个实例没识别出 MC 版本，暂不按版本过滤。";
        else
            _filterHint.Text = $"当前条件：实例 {target.Display} · {target.Condition} · " +
                               (_onlyCompatible
                                   ? "只看兼容（服务端用 game_versions / loaders 过滤）"
                                   : "全部版本（不兼容的会标出原因）");
    }

    private void HookInstances()
    {
        if (_hookedInstances) return;
        _hookedInstances = true;
        App.Instances.Changed += OnInstancesChanged;
    }

    private void UnhookInstances()
    {
        if (!_hookedInstances) return;
        _hookedInstances = false;
        App.Instances.Changed -= OnInstancesChanged;
    }

    private void OnInstancesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        var before = Target?.Condition;
        RefreshInstanceChoices();
        UpdateFilterBar();
        // 启动时实例扫描是后台跑的：扫完若过滤条件变了，当前这份列表已经不适用了
        if (before != Target?.Condition && _list.Children.Count > 0 && !_favoritesOnly) _ = ReloadAsync();
    });

    // ------------------------------------------------------------ 链接下载

    private Border BuildLinkPanel()
    {
        var stack = new StackPanel { Spacing = 8 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Icon(Ico.Link, 15, "AccentBrush"));
        head.Children.Add(new TextBlock
        {
            Text = "链接下载",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock
        {
            Text = "任意 http/https 直链 · 多线程分片 · 暂停续传 · 支持一次粘贴多条",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);
        stack.Children.Add(_linkUrls);

        var dirRow = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*,Auto") };
        dirRow.Children.Add(_linkName);
        _linkDir.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(_linkDir, 1);
        dirRow.Children.Add(_linkDir);
        var browse = new Button { Content = "选择目录", Classes = { "sm" }, Padding = new Thickness(10, 5), Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            var picked = await Core.FilePicker.PickFolderAsync(Shell, "选择保存目录");
            if (!string.IsNullOrWhiteSpace(picked)) _linkDir.Text = picked;
        };
        Grid.SetColumn(browse, 2);
        dirRow.Children.Add(browse);
        stack.Children.Add(dirRow);

        _linkStart = new Button { Content = "开始下载", Classes = { "primary" }, Padding = new Thickness(14, 6) };
        _linkStart.Click += async (_, _) => await StartLinkDownloadAsync();
        _linkPause = new Button { Content = "暂停", Classes = { "sm" }, Padding = new Thickness(12, 5), IsEnabled = false };
        _linkPause.Click += (_, _) => ToggleLinkPause();
        _linkCancel = new Button { Content = "取消", Classes = { "sm" }, Padding = new Thickness(12, 5), IsEnabled = false };
        _linkCancel.Click += (_, _) => CancelLinkDownload();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(_linkStart);
        actions.Children.Add(_linkPause);
        actions.Children.Add(_linkCancel);

        var actionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        actionRow.Children.Add(actions);
        _linkStatus.Margin = new Thickness(10, 0, 0, 0);
        _linkStatus.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_linkStatus, 1);
        actionRow.Children.Add(_linkStatus);
        stack.Children.Add(actionRow);
        stack.Children.Add(_linkBar);

        return new Border
        {
            IsVisible = false,
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 10, 0, 0),
            Child = stack,
        };
    }

    private string DefaultDownloadDir()
    {
        try
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) return downloads;
        }
        catch { }
        var instance = CurrentInstance;
        if (instance is not null)
        {
            try { if (Directory.Exists(instance.ContentRoot)) return instance.ContentRoot; } catch { }
        }
        return Core.Paths.DataDir;
    }

    private static bool IsHttp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task StartLinkDownloadAsync()
    {
        if (_linkTask is { } busy && busy.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused)
        {
            Toast.Show(this, "上一个链接下载还没结束，先暂停或取消它", ToastKind.Warning, 4000);
            return;
        }

        var raw = (_linkUrls.Text ?? "")
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var urls = raw.Where(IsHttp).ToList();
        if (urls.Count == 0)
        {
            Toast.Show(this, "先粘贴至少一个 http/https 直链（每行一个）", ToastKind.Warning, 5000);
            return;
        }
        if (urls.Count != raw.Count)
            Toast.Show(this, $"已跳过 {raw.Count - urls.Count} 条不是 http/https 的链接", ToastKind.Warning, 5000);

        var dir = (_linkDir.Text ?? "").Trim();
        if (dir.Length == 0) dir = DefaultDownloadDir();
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex)
        {
            Toast.Show(this, "保存目录不可用：" + ex.Message, ToastKind.Error, 6000);
            return;
        }

        var manualName = (_linkName.Text ?? "").Trim();
        _linkStart.IsEnabled = false;
        _linkStatus.Text = "正在解析文件名/大小…";

        try
        {
            // HEAD 一次拿到文件名与大小：后面的分片判定不用再探一遍，进度条也能立刻显示总量
            var probed = await Task.WhenAll(urls.Select(async u => (Url: u, Info: await DownloadService.InspectAsync(u))));

            var task = App.Download.CreateTask("链接下载", $"{urls.Count} 个文件");
            task.MaxConcurrency = Math.Clamp(urls.Count, 1, 4);

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (url, info) in probed)
            {
                // 只有单个链接时才让「文件名」输入框生效，多链接按各自 URL 推导
                var name = urls.Count == 1 && manualName.Length > 0
                    ? DownloadService.SanitizeFileName(manualName)
                    : info.Name;
                name = MakeUnique(name, used);
                task.Items.Add(new DownloadItem
                {
                    Url = url,
                    Dest = Path.Combine(dir, name),
                    DisplayName = name,
                    ExpectedSize = info.Size > 0 ? info.Size : null,
                    Category = "链接下载",
                });
            }

            _linkTask = task;
            _linkPause.Content = "暂停";
            _linkPause.IsEnabled = true;
            _linkCancel.IsEnabled = true;
            StartLinkTimer();
            _ = RunLinkTaskAsync(task);
            Toast.Show(this, $"已加入 {urls.Count} 个链接 → {dir}", ToastKind.Info, 4000);
        }
        catch (Exception ex)
        {
            _linkStart.IsEnabled = true;
            _linkStatus.Text = "启动失败：" + ex.Message;
            Toast.Show(this, "启动失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async Task RunLinkTaskAsync(DownloadTask task)
    {
        try
        {
            await App.Downloads.RunAsync(App.Download, task);
        }
        catch (Exception ex)
        {
            Core.Log.Warn("Download", "链接下载失败：" + ex.Message);
        }
        finally
        {
            StopLinkTimer();
            RefreshLinkStatus();
            _linkStart.IsEnabled = true;
            _linkPause.IsEnabled = false;
            _linkCancel.IsEnabled = false;
            _linkPause.Content = "暂停";
        }
    }

    private void StartLinkTimer()
    {
        StopLinkTimer();
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        timer.Tick += (_, _) => RefreshLinkStatus();
        _linkTimer = timer;
        timer.Start();
    }

    private void StopLinkTimer()
    {
        try { _linkTimer?.Stop(); } catch { }
        _linkTimer = null;
    }

    private void RefreshLinkStatus()
    {
        var task = _linkTask;
        if (task is null) return;

        _linkBar.Value = task.Percent;
        _linkPause.Content = task.State == DownloadState.Paused ? "继续" : "暂停";
        _linkPause.IsEnabled = task.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused;
        _linkCancel.IsEnabled = !task.IsFinished;

        var parts = new List<string>();
        if (task.State == DownloadState.Completed)
        {
            var elapsed = (task.FinishedAt ?? DateTime.Now) - task.Started;
            parts.Add($"完成：{task.CompletedCount}/{task.Items.Count} 个");
            parts.Add(FmtBytes(task.Received));
            parts.Add($"用时 {elapsed.TotalSeconds:F1}s");
        }
        else if (task.State == DownloadState.Failed)
        {
            parts.Add($"失败：{task.Error ?? "未知错误"}");
            parts.Add($"{task.CompletedCount}/{task.Items.Count} 个已完成");
        }
        else if (task.State == DownloadState.Cancelled)
        {
            parts.Add("已取消");
            parts.Add($"{task.CompletedCount}/{task.Items.Count} 个已完成");
        }
        else
        {
            if (task.State == DownloadState.Paused) parts.Add("已暂停");
            parts.Add($"{task.CompletedCount}/{task.Items.Count} 个");
            parts.Add($"{FmtBytes(task.Received)}/{FmtBytes(task.Total)}（{task.Percent:F0}%）");
            parts.Add($"{task.Speed / 1024 / 1024:F2} MB/s");
            if (task.Eta > TimeSpan.Zero) parts.Add($"剩余 {FmtEta(task.Eta)}");
            // 分片与连接数是「真的在并发」的直接证据，放在界面上比藏在设置里有说服力
            if (task.ActiveSegments > 0) parts.Add($"分片 {task.ActiveSegments}");
            if (task.ActiveConnections > 0) parts.Add($"连接 {task.ActiveConnections}");
        }
        _linkStatus.Text = string.Join(" · ", parts);
    }

    private void ToggleLinkPause()
    {
        if (_linkTask is null) return;
        if (_linkTask.State == DownloadState.Paused) App.Downloads.Resume(_linkTask);
        else App.Downloads.Pause(_linkTask);
        RefreshLinkStatus();
    }

    private void CancelLinkDownload()
    {
        if (_linkTask is null) return;
        App.Downloads.Cancel(_linkTask);
        RefreshLinkStatus();
    }

    private static string MakeUnique(string name, HashSet<string> used)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var candidate = name;
        var i = 2;
        while (!used.Add(candidate)) candidate = $"{baseName} ({i++}){ext}";
        return candidate;
    }

    /// <summary>字节数 → 12.3 MB。进度文案里到处用，抽一个免得每处自己算。</summary>
    private static string FmtBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }

    private static string FmtEta(TimeSpan eta)
    {
        if (eta <= TimeSpan.Zero) return "—";
        return eta.TotalHours >= 1 ? $"{(int)eta.TotalHours}h{eta.Minutes:00}m" : $"{(int)eta.TotalMinutes:00}:{eta.Seconds:00}";
    }

    private void OnCartChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        _cartButton.Content = CartContent();
    });

    private Control CartContent()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(Ui.Icon(Ico.Cart, 15, "TextSecondaryBrush"));
        panel.Children.Add(new TextBlock
        {
            Text = App.Cart.Count == 0 ? "购物车" : $"购物车 {App.Cart.Count}",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private void BuildKindRow()
    {
        _kindRow.Children.Clear();
        foreach (var kind in Kinds)
        {
            var k = kind;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(Ui.Icon(k.Icon, 14, !_favoritesOnly && k == _kind ? "AccentBrush" : "TextSecondaryBrush"));
            content.Children.Add(new TextBlock
            {
                Text = k.Title,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = !_favoritesOnly && k == _kind ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush"),
                FontWeight = !_favoritesOnly && k == _kind ? FontWeight.SemiBold : FontWeight.Normal,
            });

            var btn = new Button
            {
                Content = content,
                Padding = new Thickness(11, 6),
                Margin = new Thickness(0, 0, 4, 0),
                CornerRadius = new CornerRadius(10),
                Background = !_favoritesOnly && k == _kind ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Tag = k.Key,
            };
            btn.Click += async (_, _) =>
            {
                _kind = k;
                _favoritesOnly = false;
                BuildKindRow();
                await ReloadAsync();
            };
            _kindRow.Children.Add(btn);
        }

        // 收藏夹：本地筛选，不发网络请求
        var favContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        favContent.Children.Add(Ui.Icon(Ico.StarLine, 14, _favoritesOnly ? "AccentBrush" : "TextSecondaryBrush"));
        favContent.Children.Add(new TextBlock
        {
            Text = App.Favorites.Count == 0 ? "收藏夹" : $"收藏夹 {App.Favorites.Count}",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _favoritesOnly ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush"),
            FontWeight = _favoritesOnly ? FontWeight.SemiBold : FontWeight.Normal,
        });
        var favBtn = new Button
        {
            Content = favContent,
            Padding = new Thickness(11, 6),
            Margin = new Thickness(10, 0, 0, 0),
            CornerRadius = new CornerRadius(10),
            Background = _favoritesOnly ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        favBtn.Click += async (_, _) =>
        {
            _favoritesOnly = true;
            BuildKindRow();
            await ReloadAsync();
        };
        _kindRow.Children.Add(favBtn);
    }

    public override async Task LoadAsync()
    {
        HookInstances();
        var before = Target?.Condition;
        RefreshInstanceChoices();
        UpdateFilterBar();
        // 实例变了（在实例库切换、导入新版本）就按新条件重查，否则沿用上次的列表
        if (_list.Children.Count == 0 || before != Target?.Condition) await ReloadAsync();
    }

    public override void OnNavigatedAway()
    {
        App.Cart.Changed -= OnCartChanged;   // 购物车是长生命周期服务，不取消会每次进页多订阅一次
        UnhookInstances();
        _cts?.Cancel();
    }

    private async Task ReloadAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();          // 旧源不释放，挂在它上面的续期注册会一直留着
        _cts = new CancellationTokenSource();
        _loadGen++;               // 让还在飞的旧请求作废，别把旧数据写回列表

        _offset = 0;
        _hasMore = true;
        _loading = false;         // 旧请求被取消后不会再有机会复位它
        _list.Children.Clear();

        if (_favoritesOnly)
        {
            RenderFavorites();
            return;
        }

        _status.Text = "正在加载…";
        await LoadMoreAsync();
    }

    private void RenderFavorites()
    {
        var keyword = (_search.Text ?? "").Trim();
        var items = App.Favorites.Items
            .Where(i => keyword.Length == 0 || i.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _list.Children.Clear();
        if (items.Count == 0)
        {
            _list.Children.Add(Ui.EmptyState(Ico.StarLine, "收藏夹是空的", null));
            _status.Text = "共 0 个收藏";
            return;
        }
        foreach (var item in items)
        {
            var entry = new Entry(item.Source, item.Id, item.Slug, item.Title, "已收藏",
                KindLabel(item.Kind), item.IconUrl, item.Downloads, item.Kind);
            _list.Children.Add(EntryRow(entry));
        }
        _status.Text = $"共 {items.Count} 个收藏 · 点星标可取消收藏";
    }

    private static string KindLabel(string kind) => kind switch
    {
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "world" => "地图",
        "schematic" => "投影",
        _ => "模组",
    };

    private async Task LoadMoreAsync()
    {
        if (_favoritesOnly) return;
        if (_loading || !_hasMore) return;
        var gen = _loadGen;
        _loading = true;
        _busy.IsVisible = true;

        var ct = _cts?.Token ?? CancellationToken.None;
        var keyword = (_search.Text ?? "").Trim();
        var firstPage = _offset == 0;
        var skeleton = false;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        // 首屏先把骨架铺上：网络往返再慢，界面也是「立刻有反应」
        if (firstPage)
        {
            _list.Children.Clear();
            for (var i = 0; i < 6; i++) _list.Children.Add(SkeletonRow());
            skeleton = true;
            _status.Text = _kind.CurseForge
                ? "正在连 CurseForge 镜像（首次约 10~20 秒，之后有缓存）…"
                : "正在连接 Modrinth…";
        }

        try
        {
            var entries = await FetchAsync(keyword, _offset, PageSize, ct);
            if (gen != _loadGen) return;   // 期间用户切了实例/分类：结果作废，别覆盖新列表
            Core.Log.Debug("Download", $"{_kind.Key} 取到 {entries.Count} 条，用时 {watch.ElapsedMilliseconds} ms");
            if (skeleton)
            {
                _list.Children.Clear();
                skeleton = false;
            }

            if (entries.Count == 0)
            {
                _hasMore = false;
                if (_offset == 0) _list.Children.Add(EmptyHint(keyword));
            }
            else
            {
                foreach (var e in entries) _list.Children.Add(EntryRow(e));
                _offset += entries.Count;
                if (entries.Count < PageSize) _hasMore = false;
            }

            watch.Stop();
            _status.Text = _offset == 0
                ? "没有结果"
                : $"已加载 {_offset} 个 · 本页 {watch.ElapsedMilliseconds} ms" + (_hasMore ? "，继续下滑加载更多" : "，已经到底了");

            // CurseForge 镜像拼一页要十几秒，趁用户还在看第一页，后台把第二页先取回来存缓存，
            // 这样往下滑就是秒出。
            if (firstPage && _hasMore && _kind.CurseForge)
            {
                var nextOffset = _offset;
                var nextKeyword = keyword;
                _ = Task.Run(async () =>
                {
                    try { await FetchAsync(nextKeyword, nextOffset, PageSize, CancellationToken.None); }
                    catch { }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (gen != _loadGen) return;
            if (skeleton) { _list.Children.Clear(); skeleton = false; }
            // 加载失败时先做一次联网诊断，把「为什么失败」说清楚，而不是只贴异常信息。
            _ = ExplainFailureAsync(ex);
            _hasMore = false;
        }
        finally
        {
            // 过期请求不能复位新请求的状态，否则 _busy 会提前消失、下一屏加载被误判为「已在加载」
            if (gen == _loadGen)
            {
                if (skeleton) _list.Children.Clear();
                _loading = false;
                _busy.IsVisible = false;
            }
        }
    }

    /// <summary>骨架行：一个方块图标位 + 两行文字条，用于等待接口返回时占位。</summary>
    private static Control SkeletonRow()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Height = 62,
            Margin = new Thickness(0, 1, 0, 1),
            Opacity = 0.75,
        };

        var box = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("PanelBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(box);

        var lines = new StackPanel { Spacing = 8, Margin = new Thickness(11, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new Border
        {
            Height = 11,
            Width = 210,
            CornerRadius = new CornerRadius(4),
            Background = Ui.Res("PanelBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        lines.Children.Add(new Border
        {
            Height = 9,
            Width = 340,
            CornerRadius = new CornerRadius(4),
            Background = Ui.Res("PanelBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Opacity = 0.6,
        });
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);

        return grid;
    }

/// <summary>
    /// 用当前搜索框的词去 BBSMC 找资源。
    ///
    /// 中文词先经 ChineseSearch 换成英文 slug（BBSMC 的 URL 用英文 slug），
    /// 再抓详情页拿中文标题。找到就打开对应页面，找不到就打开站内列表页。
    /// 下载仍在官网完成——尊重站点的登录与防盗链，也避免装到来路不明的 jar。
    /// </summary>
    private async Task OpenBbsmcAsync()
    {
        var keyword = (_search.Text ?? "").Trim();
        if (keyword.Length == 0)
        {
            global::Quartzcraft.App.OpenUrl("https://bbsmc.net/mods");
            return;
        }

        try
        {
            // 中文 → 英文 slug 候选
            var terms = new List<string> { keyword };
            if (ChineseSearch.ContainsChinese(keyword))
            {
                foreach (var (english, _) in ChineseSearch.TranslateByDictionary(keyword))
                    terms.Add(english.Split(' ')[0]);
                foreach (var part in keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    terms.Add(part);
            }

            foreach (var term in terms.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var slug = term.ToLowerInvariant().Replace(" ", "-");
                if (slug.Length == 0) continue;
                var item = await App.Bbsmc.GetAsync(slug, "mod");
                if (item is not null
                    && item.Title.Length > 0
                    && !item.Title.Equals(slug, StringComparison.OrdinalIgnoreCase))
                {
                    Toast.Show(Shell, $"已打开 BBSMC：{item.Title}", ToastKind.Success);
                    BbsmcService.OpenPage(item);
                    return;
                }
            }

            // 没直连命中 → 用中文标题在列表里模糊找
            if (ChineseSearch.ContainsChinese(keyword))
            {
                var found = await App.Bbsmc.FindByChineseAsync(keyword);
                if (found is not null)
                {
                    Toast.Show(Shell, $"已打开 BBSMC：{found.Title}", ToastKind.Success);
                    BbsmcService.OpenPage(found);
                    return;
                }
            }

            // 都没有 → 打开模组列表页
            global::Quartzcraft.App.OpenUrl("https://bbsmc.net/mods");
            Toast.Show(Shell, "BBSMC 里没找到同名资源，已打开模组列表页", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Quartzcraft.Core.Log.Warn("BBSMC", "打开失败：" + ex.Message);
            Toast.Show(Shell, "打开 BBSMC 失败：" + ex.Message, ToastKind.Error);
        }
    }

    /// <summary>
    /// 把「加载失败」翻译成用户能动手解决的话。
    ///
    /// 直接贴 HttpRequestException 的英文消息对普通玩家没用。
    /// 这里先探一次网络，能区分：本地完全不通 / 只有 Modrinth 或 CurseForge 被限制 /
    /// 服务端临时故障。三种情况的建议完全不同。
    /// </summary>
    private async Task ExplainFailureAsync(Exception ex)
    {
        try
        {
            var report = await Connectivity.CheckAsync(force: true);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                var target = _kind.CurseForge ? "CurseForge" : "Modrinth";
                _status.Text = report.AllOk
                    ? $"{target} 暂时不可用（其他服务正常，可能是服务端波动）。稍后点「重试」，或在设置里切换下载源。"
                    : report.Summary() + $"。{target} 的内容因此取不到。";
            });
        }
        catch (Exception inner)
        {
            Quartzcraft.Core.Log.Debug("Download", "诊断失败：" + inner.Message);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                _status.Text = "加载失败：" + ex.Message);
        }
    }

    private async Task<List<Entry>> FetchAsync(string keyword, int offset, int limit, CancellationToken ct)
    {
        var target = Target;
        var loader = target?.Loaders.FirstOrDefault();
        var gameVersion = target?.McVersion;

        // 「只看兼容」时把版本 / 加载器交给服务端过滤（Modrinth 的 game_versions / loaders），
        // 「全部版本」则放开过滤，改由 ResourceFilter 在本地标出「为什么不兼容」。
        var filterVersion = _onlyCompatible && !string.IsNullOrEmpty(gameVersion) ? gameVersion : null;
        var filterLoader = _onlyCompatible ? loader : null;

        // 中文关键字处理：Modrinth / CurseForge 只认英文，直接查「钠」一条都搜不到。
        // ChineseSearch 先试原文，再用内置词典 / AI 翻译把关键字改写成英文。
        // 只在第一页改写（后面的页沿用同一个已改写词，否则每页都可能翻出不同的词）。
        var query = keyword;
        if (offset == 0 && ChineseSearch.ContainsChinese(keyword))
        {
            var outcome = await ChineseSearch.SearchAsync(
                keyword,
                (q, c) => App.Modrinth.SearchAsync(q, _kind.Key, filterLoader, filterVersion, limit, 0, _sort, c),
                ResourceTranslate.For(App),
                ct);

            if (outcome.Hits.Count > 0 && !outcome.Rewritten)
                return outcome.Hits.Select(h => ToEntry(h, target)).ToList();   // 原文直接命中

            if (outcome.Rewritten && !string.IsNullOrEmpty(outcome.EffectiveQuery))
                query = outcome.EffectiveQuery.Split(" / ")[0].Trim();          // 用改写后的英文查

            _lastChineseNote = outcome.QueryNote;
        }

        if (!_kind.CurseForge)
        {
            var hits = await App.Modrinth.SearchAsync(query, _kind.Key, filterLoader, filterVersion, limit, offset, _sort, ct);
            return hits.Select(h => ToEntry(h, target)).ToList();
        }

        // 地图 / 投影在 CurseForge 上基本不标游戏版本，带上版本过滤会一条都搜不到
        var cfVersion = _kind.Key is "world" or "schematic" ? null : filterVersion;
        var cfHits = await App.CurseForge.SearchAsync(query, _kind.Key, cfVersion, limit, offset, _sort, filterLoader, null, ct);
        return cfHits.Select(h => new Entry("curseforge", h.Id.ToString(), "", h.Title, h.Author,
            h.Description, h.IconUrl, h.Downloads, _kind.Key)).ToList();
    }

    /// <summary>上一次中文搜索的说明（「已译为 sodium」这类），显示在状态栏。</summary>
    private string? _lastChineseNote;

    /// <summary>把 Modrinth 的搜索命中转成列表行，并算出「不兼容 + 原因」。</summary>
    private Entry ToEntry(ModrinthService.Hit h, ResourceTarget? target)
    {
        var loaders = ResourceFilter.PickLoaders(h.Categories);
        var verdict = target is null
            ? Compatibility.Compatible
            : ResourceFilter.Judge(target, h.Versions, loaders, h.ProjectType);
        return new Entry("modrinth", h.Id, h.Slug, h.Title, h.Author, h.Description, h.IconUrl,
            h.Downloads, _kind.Key, h.Versions, loaders, verdict.Reason);
    }

    private Control EmptyHint(string keyword)
    {
        if (_onlyCompatible && Target is { McVersion.Length: > 0 } target)
        {
            return Ui.EmptyState(
                Ico.Search,
                string.IsNullOrEmpty(keyword) ? "这个实例下没有搜到资源" : $"「{keyword}」没有适配 {target.Condition} 的结果",
                "可以切到「全部版本」看看——不兼容的资源会标出它需要什么版本。",
                "看全部版本",
                btn => { _ = SetOnlyCompatibleAsync(false); });
        }

        return new TextBlock
        {
            Text = string.IsNullOrEmpty(keyword)
                ? "这一栏暂时没取到数据，可能是网络问题，稍后再试一次。"
                : $"没找到和「{keyword}」相关的内容。",
            FontSize = 12.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Margin = new Thickness(4, 30, 4, 4),
        };
    }

    private Control EntryRow(Entry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        var icon = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("PanelBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        grid.Children.Add(icon);
        _ = LoadIconAsync(e.IconUrl, icon);

        var texts = new StackPanel { Spacing = 2, Margin = new Thickness(11, 0, 8, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = e.Title,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 360,
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = e.Source == "modrinth" ? "Modrinth" : "CurseForge",
            FontSize = 9.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });
        texts.Children.Add(titleRow);
        var descBlock = new TextBlock
        {
            Text = e.Description,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
        };
        texts.Children.Add(descBlock);
        texts.Children.Add(new TextBlock
        {
            Text = $"{e.Author} · {FormatCount(e.Downloads)} 次下载",
            FontSize = 10.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });

        // 不兼容时把原因写清楚：「需要 1.20.1，当前 1.21.11」比一个红点有用得多
        if (!string.IsNullOrEmpty(e.IncompatReason))
        {
            var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 3, 0, 0) };
            badge.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = Ui.Res("WarningBrush"),
                Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "不兼容",
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Ui.Res("TextPrimaryBrush"),
                },
            });
            badge.Children.Add(new TextBlock
            {
                Text = e.IncompatReason,
                FontSize = 10.5,
                Foreground = Ui.Res("WarningBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.3,   // 中文长句需要更宽松的行高
                MaxWidth = 460,
                VerticalAlignment = VerticalAlignment.Center,
            });
            texts.Children.Add(badge);
        }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var item = ToCartItem(e);

        // 资源简介汉化：走助手同一套 AI 配置，结果按「资源 id + 原文哈希」落本地缓存。
        // 没配 AI / 翻译开关关掉时按钮直接显示不可用，不会假装给出译文。
        var translate = new Button { Classes = { "sm" }, Padding = new Thickness(8, 5), Content = "译" };
        ToolTip.SetTip(translate, Services.ResourceTranslate.For(App).CanTranslate
            ? "把简介翻译成简体中文（结果会缓存）"
            : "先在设置里给 Breeze 助手配置 AI，才能翻译简介");
        translate.IsEnabled = Services.ResourceTranslate.For(App).CanTranslate;
        var showingTranslation = false;
        translate.Click += async (_, _) =>
        {
            var service = Services.ResourceTranslate.For(App);
            if (showingTranslation)
            {
                descBlock.Text = e.Description;
                showingTranslation = false;
                translate.Content = "译";
                return;
            }
            translate.IsEnabled = false;
            translate.Content = "…";
            try
            {
                var r = await service.TranslateAsync($"{e.Source}:{e.Id}", e.Title, e.Description);
                if (r.Translated)
                {
                    descBlock.Text = r.Text;
                    showingTranslation = true;
                    translate.Content = "原文";
                }
                else
                {
                    Toast.Show(this, r.Note ?? "翻译失败，先显示原文", ToastKind.Warning);
                    translate.Content = "译";
                }
            }
            catch (Exception ex)
            {
                Toast.Show(this, "翻译失败：" + ex.Message, ToastKind.Error);
                translate.Content = "译";
            }
            finally
            {
                translate.IsEnabled = true;
            }
        };
        actions.Children.Add(translate);

        var star = new Button { Classes = { "sm" }, Padding = new Thickness(8, 5) };
        void SyncStar()
        {
            star.Content = Ui.Icon(Ico.StarLine, 15,
                App.Favorites.Contains(item) ? "AccentBrush" : "TextSecondaryBrush");
            ToolTip.SetTip(star, App.Favorites.Contains(item) ? "取消收藏" : "收藏");
        }
        SyncStar();
        star.Click += (_, _) =>
        {
            var added = App.Favorites.Toggle(item);
            Toast.Show(this, added ? $"已收藏：{e.Title}" : $"已取消收藏：{e.Title}", ToastKind.Info);
            if (_favoritesOnly)
            {
                BuildKindRow();
                RenderFavorites();
                return;
            }
            BuildKindRow();
            SyncStar();
        };
        actions.Children.Add(star);

        var cart = new Button { Classes = { "sm" }, Padding = new Thickness(9, 5) };
        cart.Content = App.Cart.Contains(item) ? "已加入" : "加入购物车";
        cart.Click += (_, _) =>
        {
            var added = App.Cart.Toggle(item);
            cart.Content = App.Cart.Contains(item) ? "已加入" : "加入购物车";
            Toast.Show(this, added ? $"已加入购物车：{e.Title}" : "已从购物车移除", ToastKind.Info);
        };
        actions.Children.Add(cart);

        var install = new Button { Classes = { "primary" }, Padding = new Thickness(11, 5), Content = "安装" };
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            install.Content = "安装中";
            try { await InstallOneAsync(e); }
            finally { install.IsEnabled = true; install.Content = "安装"; }
        };
        actions.Children.Add(install);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10),
            Child = grid,
        };
    }

    private static CartItem ToCartItem(Entry e) => new()
    {
        Source = e.Source,
        Id = e.Id,
        Slug = e.Slug,
        Title = e.Title,
        IconUrl = e.IconUrl,
        Kind = e.Kind,
        Downloads = e.Downloads,
    };

    private async Task LoadIconAsync(string? url, Border host)
    {
        var bmp = await GetIconAsync(url);
        if (bmp is null) return;
        var img = new Image { Source = bmp, Width = 46, Height = 46, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
        host.Child = img;
    }

    private static async Task<Bitmap?> GetIconAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        lock (IconCache) if (IconCache.TryGetValue(url!, out var cached)) return cached;

        // 图标缓存落盘：同一个模组第二次进页面就不用再等网络
        string file = "";
        try
        {
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url!))).ToLowerInvariant();
            file = Path.Combine(IconDir, key + ".img");
            if (File.Exists(file))
            {
                using var fs = File.OpenRead(file);
                var local = new Bitmap(fs);
                lock (IconCache) IconCache[url!] = local;
                return local;
            }
        }
        catch { }

        // 一次只放 6 个请求，避免首屏几十个图标互相抢带宽把列表拖死
        await IconGate.WaitAsync();
        try
        {
            lock (IconCache) if (IconCache.TryGetValue(url!, out var again)) return again;
            var bytes = await ImgHttp.GetByteArrayAsync(url);
            using var ms = new MemoryStream(bytes);
            var bmp = new Bitmap(ms);
            lock (IconCache) IconCache[url!] = bmp;
            if (file.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(IconDir);
                    File.WriteAllBytes(file, bytes);
                }
                catch { }
            }
            return bmp;
        }
        catch
        {
            lock (IconCache) IconCache[url!] = null;
            return null;
        }
        finally { IconGate.Release(); }
    }

    private McInstance? CurrentInstance
    {
        get
        {
            var all = App.Instances.Instances;
            if (all.Count == 0) return null;
            var name = _filterInstanceName ?? App.Settings.SelectedInstance;
            return all.FirstOrDefault(i => i.Name == name) ?? all[0];
        }
    }

    private McInstance? TargetInstance => CurrentInstance;

    private async Task<bool> InstallOneAsync(Entry e)
    {
        var instance = TargetInstance;
        if (instance is null)
        {
            Toast.Show(this, "先装一个游戏版本，资源才有地方放", ToastKind.Warning, 5000);
            return false;
        }

        try
        {
            if (e.Source == "modrinth")
            {
                var hit = new ModrinthService.Hit
                {
                    Id = e.Id,
                    Slug = e.Slug,
                    Title = e.Title,
                    Description = e.Description,
                    IconUrl = e.IconUrl,
                    Author = e.Author,
                    Downloads = e.Downloads,
                    ProjectType = e.Kind,
                };
                var loader = instance.Loaders.FirstOrDefault();
                var ok = await App.Modrinth.InstallAsync(App, hit, instance, loader, instance.VersionId);
                Toast.Show(this, ok ? $"已安装 {e.Title}" : $"{e.Title} 没有适配 {instance.VersionId} 的版本",
                    ok ? ToastKind.Success : ToastKind.Warning, 5000);
                return ok;
            }

            var cfHit = new CurseForgeService.Hit
            {
                Id = int.Parse(e.Id),
                Title = e.Title,
                Description = e.Description,
                IconUrl = e.IconUrl,
                Author = e.Author,
                Downloads = e.Downloads,
                ProjectType = e.Kind,
            };
            var (okCf, message) = await App.CurseForge.InstallAsync(App, cfHit, instance, instance.VersionId);
            Toast.Show(this, okCf ? $"已安装 {e.Title}" : message, okCf ? ToastKind.Success : ToastKind.Warning, 6000);
            return okCf;
        }
        catch (Exception ex)
        {
            Toast.Show(this, "安装失败：" + ex.Message, ToastKind.Error, 6000);
            return false;
        }
    }

    // ------------------------------------------------------------ 购物车

    private void ShowCart()
    {
        var window = CartDialog.Create(App,
            TargetInstance?.DisplayName ?? TargetInstance?.Name ?? "未选择实例",
            async item => await InstallOneAsync(new Entry(item.Source, item.Id, item.Slug, item.Title, "", "",
                item.IconUrl, item.Downloads, item.Kind)));
        _ = window.ShowDialog(Shell);
    }

    private static string FormatCount(long n) => n switch
    {
        <= 0 => "0",
        < 1000 => n.ToString(),
        < 1_000_000 => $"{n / 1000.0:0.#}k",
        _ => $"{n / 1_000_000.0:0.#}M",
    };
}
