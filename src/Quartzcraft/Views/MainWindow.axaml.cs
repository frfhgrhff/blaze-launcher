using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Animation;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Chrome;
using Quartzcraft.Views.Dialogs;
using Quartzcraft.Views.Pages;

namespace Quartzcraft.Views;

[SuppressMessage("Design", "CA1001", Justification = "CancellationTokenSource 在每次重建/导航时取消并释放；页面本身由导航生命周期管理。")]
public partial class MainWindow : Window
{
    private readonly AppServices _app;
    private NavKey _current = NavKey.Home;
    private bool _initialized;
    private StackPanel? _navPanel;
    private ScrollViewer? _navScroll;
    private Border? _navIndicator;
    private ContentControl? _host;
    private ContentControl? _prev;
    private DispatcherTimer? _navAnim;
    private StackPanel? _instanceRail;
    private Border? _instanceRailHost;

    public AppServices App => _app;

    public MainWindow() : this(global::Quartzcraft.App.Current.Services) { }

    public MainWindow(AppServices app)
    {
        _app = app;
        InitializeComponent();

        // 去掉系统那圈白框，整窗改成圆角卡片；拖动 / 缩放 / 最大化都由 WindowFx 接管
        WindowFx.MakeCard(this, WindowFx.CardRadius, resizable: true);

        Width = Math.Max(1100, _app.Settings.WindowWidth);
        Height = Math.Max(680, _app.Settings.WindowHeight);
        if (this.FindControl<TextBlock>("SideVersion") is { } version)
            version.Text = "v" + Ui.AppVersion;
        _navPanel = this.FindControl<StackPanel>("NavPanel");
        _navScroll = this.FindControl<ScrollViewer>("NavScroll");
        _navIndicator = this.FindControl<Border>("NavIndicator");
        _host = this.FindControl<ContentControl>("PageHost");
        _prev = this.FindControl<ContentControl>("PagePrev");
        _instanceRail = this.FindControl<StackPanel>("InstanceRail");
        _instanceRailHost = this.FindControl<Border>("InstanceRailHost");
        BuildNav();
        BuildInstanceRail();
        _app.Instances.Changed += OnInstancesChanged;
        L.LanguageChanged += OnLanguageChanged;

        // 截图 / 自检时需要有账号在场，否则右栏永远是空的，验证不了渲染
        if (Environment.GetEnvironmentVariable("QC_DEMO_ACCOUNT") == "1" && _app.Accounts.Current is null)
        {
            try { _app.Accounts.AddOffline("Steve"); } catch { }
        }

        RenderAccounts();
        _ = RenderNewsAsync();
        ApplyBackdrop();
        ApplyLayoutScale();
        WireCaptionButtons();
        WireDrop();
        _app.Launch.LaunchCrashed += OnLaunchCrashed;
        _app.Launch.RunningChanged += OnRunningChanged;
        Opened += OnOpened;
        Closing += OnClosing;

        // 调试 / 截图用：QC_PAGE=<NavKey 序号> 启动后直接进入该页面，省得脚本去点左侧图标。
        if (Environment.GetEnvironmentVariable("QC_PAGE") is { Length: > 0 } page
            && int.TryParse(page, out var navIndex))
        {
            Dispatcher.UIThread.Post(() => NavigateForSmokeTest(navIndex), DispatcherPriority.Background);
        }
    }

    /// <summary>标题栏按钮：关闭键悬停变红、图标转白；最大化键随状态换图标。</summary>
    private void WireCaptionButtons()
    {
        var close = this.FindControl<Button>("CapClose");
        var closeIcon = this.FindControl<IconShape>("CapCloseIcon");
        if (close is not null && closeIcon is not null)
        {
            close.PointerEntered += (_, _) => closeIcon.IconBrush = Brushes.White;
            close.PointerExited += (_, _) => closeIcon.IconBrush = Ui.Res("TextSecondaryBrush");
        }
        var maxIcon = this.FindControl<IconShape>("CapMaxIcon");
        if (maxIcon is not null) UpdateMaxIcon();
    }

    private void UpdateMaxIcon()
    {
        var icon = this.FindControl<IconShape>("CapMaxIcon");
        var button = this.FindControl<Button>("CapMax");
        if (icon is null) return;
        icon.IconPath = WindowFx.IsMaximized(this) ? Ico.WinRestore : Ico.WinMax;
        if (button is not null) ToolTip.SetTip(button, WindowFx.IsMaximized(this) ? "还原" : "最大化");
    }

    // ------------------------------------------------------ 拖入安装

    // Avalonia 11.3 把 DragEventArgs.Data 标成过时（推荐 DataTransfer），但拖放事件里它仍是唯一稳定入口
#pragma warning disable CS0618

    private void WireDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDropHint(false));
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        if (e.Data.Contains(DataFormats.Files))
        {
            var hint = this.FindControl<Border>("DropHint");
            var title = this.FindControl<TextBlock>("DropTitle");
            var sub = this.FindControl<TextBlock>("DropSubtitle");
            if (hint is not null && !hint.IsVisible)
            {
                var files = e.Data.GetFiles()?.Select(f => f.Name).ToList() ?? new List<string>();
                if (title is not null) title.Text = files.Count > 1 ? $"松手安装 {files.Count} 个文件" : "松手即可安装";
                if (sub is not null)
                    sub.Text = files.Count > 0
                        ? string.Join("、", files.Take(3)) + (files.Count > 3 ? " …" : "")
                        : "整合包 / 模组 / 光影 / 资源包 / 地图 / 投影 / 世界存档";
                ShowDropHint(true);
            }
        }
        e.Handled = true;
    }

    private void ShowDropHint(bool show)
    {
        var hint = this.FindControl<Border>("DropHint");
        if (hint is not null) hint.IsVisible = show;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        ShowDropHint(false);
        if (!e.Data.Contains(DataFormats.Files)) return;
        var paths = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
        if (paths is null || paths.Count == 0) return;

        // 投影文件不是「安装」，而是「打开预览」，先截下来
        var projections = paths.Where(IsProjectionFile).ToList();
        if (projections.Count > 0)
        {
            try
            {
                await OpenProjectionAsync(projections[0]);
            }
            catch (Exception ex)
            {
                Toast.Show(this, "打不开这个投影：" + ex.Message, ToastKind.Error, 6000);
            }
            paths = paths.Except(projections).ToList();
            if (paths.Count == 0) return;
        }

        try
        {
            await DropInstaller.InstallAsync(_app, this, paths);
        }
        catch (Exception ex)
        {
            Log.Error("Drop", ex.ToString());
            Toast.Show(this, "安装失败：" + ex.Message, ToastKind.Error, 6000);
        }
        finally
        {
            // finally 里抛异常会从 async void 直接冒到 SynchronizationContext，
            // 也就是整个启动器闪退——刷新失败只是界面没更新，绝不能连累进程。
            try { await RefreshCurrentPageAsync(); }
            catch (Exception ex) { Log.Warn("Drop", "拖入后刷新页面失败：" + ex.Message); }
        }
    }

    private static bool IsProjectionFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".litematic" or ".schem" or ".schematic" or ".nbt";

    /// <summary>打开投影预览页并载入指定文件（拖入与资源下载都用它）。</summary>
    public async Task OpenProjectionAsync(string path)
    {
        if (_host?.Content is not ProjectionPage)
            Navigate(NavKey.Projection);

        if (_host?.Content is ProjectionPage page)
            await page.OpenAsync(path);
    }

#pragma warning restore CS0618

    private async Task RefreshCurrentPageAsync()
    {
        await _app.Instances.ScanAsync();
        if (_host?.Content is PageBase page) await page.LoadAsync();
    }

    /// <summary>游戏进程启动 / 退出时刷新当前页，让「启动」按钮变成「结束游戏」。</summary>
    private void OnRunningChanged(Models.McInstance? instance)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try { await RefreshCurrentPageAsync(); } catch { }
            UpdateMaxIcon();
        });
    }

    /// <summary>游戏启动后很快崩掉：把输出翻译成结论弹窗，而不是让用户只看 toast。</summary>
    private void OnLaunchCrashed(Models.McInstance instance, LaunchDiagnosis diagnosis, IReadOnlyList<string> output)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try { await CrashDialog.ShowAsync(this, instance, diagnosis, output); }
            catch (Exception ex) { Log.Warn("Launch", "显示崩溃说明失败：" + ex.Message); }
        });
    }

    public void NavigateForSmokeTest(int index) =>
        Navigate((NavKey)Math.Clamp(index, 0, Enum.GetValues<NavKey>().Length - 1));

    // ------------------------------------------------------ 启动流程

    private CancellationTokenSource? _launchCts;
    private bool _launching;
    /// <summary>管理员模式重启后的「自动续启」只允许消费一次。</summary>
    private static bool _elevatedResumeDone;

    /// <summary>启动实例：显示浮层、调用 LaunchService、关闭浮层。</summary>
    public async Task LaunchAsync(Models.McInstance instance, LaunchOptions options)
    {
        if (global::Quartzcraft.App.ShuttingDown) return;   // 正在关窗，不再接受新的启动
        if (_launching)
        {
            Toast.Show(this, "已有一次启动正在进行", ToastKind.Info);
            return;
        }
        if (_app.Launch.IsRunningInstance(instance))
        {
            Toast.Show(this, "这个实例已经在运行了", ToastKind.Info);
            return;
        }
        if (_app.Launch.IsRunning)
        {
            Toast.Show(this, "已经有一个游戏在运行，先结束它再启动新的", ToastKind.Warning, 5000);
            return;
        }
        _launching = true;
        // 上一次启动的 CTS 要先释放：LaunchService 会挂链式 token（linked source），
        // 旧的源不释放，那些注册就一直把 CTS 和它的回调对象留在内存里。
        _launchCts?.Cancel();
        _launchCts?.Dispose();
        var launchCts = _launchCts = new CancellationTokenSource();

        var overlay = this.FindControl<Border>("LaunchOverlay");
        var status = this.FindControl<TextBlock>("OverlayStatus");
        var title = this.FindControl<TextBlock>("OverlayTitle");
        var bar = this.FindControl<ProgressBar>("OverlayBar");
        var cancel = this.FindControl<Button>("OverlayCancel");
        if (overlay is not null) overlay.IsVisible = true;
        if (title is not null) title.Text = $"正在启动 {instance.DisplayName ?? instance.Name}";
        if (bar is not null) bar.IsIndeterminate = true;
        if (cancel is not null)
        {
            cancel.IsEnabled = true;   // 上一次点过取消会置灰，这次重新可用
            cancel.Click -= OnCancelLaunch;
            cancel.Click += OnCancelLaunch;
        }

        void OnStatus(string text)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (status is not null) status.Text = text;
            });
        }

        _app.Launch.StatusChanged += OnStatus;
        LaunchService.LaunchResult result;
        try
        {
            result = await Task.Run(() => _app.Launch.LaunchAsync(instance, options, launchCts.Token), launchCts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new LaunchService.LaunchResult { Success = false, Error = "已取消启动" };
        }
        catch (Exception ex)
        {
            result = new LaunchService.LaunchResult { Success = false, Error = ex.Message };
        }
        finally
        {
            _app.Launch.StatusChanged -= OnStatus;
            _launching = false;
            if (overlay is not null) overlay.IsVisible = false;
        }

        if (result.Success)
        {
            Toast.Show(this, $"已启动 {instance.DisplayName ?? instance.Name}", ToastKind.Success);
            if (result.Warnings.Count > 0)
            {
                Log.Warn("Launch", string.Join("；", result.Warnings));
                Toast.Show(this, result.Warnings[^1], ToastKind.Warning, 9000);
            }
            if (_app.Settings.ShowGameConsole && _host?.Content is InstancesPage ip)
                ip.RefreshConsole();
        }
        else
        {
            Log.Error("Launch", result.Error ?? "启动失败");
            if (result.Error is "已取消" or "已取消启动" or "启动器正在关闭，已取消启动")
            {
                // 取消是用户的主动选择，不该再弹一个红色错误
                Toast.Show(this, "已取消启动", ToastKind.Info);
            }
            else if (result.PermissionBlocked)
            {
                // 权限被拦时给用户两条路：提权重启（一次 UAC 确认），或看环境详情
                var retry = await Views.Dialogs.ConfirmDialog.ShowAsync(this, "权限不足",
                    "游戏目录写入被系统拦截，自动修复也没能解决。\n\n" +
                    "用「管理员身份」重新运行启动器通常可以解决（会弹出 UAC 确认框）。\n" +
                    "确认后启动器会重启并自动继续启动这个实例。",
                    "以管理员身份重启");
                if (retry)
                {
                    RestartElevated(instance);
                    return;
                }
                await CrashDialog.ShowEnvironmentAsync(this, instance, result.Error ?? "目录不可写");
            }
            else
            {
                Toast.Show(this, result.Error ?? "启动失败", ToastKind.Error, 6000);
            }
        }
    }

    private void OnCancelLaunch(object? sender, RoutedEventArgs e)
    {
        // 点了就要有反应：浮层立刻收起、状态改成「正在取消」，
        // 后台流程会在下一个检查点（开进程前一定检查）放弃启动。
        var overlay = this.FindControl<Border>("LaunchOverlay");
        var status = this.FindControl<TextBlock>("OverlayStatus");
        var cancel = this.FindControl<Button>("OverlayCancel");
        if (status is not null) status.Text = "正在取消启动…";
        if (cancel is not null) cancel.IsEnabled = false;
        if (overlay is not null) overlay.IsVisible = false;
        var had = _launchCts is not null && !_launchCts.IsCancellationRequested;
        try { _launchCts?.Cancel(); } catch { }
        if (had) Toast.Show(this, "正在取消启动…", ToastKind.Info);
    }

    /// <summary>
    /// 以管理员身份重启启动器。
    ///
    /// 场景：游戏目录里的配置文件属于 Administrators 组（别的启动器以管理员创建的），
    /// 普通权限的启动器和它拉起的 java 都写不进去；接管所有权（takeown）在没有提权时也会失败。
    /// 唯一可靠的自愈就是提权一次。用户在 UAC 弹窗点「是」后，新进程继承管理员令牌，
    /// 再把启动意图带过去自动继续启动。
    /// </summary>
    public static void RestartElevated(Models.McInstance? instance)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",          // 触发 UAC
        };
        psi.ArgumentList.Add("--elevated-launch");
        if (instance is not null)
        {
            psi.ArgumentList.Add("--instance");
            psi.ArgumentList.Add(instance.Name);
            psi.ArgumentList.Add("--gamedir");
            psi.ArgumentList.Add(instance.GameDir);
        }
        try
        {
            System.Diagnostics.Process.Start(psi);
            // 提权成功，当前实例退出把界面让给新进程
            Avalonia.Threading.Dispatcher.UIThread.Post(() => (Application.Current as App)?.ShutdownApp());
        }
        catch (Exception ex)
        {
            Log.Warn("Launch", $"提权重启未完成（用户可能取消了 UAC）：{ex.Message}");
        }
    }

    /// <summary>一个按钮两种状态：没跑就启动，跑着就结束。</summary>
    public async Task ToggleGameAsync(Models.McInstance instance)
    {
        if (!_app.Launch.IsRunningInstance(instance))
        {
            await LaunchAsync(instance, new LaunchOptions());
            return;
        }
        var name = instance.DisplayName ?? instance.Name;
        var ok = await ConfirmDialog.ShowAsync(this, "结束游戏",
            $"要结束「{name}」吗？游戏里没保存的进度会丢失，建议先回游戏里正常退出。", "结束游戏", danger: true);
        if (!ok) return;
        _app.Launch.StopGame();
        Toast.Show(this, $"已结束 {name}", ToastKind.Info);
    }

    private sealed record NavItem(NavKey Key, string Title, string Icon, bool Action = false);

    private static readonly NavItem[] NavItems =
    {
        new(NavKey.Home, "首页", Ico.Home),
        new(NavKey.Instances, "实例库", Ico.Library),
        new(NavKey.InstallVersion, "安装版本", Ico.Install),
        new(NavKey.Download, "资源下载", Ico.Download),
        new(NavKey.Tasks, "下载任务", Ico.TaskList),
        new(NavKey.Skin, "皮肤", Ico.Shirt),
        new(NavKey.Server, "服务器", Ico.Server),
        new(NavKey.Link, "联机", Ico.Link),
        new(NavKey.Bedrock, "基岩版", Ico.Cube),
        new(NavKey.NetEase, "网易服务器", Ico.Server),
        new(NavKey.More, "更多功能", Ico.More),
    };

    /// <summary>
    /// 「更多功能」聚合页里的条目（不占左栏，从 More 页进入）。
    /// 把低频但重要的模块收进来，左栏才不至于被十几个图标塞满。
    /// </summary>
    public static readonly (NavKey Key, string Title, string Icon, string Desc)[] MoreItems =
    {
        (NavKey.SeedMap, "种子地图", Ico.SeedMap, "按种子预览地形与生物群系，和游戏里生成的一致"),
        (NavKey.ChunkEditor, "区块编辑", Ico.Layers, "查看 / 删除 / 导出区块，MCA Selector 那套用法"),
        (NavKey.Projection, "投影预览", Ico.Projector, "3D 预览 .schem / .litematic，可导出"),
        (NavKey.Bot, "假人 BOT", Ico.Bot, "拉起离线假人进服挂机、测插件"),
        (NavKey.Editor, "文件编辑器", Ico.Edit, "VS Code 式编辑 + 语法高亮 + 编译打包"),
        (NavKey.Assistant, "Breeze 助手", Ico.Sparkle, "用中文对话执行装机、装模组、查崩溃等动作"),
    };

    /// <summary>当前模式（Java / 基岩）下这一项是否显示。两套模式相互独立，Java 专属模块在基岩模式下直接隐藏。</summary>
    private bool VisibleInEdition(NavKey key)
    {
        var bedrock = BedrockService.IsBedrockEdition(_app.Settings.Edition);
        if (bedrock)
            return key is not (NavKey.Instances or NavKey.InstallVersion or NavKey.SeedMap
                or NavKey.ChunkEditor or NavKey.Projection or NavKey.Bot
                or NavKey.Link or NavKey.Server);
        return key != NavKey.Bedrock;
    }

    /// <summary>切换 Java / 基岩模式后由设置页调用：重建导航并跳到对应的首页。</summary>
    public void ApplyEditionChange()
    {
        BuildNav();
        BuildInstanceRail();
        var target = BedrockService.IsBedrockEdition(_app.Settings.Edition) ? NavKey.Bedrock : NavKey.Home;
        Navigate(target, force: true);
    }

    /// <summary>导航标题的多语种键。BuildNav 每次重建都会走这里，切换语言即时生效。</summary>
    /// <summary>
    /// 导航项的本地化标题键。
    ///
    /// 注意：这里的每个 NavKey 都必须有对应分支，否则会落到 `_ =>` 的兜底值。
    /// 之前漏了 FileEditor / Bedrock / NetEase / Assistant 四项，
    /// 它们的 ToolTip 全部显示成「首页」——用户以为悬停提示坏了。
    /// 新增导航项时记得同步这里和语言包。
    /// </summary>
    private static string NavTitleKey(NavKey key) => key switch
    {
        NavKey.Home => "nav.home",
        NavKey.Instances => "nav.instances",
        NavKey.InstallVersion => "nav.install_version",
        NavKey.Download => "nav.download",
        NavKey.SeedMap => "nav.seed_map",
        NavKey.ChunkEditor => "nav.chunk_editor",
        NavKey.Projection => "nav.projection",
        NavKey.Tasks => "nav.tasks",
        NavKey.Skin => "nav.skin",
        NavKey.Server => "nav.server",
        NavKey.Link => "nav.link",
        NavKey.Bot => "nav.bot",
        NavKey.Editor => "nav.file_editor",
        NavKey.Bedrock => "nav.bedrock",
        NavKey.NetEase => "nav.netease",
        NavKey.Assistant => "nav.assistant",
        NavKey.More => "nav.more",
        NavKey.Settings => "nav.settings",
        _ => "nav.home",
    };

    private void BuildNav()
    {
        if (_navPanel is null) return;
        _navPanel.Children.Clear();
        foreach (var item in NavItems.Where(i => VisibleInEdition(i.Key)))
            _navPanel.Children.Add(CreateNavButton(item));
        UpdateNavSelection();

        // 布局完成后才知道按钮的实际高度，这里再校准一次指示器位置
        Dispatcher.UIThread.Post(() => MoveIndicator(false), DispatcherPriority.Loaded);
    }

    private void OnInstancesChanged() =>
        Dispatcher.UIThread.Post(BuildInstanceRail, DispatcherPriority.Background);

    private void OnLanguageChanged(string code) =>
        Dispatcher.UIThread.Post(BuildNav, DispatcherPriority.Background);

    /// <summary>
    /// 左栏实例列表：每个已安装实例一枚方块图标（原版草方块 / 快照命令方块 / 远古圆石），
    /// 点一下进实例库并直接打开它。超过 9 个靠 ScrollViewer 滚动，不挤掉下面的导航。
    /// </summary>
    private void BuildInstanceRail()
    {
        if (_instanceRail is null) return;
        _instanceRail.Children.Clear();

        var list = _app.Instances.Instances;
        if (_instanceRailHost is not null)
            _instanceRailHost.IsVisible = list.Count > 0 && !BedrockService.IsBedrockEdition(_app.Settings.Edition);

        foreach (var instance in list)
        {
            // 用统一的 InstanceIcon：方块 + 加载器角标。
            // 之前这里只画方块图标，装了 Fabric 的实例看起来和纯原版一样，
            // 而实例库总览卡片却带加载器徽标，两处不一致。
            var icon = new Views.Controls.InstanceIcon(
                26, instance.VersionId, instance.Type, instance.Loaders);
            var button = new Button
            {
                Width = 42,
                Height = 42,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = icon,
            };
            button.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            ToolTip.SetTip(button,
                $"{instance.DisplayName ?? instance.Name}\n{instance.VersionId} · {instance.LoaderText}");
            var target = instance;
            button.Click += (_, _) => Navigate(NavKey.Instances, target);
            _instanceRail.Children.Add(button);
        }
    }

    private Button CreateNavButton(NavItem item)
    {
        var icon = Ui.Icon(item.Icon, 18, "TextSecondaryBrush");
        var button = new Button
        {
            Content = icon,
            Tag = item.Key,
            Classes = { "rail" },
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, L.T(NavTitleKey(item.Key)));
        button.Click += (_, _) =>
        {
            if (item.Action)
            {
                OnAddGame(button, new RoutedEventArgs());
                return;
            }
            Navigate(item.Key);
        };
        return button;
    }

    private void UpdateNavSelection()
    {
        if (_navPanel is null) return;
        foreach (var button in _navPanel.Children.OfType<Button>())
        {
            if (button.Tag is not NavKey key) continue;
            var item = NavItems.FirstOrDefault(n => n.Key == key);
            var selected = item is not { Action: true } && key == _current;
            if (button.Content is IconShape icon)
                icon.IconBrush = selected ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush");
        }

        // 「设置」现在固定在底部、不在导航列表里，单独给它上浮色。
        if (this.FindControl<Button>("SettingsBtn") is { Content: IconShape settingsIcon })
            settingsIcon.IconBrush = _current == NavKey.Settings
                ? Ui.Res("AccentBrush")
                : Ui.Res("TextSecondaryBrush");

        MoveIndicator();
    }

    /// <summary>选中圆圈直径，与 XAML 里的 NavIndicator 尺寸保持一致。</summary>
    private const double IndicatorSize = 34.0;

    /// <summary>选中指示器：O → 竖胶囊 → O 的位移动画。</summary>
    private void MoveIndicator(bool animate = true)
    {
        if (_navIndicator is null || _navPanel is null) return;
        var visibleNav = NavItems.Where(n => VisibleInEdition(n.Key)).ToArray();
        var index = Array.FindIndex(visibleNav, n => n.Key == _current);
        if (index < 0)
        {
            _navIndicator.Opacity = 0;
            return;
        }
        _navIndicator.Opacity = 1;

        // 用「按 Tag 找按钮」而不是「按下标去取」：
        // visibleNav 的下标和 _navPanel.Children 的下标曾是两套编号，
        // 只要有一个非页面项混进 NavPanel 两套就错开，圆圈会套到上一格。
        // 现在按 NavKey 精确定位，列表里有什么都不会错位。
        //
        // 参照系用 NavPanel 而不是 NavHost：指示器和按钮现在同在 ScrollViewer 的内容里，
        // 用同为内容子级的 NavPanel 做参考，滚动时两者一起移动，不会脱节。
        var target = 0.0;
        var button = _navPanel.Children.OfType<Button>().FirstOrDefault(b => b.Tag is NavKey k && k == _current);
        if (button is not null)
        {
            if (button.TranslatePoint(new Avalonia.Point(0, 0), _navPanel) is { } p)
                target = p.Y + (button.Bounds.Height - IndicatorSize) / 2;
            else
                target = button.Bounds.Y + (button.Bounds.Height - IndicatorSize) / 2;
        }

        // 选中项自动滚入可视区：导航项比窗口高时，点到底部页面要能看见选中状态
        if (button is not null && _navScroll is not null && _navPanel.Bounds.Height > 0)
        {
            var itemTop = button.Bounds.Y;
            var itemBottom = itemTop + button.Bounds.Height;
            var viewTop = _navScroll.Offset.Y;
            var viewBottom = viewTop + _navScroll.Viewport.Height;
            if (itemTop < viewTop)
                _navScroll.Offset = _navScroll.Offset.WithY(itemTop);
            else if (itemBottom > viewBottom)
                _navScroll.Offset = _navScroll.Offset.WithY(itemBottom - _navScroll.Viewport.Height);
        }
        var start = _navIndicator.Margin.Top;

        _navAnim?.Stop();
        if (!animate || !Anim.Enabled || Math.Abs(start - target) < 0.5)
        {
            _navIndicator.Margin = new Thickness(0, target, 0, 0);
            _navIndicator.Height = IndicatorSize;
            _navIndicator.CornerRadius = new CornerRadius(IndicatorSize / 2);
            if (_navIndicator.RenderTransform is ScaleTransform st) { st.ScaleX = 1; st.ScaleY = 1; }
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        var elapsed = 0.0;
        const double duration = 280;
        timer.Tick += (_, _) =>
        {
            elapsed += 16;
            var t = Math.Clamp(elapsed / duration, 0, 1);
            var ease = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
            // 中途把高度拉开一点（像手指顺着轨道滑过去），宽度不变。
            // 以前用 ScaleTransform 同时压 X、拉 Y，圆角会被非等比缩放成椭圆——那才是「歪」的根源。
            var stretch = Math.Sin(Math.PI * t) * 9;
            var height = IndicatorSize + stretch;
            _navIndicator.Height = height;
            _navIndicator.CornerRadius = new CornerRadius(height / 2);
            _navIndicator.Margin = new Thickness(0,
                start + (target - start) * ease + (IndicatorSize - height) / 2, 0, 0);
            if (_navIndicator.RenderTransform is ScaleTransform scale)
            {
                scale.ScaleX = 1;
                scale.ScaleY = 1;
            }
            if (t >= 1)
            {
                timer.Stop();
                _navAnim = null;
                _navIndicator.Margin = new Thickness(0, target, 0, 0);
                _navIndicator.Height = IndicatorSize;
                _navIndicator.CornerRadius = new CornerRadius(IndicatorSize / 2);
                if (_navIndicator.RenderTransform is ScaleTransform s2) { s2.ScaleX = 1; s2.ScaleY = 1; }
            }
        };
        _navAnim = timer;
        timer.Start();
    }

    public void Navigate(NavKey key)
    {
        Navigate(key, force: false);
    }

    public void Navigate(NavKey key, bool force)
    {
        if (_host is null) return;
        // InstallVersion 现在是真正的页面（安装/导入的分流页），不再提前返回
        if (!force && key == _current && _host.Content is not null) return;

        var previous = _host.Content as Control;
        // 页面离开时一定要通知到：好几个页面（下载 / 联机 / 服务器 / 任务）在里面跑
        // 计时器和 RCON 心跳，不调用 OnNavigatedAway 就会一直跑下去，页面也回收不掉。
        (previous as PageBase)?.OnNavigatedAway();
        _current = key;
        // 记住停留的页面：自动更新重启后能回到这里，而不是丢回首页
        if (_app.Settings.LastPage != key.ToString())
        {
            _app.Settings.LastPage = key.ToString();
            _app.Settings.Save();
        }
        UpdateNavSelection();

        PageBase page = key switch
        {
            NavKey.Instances => new InstancesPage(_app, this),
            NavKey.InstallVersion => new InstallVersionPage(_app, this),
            NavKey.Download => new DownloadPage(_app, this),
            NavKey.SeedMap => new SeedMapPage(_app, this),
            NavKey.ChunkEditor => new ChunkEditorPage(_app, this),
            NavKey.Projection => new ProjectionPage(_app, this),
            NavKey.Tasks => new TasksPage(_app, this),
            NavKey.Skin => new SkinPage(_app, this),
            NavKey.Server => new ServerPage(_app, this),
            NavKey.Link => new LinkPage(_app, this),
            NavKey.Bot => new BotPage(_app, this),
            NavKey.Editor => new FileEditorPage(_app, this),
            NavKey.Bedrock => new BedrockPage(_app, this),
            NavKey.NetEase => new NetEasePage(_app, this),
            NavKey.Assistant => new AssistantPage(_app, this),
            NavKey.More => new MorePage(_app, this),
            NavKey.Settings => new SettingsPage(_app, this),
            _ => new HomePage(_app, this),
        };
        _host.Content = page;
        CrossFade(page, previous);
        _ = page.LoadAsync();
    }

    /// <summary>主题 / 强调色 / 面板透明度变化后强制重建当前页，避免代码里快照的画笔颜色不更新。</summary>
    public void ReloadCurrentPage()
    {
        if (_host is null) return;
        var key = _current;
        (_host.Content as PageBase)?.OnNavigatedAway();
        _host.Content = null;
        if (_prev is not null) { _prev.Content = null; _prev.Opacity = 0; }
        Navigate(key, force: true);
    }

    /// <summary>
    /// 页面切换的交叉淡变。
    ///
    /// 之前是直接把 Content 换掉再做淡入，中间那一帧页面是空的，透出窗口背景，
    /// 看起来就是"原标签闪一下"。现在把旧页留在下层淡出、新页在上层淡入，
    /// 任何一帧都有内容可看，闪烁就没了。
    /// </summary>
    private void CrossFade(Control incoming, Control? outgoing)
    {
        var lower = _prev;
        if (lower is null)
        {
            if (outgoing is not null) incoming.Opacity = 1;
            return;
        }

        if (!Anim.Enabled)
        {
            lower.Content = null;
            incoming.Opacity = 1;
            incoming.RenderTransform = null;
            return;
        }

        if (outgoing is not null)
        {
            lower.Content = outgoing;
            lower.Opacity = 1;
            lower.RenderTransform = null;
        }

        // 新页从右侧轻轻滑入；旧页向左退一点再淡出，方向感比单纯淡变清楚得多
        incoming.Opacity = 0;
        incoming.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(22px)");
        incoming.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(240),
                Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            incoming.Opacity = 1;
            incoming.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(0px)");
        }, DispatcherPriority.Loaded);

        if (outgoing is not null)
        {
            lower.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(240),
                    Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
                },
            };
            Dispatcher.UIThread.Post(() =>
            {
                lower.Opacity = 0;
                lower.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateX(-14px)");
            }, DispatcherPriority.Loaded);
            _ = Task.Delay(300).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(lower.Content, outgoing))
                {
                    lower.Content = null;
                    lower.Opacity = 0;
                    lower.RenderTransform = null;
                }
            }));
        }
    }

    public void Navigate(NavKey key, object? parameter)
    {
        Navigate(key);
        if (_host?.Content is InstancesPage page && parameter is Models.McInstance instance)
            _ = page.OpenInstanceAsync(instance);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_initialized) return;
        _initialized = true;

        // 上次是在最大化状态下关的话，记录下来的可能接近全屏，这里按当前屏可用区域收一下，
        // 避免换了分辨率更小的屏幕后窗口整个跑到屏幕外。
        if (Screens.Primary is { } screen)
        {
            var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
            var maxWidth = screen.WorkingArea.Width / scale - 60;
            var maxHeight = screen.WorkingArea.Height / scale - 60;
            if (maxWidth > 900 && Width > maxWidth) Width = maxWidth;
            if (maxHeight > 600 && Height > maxHeight) Height = maxHeight;
        }

        // 恢复上次停留的页面（自动更新重启后回到原处）
        var startPage = NavKey.Home;
        if (!string.IsNullOrWhiteSpace(_app.Settings.LastPage)
            && Enum.TryParse<NavKey>(_app.Settings.LastPage, out var restored)
            )
        {
            startPage = restored;
        }
        Navigate(startPage);

        // 启动时的后台任务分成两条独立的线，互不阻塞：
        //   · 环境探测（Java / 实例扫描）—— 首页要用，但慢一点没关系
        //   · 检查更新 —— 纯网络请求，不该排在环境探测后面等着
        // 之前两者被串在同一个 Task.Run 里，更新检查必须等扫描跑完才开始，
        // 网络慢时用户可能进首页十几秒才看到更新提示。
        _ = Task.Run(async () =>
        {
            try
            {
                await _app.Java.DiscoverAsync();
                await _app.Instances.ScanAsync();
            }
            catch (Exception ex) { Log.Warn("Startup", ex.Message); }
        });

        if (_app.Settings.NotifyUpdate)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var update = await Quartzcraft.Services.UpdateChecker.CheckAsync();
                    if (update is not { HasUpdate: true }) return;
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Toast.Show(this, $"发现新版本 {update.LatestTag}，可在「设置 → 检查更新」一键更新",
                            ToastKind.Info, 5000);
                    });
                }
                catch (Exception ex) { Log.Debug("Update", ex.Message); }
            });
        }

        // 提权重启后自动继续启动用户点过的实例（只做一次）
        var cargs = Environment.GetCommandLineArgs();
        var elevatedIdx = Array.IndexOf(cargs, "--elevated-launch");
        if (elevatedIdx >= 0 && !_elevatedResumeDone)
        {
            var instIdx = Array.IndexOf(cargs, "--instance");
            var dirIdx = Array.IndexOf(cargs, "--gamedir");
            if (instIdx >= 0 && instIdx + 1 < cargs.Length)
            {
                _elevatedResumeDone = true;   // 只续一次，避免任何重新触发都再拉一个游戏
                var name = cargs[instIdx + 1];
                var gameDir = dirIdx >= 0 && dirIdx + 1 < cargs.Length ? cargs[dirIdx + 1] : null;
                Log.Info("Launch", $"管理员模式重启完成，自动继续启动 {name}");
                _ = Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await Task.Delay(1500);   // 等实例扫描完成
                    // 已经在跑、或者窗口正在关闭，就别再拉一个
                    if (global::Quartzcraft.App.ShuttingDown || _app.Launch.IsRunning) return;
                    var target = _app.Instances.Instances.FirstOrDefault(i =>
                        i.Name == name && (gameDir is null || i.GameDir == gameDir));
                    if (target is not null)
                        await LaunchAsync(target, new LaunchOptions());
                    else
                        Toast.Show(this, $"没找到实例 {name}，请手动启动", ToastKind.Warning, 6000);
                });
            }
        }

        // 调试入口：只有设置 QC_DEV=1 时才响应，正式用户的 exe 不会因为误敲参数而进入截图/测试模式。
        var args = Environment.GetCommandLineArgs();
        if (args.Any(a => a is "--help" or "-h" or "/?"))
            _ = Views.Dialogs.HelpDialog.ShowAsync(this);
        if (Environment.GetEnvironmentVariable("QC_DEV") == "1")
        {

            // 开发用：--theme light 可以在截图/自检时强制切到浅色主题，
            // 方便验证浅色模式下的对比度与控件配色（否则只能手动去设置里点）。
            var themeIndex = Array.IndexOf(args, "--theme");
            if (themeIndex >= 0 && themeIndex + 1 < args.Length)
            {
                var want = args[themeIndex + 1].ToLowerInvariant();
                if (want is "light" or "dark")
                {
                    _app.Settings.Theme = want;
                    _app.Theme.Apply();
                }
            }
            var shotIndex = Array.IndexOf(args, "--shots");
            if (shotIndex >= 0 && shotIndex + 1 < args.Length)
                _ = CapturePagesAsync(args[shotIndex + 1]);
            var imeIndex = Array.IndexOf(args, "--ime-selftest");
            if (imeIndex >= 0 && imeIndex + 1 < args.Length)
                _ = ImeSupport.RunSelfTestAsync(args[imeIndex + 1]);
            var dialogIndex = Array.IndexOf(args, "--dialogs");
            if (dialogIndex >= 0 && dialogIndex + 1 < args.Length)
                _ = CaptureDialogsAsync(args[dialogIndex + 1]);
            var selfIndex = Array.IndexOf(args, "--selftest");
            if (selfIndex >= 0 && selfIndex + 1 < args.Length)
                _ = RunSelfTestAsync(args[selfIndex + 1]);
            var projIndex = Array.IndexOf(args, "--projtest");
            if (projIndex >= 0 && projIndex + 1 < args.Length)
                _ = RunProjectionTestAsync(args[projIndex + 1]);
            var serverIndex = Array.IndexOf(args, "--servertest");
            if (serverIndex >= 0 && serverIndex + 1 < args.Length)
                _ = RunServerTestAsync(args[serverIndex + 1]);
            var linkIndex = Array.IndexOf(args, "--linktest");
            if (linkIndex >= 0 && linkIndex + 1 < args.Length)
                _ = RunLinkTestAsync(args[linkIndex + 1]);
            var launchIndex = Array.IndexOf(args, "--launchtest");
            if (launchIndex >= 0 && launchIndex + 1 < args.Length)
                _ = RunLaunchTestAsync(args[launchIndex + 1],
                    launchIndex + 2 < args.Length ? args[launchIndex + 2] : "vanilla");
            var importIndex = Array.IndexOf(args, "--importtest");
            if (importIndex >= 0 && importIndex + 2 < args.Length)
                _ = RunImportTestAsync(args[importIndex + 1], args[importIndex + 2],
                    importIndex + 3 < args.Length ? args[importIndex + 3] : null);
            var shareIndex = Array.IndexOf(args, "--sharetest");
            if (shareIndex >= 0 && shareIndex + 1 < args.Length)
                _ = RunShareTestAsync(args[shareIndex + 1]);
            StartLiveShotWatcher();
        }
    }

    /// <summary>
    /// 开发用：QC_SHOT_WATCH=<目录> 时，往该目录放一个名为 req 的空文件，
    /// 启动器就把当前所有可见窗口用 RenderTargetBitmap 渲染成 PNG 存进去。
    /// 远程桌面断开（DWM 不再合成）时，截图工具拿到的永远是旧帧，只有进程内渲染才看得到真实界面。
    /// </summary>
    private void StartLiveShotWatcher()
    {
        var dir = Environment.GetEnvironmentVariable("QC_SHOT_WATCH");
        if (string.IsNullOrWhiteSpace(dir)) return;
        try { Directory.CreateDirectory(dir); } catch { return; }
        var req = Path.Combine(dir, "req");
        var n = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (!File.Exists(req)) return;
                File.Delete(req);
                var windows = (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows
                              ?? new List<Window>();
                foreach (var w in windows)
                {
                    if (!w.IsVisible) continue;
                    try
                    {
                        var size = new PixelSize(Math.Max(1, (int)w.Bounds.Width), Math.Max(1, (int)w.Bounds.Height));
                        using var bmp = new RenderTargetBitmap(size, new Vector(96, 96));
                        bmp.Render(w);
                        var title = new string((w.Title ?? "win").Where(ch => char.IsLetterOrDigit(ch)).ToArray());
                        if (title.Length > 20) title = title[..20];
                        bmp.Save(Path.Combine(dir, $"live-{n++:00}-{title}.png"));
                    }
                    catch (Exception ex) { Log.Warn("Shots", "实时截图失败：" + ex.Message); }
                }
            }
            catch { }
        };
        timer.Start();
        Log.Info("Shots", "实时截图已启用：" + dir);
    }

    /// <summary>开发用：真装一个版本并真拉起游戏进程。</summary>
    public async Task RunLaunchTestAsync(string dir, string loaderType = "vanilla")    {
        try
        {
            await new SelfTest(_app, dir).RunLaunchTestAsync("1.21.1", loaderType);
        }
        catch (Exception ex)
        {
            Log.Error("SelfTest", "启动测试中断", ex);
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "游戏启动测试报告.txt"), "测试中断：" + ex);
            }
            catch { }
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// 开发用：真跑一遍「导入版本」，把导入前后的目录状况写成报告。
    /// 用来验证「共享（引用原位置）」到底有没有偷偷复制文件。
    /// </summary>
    public async Task RunImportTestAsync(string versionDir, string mode, string? targetGameDir)
    {
        var report = new System.Text.StringBuilder();
        try
        {
            void Line(string s) { report.AppendLine(s); Log.Info("ImportTest", s); }
            Line($"源：{versionDir}");
            Line($"模式：{mode}");

            var before = SnapshotDir(versionDir);
            Line($"导入前：{before.Count} 个文件，{before.Bytes} 字节");

            McInstance? inst = mode == "ref"
                ? await _app.Instances.RegisterExternalAsync(versionDir)
                : await _app.Instances.ImportCopyAsync(versionDir, targetGameDir!, s => Line("  " + s));

            await Task.Delay(800);
            var after = SnapshotDir(versionDir);
            Line($"导入后：{after.Count} 个文件，{after.Bytes} 字节");
            Line($"实例：{(inst is null ? "null" : inst.Name)} / IsExternal={inst?.IsExternal} / Dir={inst?.Dir} / GameDir={inst?.GameDir}");
            Line("GameDirs：" + string.Join(" | ", _app.Settings.GameDirs));
            Line("ExternalVersions：" + string.Join(" | ", _app.Settings.ExternalVersions));

            // 找出所有「同名版本目录」，标出哪些在源目录内、哪些是别处的副本
            var name = Path.GetFileName(versionDir.TrimEnd(Path.DirectorySeparatorChar));
            var candidates = new List<string>();
            foreach (var d in _app.Settings.GameDirs.Concat(new[] { Paths.DataDir }))
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var sub in Directory.EnumerateDirectories(Path.Combine(d, "versions"), name, SearchOption.TopDirectoryOnly))
                        candidates.Add(sub);
                }
                catch { }
            }
            foreach (var sub in candidates)
            {
                var same = Path.GetFullPath(sub).Equals(Path.GetFullPath(versionDir), StringComparison.OrdinalIgnoreCase);
                Line($"发现版本目录：{sub}（{(same ? "就是源目录" : "★ 别处的副本")}）");
            }
            if (candidates.Count == 0) Line("没有在游戏目录 / 数据目录里发现同名版本目录");
            Line($"源目录内容是否被改动：{(!before.Equals(after) ? "是 ★" : "否")}");
        }
        catch (Exception ex)
        {
            report.AppendLine("导入测试中断：" + ex);
            Log.Error("ImportTest", "导入测试中断", ex);
        }
        finally
        {
            try
            {
                var dir = Path.Combine(Paths.LogsDir);
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "importtest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                File.WriteAllText(file, report.ToString());
                Log.Info("ImportTest", "报告：" + file);
            }
            catch { }
            Close();
        }
    }

    /// <summary>
    /// 开发用：真跑一遍共享模式，验证「共享就是原目录」。
    /// 判定点：①实际运行的 GameDir/工作目录必须等于原目录，不能被换到数据目录的 runs；
    /// ②启动后原目录里必须出现游戏进程写下的日志（证明游戏真的在原目录写文件）；
    /// ③数据目录不能多出同名运行区副本。
    /// 需要真实拉起游戏，跑完自动结束进程。
    /// </summary>
    public async Task RunShareTestAsync(string instanceName)
    {
        var report = new System.Text.StringBuilder();
        var pass = true;
        try
        {
            void Line(string s) { report.AppendLine(s); Log.Info("ShareTest", s); }
            await _app.Instances.ScanAsync();
            var inst = _app.Instances.Instances.FirstOrDefault(i => i.Name == instanceName)
                       ?? _app.Instances.Instances.FirstOrDefault(i => (i.DisplayName ?? "") == instanceName);
            if (inst is null) throw new InvalidOperationException("找不到实例：" + instanceName);

            Line($"实例：{inst.Name}（共享/外部={inst.IsExternal}）");
            Line($"原目录 GameDir：{inst.GameDir}");
            Line($"原目录工作目录 ContentRoot：{inst.ContentRoot}");

            // 先自证「启动器进程本身能不能写原目录」：这一步失败的话，后面的 FAIL 不是代码路径问题，
            // 而是这台机器把本进程的写入拦掉了（例如目录被打了低完整性标签、安全软件限制），报告里要区分清楚。
            string who = "?";
            if (OperatingSystem.IsWindows())
            {
                try { who = System.Security.Principal.WindowsIdentity.GetCurrent().Name; } catch { }
            }
            Line($"进程身份：{who}");
            var selfProbe = Path.Combine(inst.ContentRoot, ".qc_share_probe");
            try
            {
                File.WriteAllText(selfProbe, "1");
                try { File.Delete(selfProbe); } catch { }
                Line("PASS：启动器进程可以直接写原目录");
            }
            catch (Exception ex)
            {
                Line($"★ 启动器进程写原目录被拒：{ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
                Line("  → 本机把启动器进程限制成了低完整性/受限令牌（常见于程序目录被打低完整性标签），不是共享模式的代码问题");
            }

            var runsRoot = Path.Combine(Paths.DataDir, "runs");
            var runsBefore = Directory.Exists(runsRoot)
                ? Directory.GetDirectories(runsRoot).Select(Path.GetFileName).ToList()
                : new();
            Line("启动前数据目录 runs：" + (runsBefore.Count == 0 ? "（空）" : string.Join(" | ", runsBefore)));

            var logFile = Path.Combine(inst.ContentRoot, "logs", "latest.log");
            var logBefore = File.Exists(logFile) ? File.GetLastWriteTime(logFile) : (DateTime?)null;
            Line($"启动前原目录 latest.log：{(logBefore is null ? "不存在" : logBefore.Value.ToString("HH:mm:ss.fff"))}");

            Line("--- 真实启动 ---");
            var result = await _app.Launch.LaunchAsync(inst, new LaunchOptions());
            if (!result.Success) throw new InvalidOperationException("启动失败：" + result.Error);
            var session = _app.Launch.Active ?? throw new InvalidOperationException("启动成功但没有运行会话");
            Line($"运行中的 GameDir：{session.RunInstance.GameDir}");
            Line($"运行中的 Dir：{session.RunInstance.Dir}");
            Line($"运行中的 ContentRoot：{session.RunInstance.ContentRoot}");
            if (!string.Equals(session.RunInstance.GameDir, inst.GameDir, StringComparison.OrdinalIgnoreCase))
            {
                pass = false;
                Line("★ FAIL：实际运行目录与原目录不一致（文件被引到了别处）");
            }
            else Line("PASS：实际运行目录 = 原目录");
            if (!string.Equals(session.RunInstance.ContentRoot, inst.ContentRoot, StringComparison.OrdinalIgnoreCase))
            {
                pass = false;
                Line("★ FAIL：--gameDir 指向了别处（" + session.RunInstance.ContentRoot + "）");
            }
            else Line("PASS：--gameDir 指向原工作目录");

            // 等游戏真的写日志到原目录（最多 3 分钟）。写进去才算「在原目录修改」。
            Line("等待游戏在原目录写入 latest.log…");
            var deadline = DateTime.Now.AddMinutes(3);
            var wrote = false;
            while (DateTime.Now < deadline)
            {
                await Task.Delay(2000);
                try
                {
                    if (File.Exists(logFile))
                    {
                        var t = File.GetLastWriteTime(logFile);
                        if (logBefore is null || t > logBefore.Value.AddMilliseconds(1))
                        {
                            wrote = true;
                            Line($"PASS：原目录 latest.log 已被游戏写入（{t:HH:mm:ss}，{new FileInfo(logFile).Length} 字节）");
                            break;
                        }
                    }
                }
                catch { }
                if (_app.Launch.Active is null) break;   // 进程已经退出
            }
            if (!wrote)
            {
                pass = false;
                Line("★ FAIL：没等到原目录的 latest.log 更新（游戏没有在原目录写文件）");
            }

            var runsAfter = Directory.Exists(runsRoot)
                ? Directory.GetDirectories(runsRoot).Select(Path.GetFileName).ToList()
                : new();
            Line("启动后数据目录 runs：" + (runsAfter.Count == 0 ? "（空）" : string.Join(" | ", runsAfter)));
            var newRuns = runsAfter.Where(d => !runsBefore.Contains(d)).ToList();
            if (newRuns.Count > 0)
            {
                pass = false;
                Line("★ FAIL：数据目录里多出了运行区副本：" + string.Join(" | ", newRuns));
            }
            else Line("PASS：数据目录没有生成任何运行区副本");
        }
        catch (Exception ex)
        {
            pass = false;
            report.AppendLine("测试中断：" + ex);
            Log.Error("ShareTest", "测试中断", ex);
        }
        finally
        {
            try { if (_app.Launch.IsRunning) _app.Launch.StopGame(); } catch { }
            report.AppendLine("");
            report.AppendLine(pass ? "结论：共享模式 PASS（原目录直达，未复制）" : "结论：共享模式 FAIL");
            try
            {
                var dir = Paths.LogsDir;
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "sharetest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                File.WriteAllText(file, report.ToString());
                Log.Info("ShareTest", "报告：" + file);
            }
            catch { }
            Close();
        }
    }

    /// <summary>(文件数, 总字节) 快照，用来确认源目录没被写入。</summary>
    private static (int Count, long Bytes) SnapshotDir(string dir)
    {
        try
        {
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
            return (files.Count, files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }));
        }
        catch { return (0, 0); }
    }

    /// <summary>开发用：真跑一遍陶瓦联机（下载 / 启动 / 接口 / 退出）。</summary>
    public async Task RunLinkTestAsync(string dir)
    {
        try
        {
            await new SelfTest(_app, dir).RunLinkTestAsync();
        }
        catch (Exception ex)
        {
            Log.Error("SelfTest", "联机测试中断", ex);
        }
        finally
        {
            Close();
        }
    }

    /// <summary>开发用：真跑一遍服务端全流程（下载 / EULA / 启动 / 指令 / 停服）。</summary>
    public async Task RunServerTestAsync(string dir)
    {
        try
        {
            await new SelfTest(_app, dir).RunServerTestAsync();
        }
        catch (Exception ex)
        {
            Log.Error("SelfTest", "服务端测试中断", ex);
        }
        finally
        {
            Close();
        }
    }

    /// <summary>开发用：跑一遍核心链路自检并输出报告，结束后自动退出。</summary>
    public async Task RunSelfTestAsync(string dir)
    {
        try
        {
            await new SelfTest(_app, dir).RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("SelfTest", "自检中断", ex);
        }
        finally
        {
            Close();
        }
    }

    /// <summary>开发用：只跑投影预览专项自检（空列 / 分层 / 取景 / 格式升级），结束后自动退出。</summary>
    public async Task RunProjectionTestAsync(string dir)
    {
        await Task.Delay(800);      // 等主窗口真正显示，避免在构造期关窗触发生命周期空引用
        try
        {
            var path = Services.Projection.ProjectionSelfTest.Run(dir);
            Log.Info("SelfTest", "投影预览自检报告：" + path);
        }
        catch (Exception ex)
        {
            Log.Error("SelfTest", "投影预览自检中断", ex);
        }
        finally
        {
            Close();
        }
    }

    /// <summary>开发用：把各个对话框逐个打开并渲染成 PNG，检查排版。</summary>
    public async Task CaptureDialogsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(1500);
        var instance = _app.Instances.Instances.FirstOrDefault();
        var dialogs = new List<(string Name, Func<Window?> Make)>
        {
            ("confirm", () => Views.Dialogs.ConfirmDialog.Create("删除实例", "确定把「示例实例」移入回收站吗？游戏根目录里的共享资源不会被删除。", "移入回收站", true)),
            ("textinput", () => Views.Dialogs.TextInputDialog.Create("重命名实例", "新的实例名", "1.21.11-Fabric")),
            ("create", () => instance is null ? null : new Views.Dialogs.CreateInstanceDialog(_app)),
            ("instance-settings", () => instance is null ? null : new Views.Dialogs.InstanceSettingsDialog(_app, instance)),
            ("server-create", () => instance is null ? null : new Views.Dialogs.ServerCreateDialog(_app, instance)),
            ("upgrade", () => instance is null ? null : new Views.Dialogs.UpgradeDialog(_app, instance)),
            ("crash", () => Views.Dialogs.CrashDialog.CreateSample(instance)),
            ("addaccount", () => new Views.Dialogs.AddAccountDialog(_app)),
            ("importgame", () => new Views.Dialogs.ImportGameDialog(_app)),
            ("cart", () => Views.Dialogs.CartDialog.Create(_app, instance?.DisplayName ?? "1.21.11-Fabric", _ => Task.FromResult(true))),
            ("assistant", () => new Views.Dialogs.AssistantDialog(_app, this)),
            ("assistant-settings", () => new Views.Dialogs.AssistantSettingsDialog(_app)),
            ("skin-editor", () => _app.Skins.Active is { } skin ? new Views.Dialogs.SkinEditorDialog(_app, skin) : null),
            ("screenshots", () => new Views.Dialogs.ScreenshotBrowserDialog(_app, instance)),
            ("addgame", () => new Views.Dialogs.AddGameDialog()),
            ("importversion", () => new Views.Dialogs.ImportVersionDialog(_app)),
        };

        // 购物车弹窗平时是空的，截图时临时塞两条演示数据，出图才有内容可看
        var seeded = false;
        if (_app.Cart.IsEmpty)
        {
            seeded = true;
            _app.Cart.Toggle(new Models.CartItem { Source = "modrinth", Id = "AANobbMI", Slug = "sodium", Title = "Sodium", Kind = "mod", Downloads = 249_000_000 });
            _app.Cart.Toggle(new Models.CartItem { Source = "modrinth", Id = "YL57xq9U", Slug = "iris", Title = "Iris Shaders", Kind = "shader", Downloads = 192_000_000 });
            _app.Cart.Toggle(new Models.CartItem { Source = "curseforge", Id = "238222", Slug = "jei", Title = "Just Enough Items", Kind = "mod", Downloads = 300_000_000 });
        }

        foreach (var (name, make) in dialogs)
        {
            Window? dialog = null;
            try { dialog = make(); } catch (Exception ex) { Log.Warn("Shots", name + "：" + ex.Message); }
            if (dialog is null) continue;
            try
            {
                dialog.Show(this);
                await Task.Delay(1200);
                var size = new PixelSize(Math.Max(1, (int)dialog.Bounds.Width), Math.Max(1, (int)dialog.Bounds.Height));
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(dialog);
                bitmap.Save(Path.Combine(dir, name + ".png"));
            }
            catch (Exception ex) { Log.Warn("Shots", name + "：" + ex.Message); }
            finally { dialog.Close(); }
            await Task.Delay(200);
        }
        if (seeded) _app.Cart.Clear();
        Log.Info("Shots", "对话框截图完成：" + dir);
        Close();
    }

    /// <summary>开发用：逐页渲染成 PNG，便于检查界面（不影响正常启动）。</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "此处已用 using var 声明；分析器在 async + try/catch 下跟踪不到 using var 的作用域。")]
    public async Task CapturePagesAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        try
        {
            var app = Application.Current!;
            var probe = app.TryGetResource("AppBrush", app.ActualThemeVariant, out var raw) && raw is ISolidColorBrush b
                ? b.Color.ToString() : "未解析";
            Log.Info("Shots", $"主题变体={app.ActualThemeVariant} 窗口背景={Background} AppBrush={probe}");
        }
        catch { }
        await Task.Delay(1500);
        foreach (NavKey key in Enum.GetValues<NavKey>())
        {
            Navigate(key);
            // 首页要看后台 Java 探测后的刷新效果，资源下载要等接口返回（首屏 1~3 秒），其余页短等即可
            await Task.Delay(key switch
            {
                NavKey.Home => 5200,
                NavKey.Download => 8000,
                // 区块编辑器要先把区域文件解压 + 解析一遍，第一次打开明显比别的页慢
                NavKey.ChunkEditor => 12000,
                _ => 2600,
            });
            try
            {
                Log.Info("Shots", $"截图 {key}：PageHost={_host?.Content?.GetType().Name ?? "null"}，PagePrev={PagePrev.Content?.GetType().Name ?? "null"}，当前={_current}");
                var size = new PixelSize(Math.Max(1, (int)Bounds.Width), Math.Max(1, (int)Bounds.Height));
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(this);
                bitmap.Save(Path.Combine(dir, $"{(int)key}-{key}.png"));

                // 实例库的子页也要逐一验收：前置模组面板、资源包图标与「检查更新」都在这些子页里，
                // 只看顶层导航截图是看不到的。
                if (key == NavKey.Instances && _host?.Content is InstancesPage instances)
                {
                    for (var tab = 0; tab < InstancesPage.TabCount; tab++)
                    {
                        try
                        {
                            await instances.ShowTabForShotsAsync(tab);
                            await Task.Delay(450);
                            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
                            bmp.Render(this);
                            bmp.Save(Path.Combine(dir, $"1-实例-{tab}-{InstancesPage.TabTitle(tab)}.png"));
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("Shots", $"实例子页 {tab} 截图失败：{ex.Message}");
                        }
                    }
                    Log.Info("Shots", "实例子页截图完成");
                }

                // 设置页默认只显示「外观」，其它分区也各补一张，方便逐屏验收
                if (key == NavKey.Settings && _host?.Content is SettingsPage settings)
                {
                    foreach (var section in new[] { "启动", "下载", "联机", "关于" })
                    {
                        settings.ShowSection(section);
                        await Task.Delay(350);
                        using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
                        bmp.Render(this);
                        bmp.Save(Path.Combine(dir, $"6-设置-{section}.png"));
                    }
                    settings.ShowSection("外观");
                }
            }
            catch (Exception ex) { Log.Warn("Shots", ex.Message); }
        }
        Log.Info("Shots", "页面截图完成：" + dir);
        Close();
    }

    // ------------------------------------------------------ 标题栏

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (WindowFx.IsMaximized(this)) return;   // 最大化状态下交给系统，避免拖出鬼影
        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowFx.ToggleMaximize(this);
        UpdateMaxIcon();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>左栏底部「设置」按钮：直接导航到设置页。</summary>
    private void OnSettingsClick(object? sender, RoutedEventArgs e) => Navigate(NavKey.Settings);

    private void OnThemeToggle(object? sender, RoutedEventArgs e)
    {
        _app.Settings.Theme = _app.Settings.Theme == "light" ? "dark" : "light";
        _app.Settings.Save();
        _app.Theme.Apply();
        BuildNav();
        ApplyBackdrop();
        ReloadCurrentPage();
    }

    private void OnBrandClick(object? sender, RoutedEventArgs e) => Navigate(NavKey.Home);

    private void OnOpenLogs(object? sender, RoutedEventArgs e) => global::Quartzcraft.App.OpenUrl(Paths.LogsDir);

    // ------------------------------------------------------ 右栏：Minecraft 新闻

    private bool _newsBusy;

    private void OnRefreshNews(object? sender, RoutedEventArgs e) => _ = RenderNewsAsync(force: true);

    /// <summary>右栏新闻：取到就列出 5 条摘要，取不到就只留一句提示，不把整块区域做成错误页。</summary>
    private async Task RenderNewsAsync(bool force = false)
    {
        var host = this.FindControl<StackPanel>("NewsHost");
        if (host is null || _newsBusy) return;
        _newsBusy = true;
        try
        {
            host.Children.Clear();
            host.Children.Add(Ui.Text("正在获取新闻…", 11, "TextMutedBrush"));

            IReadOnlyList<NewsItem> items;
            try { items = await MinecraftNews.LoadAsync(force); }
            catch { items = Array.Empty<NewsItem>(); }

            host.Children.Clear();
            if (items.Count == 0)
            {
                host.Children.Add(Ui.Text("暂时没取到新闻，稍后再刷新试试。", 11, "TextMutedBrush"));
                return;
            }

            foreach (var item in items.Take(5))
                host.Children.Add(NewsRow(item));
        }
        finally { _newsBusy = false; }
    }

    private Control NewsRow(NewsItem item)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            MaxLines = 3,
        });

        var summary = MinecraftNews.Summarize(item.Text, 64);
        if (summary.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = summary,
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16.3,   // 中文长句需要更宽松的行高
                MaxLines = 2,
            });

        var meta = string.Join(" · ", new[]
            {
                item.Category,
                item.Date > DateTime.MinValue ? item.Date.ToString("M月d日") : "",
            }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (meta.Length > 0)
            stack.Children.Add(new TextBlock { Text = meta, FontSize = 10, Foreground = Ui.Res("TextMutedBrush") });

        var row = new Border
        {
            Padding = new Thickness(3, 4),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
        };

        // 缩略图：每条新闻都有自己的官方海报（newsPageImage），直接拿来当图标。
        // 海报还没下完 / 取不到时先显示分类小图标，下好后再替换，不会闪成空白。
        var thumb = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(7),
            Background = Ui.Res("AccentBrushSoft"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0),
            ClipToBounds = true,
            Child = Ui.Icon(NewsIcon(item), 15, "AccentBrush"),
        };

        if (!string.IsNullOrWhiteSpace(item.ImageUrl))
        {
            var url = item.ImageUrl!;
            _ = Task.Run(async () =>
            {
                var bmp = await NewsThumb.GetAsync(url);
                if (bmp is null) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    thumb.Background = Brushes.Transparent;
                    thumb.Child = new Image
                    {
                        Source = bmp,
                        Stretch = Stretch.UniformToFill,
                    };
                });
            });
        }

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        body.Children.Add(thumb);
        Grid.SetColumn(stack, 1);
        body.Children.Add(stack);
        row.Child = body;
        row.PointerEntered += (_, _) => row.Background = Ui.Res("HoverBrush");
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        if (!string.IsNullOrWhiteSpace(item.Link))
        {
            row.Cursor = new Cursor(StandardCursorType.Hand);
            ToolTip.SetTip(row, "在浏览器里看原文");
            row.PointerPressed += (_, _) => global::Quartzcraft.App.OpenUrl(item.Link!);
        }
        return row;
    }

    // ------------------------------------------------------ 右栏：账号

    /// <summary>
    /// 新闻分类 → 图标。
    ///
    /// 原来只分了「版本 / 商城 / 活动 / 其它」四类，而且判断顺序有问题：
    /// 标题里出现 "release" 的商城新闻也会被判成版本类。现在按更具体的分类词
    /// 逐个匹配，并给每一类配一个一眼能区分的图标，避免右栏一整列看起来一样。
    /// </summary>
    private static string NewsIcon(NewsItem item)
    {
        var text = (item.Category + " " + item.Title).ToLowerInvariant();

        // 商城 / 市场（先判，避免被 release 之类误吃）
        if (text.Contains("marketplace") || text.Contains("商城") || text.Contains("store") || text.Contains("market"))
            return Ico.Cart;
        // 快照 / 预发布 / 正式版
        if (text.Contains("snapshot") || text.Contains("快照") || text.Contains("pre-release") || text.Contains("prerelease")
            || text.Contains("release") || text.Contains("发布"))
            return Ico.Cube;
        // 版本更新 / 补丁
        if (text.Contains("update") || text.Contains("patch") || text.Contains("更新") || text.Contains("修复"))
            return Ico.Refresh;
        // 活动 / 赛事
        if (text.Contains("event") || text.Contains("活动") || text.Contains("festival") || text.Contains("节日"))
            return Ico.Sparkle;
        // 影视 / 联名 / 新内容
        if (text.Contains("movie") || text.Contains("film") || text.Contains("影视") || text.Contains("电影"))
            return Ico.Camera;
        // 安全 / 账号
        if (text.Contains("security") || text.Contains("account") || text.Contains("安全") || text.Contains("账号"))
            return Ico.Shield;
        // 官方公告
        if (text.Contains("announce") || text.Contains("公告") || text.Contains("news"))
            return Ico.Bell;
        return Ico.Package;
    }

    /// <summary>皮肤 / 账号变化后让右栏重画。</summary>
    public void RefreshAccounts() => RenderAccounts();

    private void RenderAccounts()
    {
        var avatarHost = this.FindControl<Border>("AvatarHost");
        var nameText = this.FindControl<TextBlock>("AccountName");
        var metaText = this.FindControl<TextBlock>("AccountMeta");
        var removeBtn = this.FindControl<Button>("AccountRemove");
        var skinText = this.FindControl<TextBlock>("SkinName");
        var list = this.FindControl<StackPanel>("AccountList");

        var current = _app.Accounts.Current;

        if (nameText is null || avatarHost is null)
            Log.Warn("UI", $"右栏账号控件没找到（name={nameText is not null}, avatar={avatarHost is not null}），界面可能不刷新");

        if (avatarHost is not null) avatarHost.Child = MakeAvatar(38);
        if (nameText is not null) nameText.Text = current?.Name ?? "未登录";
        if (metaText is not null) metaText.Text = current is null ? "未添加" : current.TypeName;
        if (removeBtn is not null) removeBtn.IsVisible = current is not null;
        if (skinText is not null) skinText.Text = _app.Skins.Active?.Name ?? "史蒂夫";
        var skinRow = this.FindControl<Grid>("SkinRow");
        if (skinRow is not null) skinRow.IsVisible = current is not null;
        var skinDivider = this.FindControl<Border>("SkinDivider");
        if (skinDivider is not null) skinDivider.IsVisible = current is not null;

        if (list is null) return;
        list.Children.Clear();

        // 只有一个账号时不重复列出来——上面那张卡片已经把头像、名字、删号键都摆好了，
        // 再列一行就是同一个名字出现两次，看着像加重复了。
        var others = _app.AccountStore.Snapshot().Where(a => a.Id != current?.Id).ToList();
        if (others.Count == 0)
        {
            list.IsVisible = false;
            return;
        }
        list.IsVisible = true;
        if (current is not null) list.Children.Add(MakeAccountRow(current, false, "当前"));
        foreach (var acc in others)
            list.Children.Add(MakeAccountRow(acc, false));
    }

    /// <summary>头像就是皮肤的头部正面（含帽子层），像素图放大必须用最近邻，否则会糊。</summary>
    private Control MakeAvatar(double size)
    {
        var img = _app.Skins.Avatar;
        if (img is null) return new Panel();
        var c = new Image { Source = img, Width = size, Height = size, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(c, BitmapInterpolationMode.None);
        return c;
    }

    private Control MakeAccountRow(Models.Account acc, bool selected, string? badge = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        var av = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            ClipToBounds = true,
            Background = Ui.Res("PanelBrush"),
        };
        var small = _app.Skins.AvatarSmall;
        if (small is not null)
        {
            var im = new Image { Source = small, Width = 30, Height = 30, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(im, BitmapInterpolationMode.None);
            av.Child = im;
        }
        grid.Children.Add(av);

        var name = new TextBlock
        {
            Text = acc.Name,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        if (badge is not null)
        {
            var tag = new TextBlock
            {
                Text = badge,
                FontSize = 9.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Ui.Res("AccentBrush"),
            };
            var wrap = new StackPanel { Orientation = Orientation.Horizontal };
            grid.Children.Remove(name);
            wrap.Children.Add(name);
            wrap.Children.Add(tag);
            Grid.SetColumn(wrap, 1);
            grid.Children.Add(wrap);
        }

        var del = new Button
        {
            Classes = { "icon" },
            Width = 24,
            Height = 24,
            Content = Ui.Icon(Ico.Trash, 12, "TextMutedBrush"),
        };
        ToolTip.SetTip(del, "删除这个账号");
        del.Click += async (_, _) => await RemoveAccountAsync(acc);
        Grid.SetColumn(del, 2);
        grid.Children.Add(del);

        var row = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(7, 5),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(0),
            Background = selected ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
        };
        row.Click += (_, _) =>
        {
            _app.Accounts.Select(acc);
            RenderAccounts();
        };
        return row;
    }

    public async void OnAddAccount(object? sender, RoutedEventArgs e)
    {
        try
        {
            var acc = await AddAccountDialog.ShowAsync(this, _app);
            if (acc is null) return;
            RenderAccounts();
            if (_app.AccountStore.LastSaveFailed)
                Toast.Show(this, $"{acc.Name} 已加入，但账号文件写不进磁盘（多半被安全软件拦了），重启后会消失", ToastKind.Error, 9000);
            else
                Toast.Show(this, $"已添加 {acc.Name}", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(this, "添加失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async void OnRemoveAccount(object? sender, RoutedEventArgs e)
    {
        try
        {
            var acc = _app.Accounts.Current;
            if (acc is not null) await RemoveAccountAsync(acc);
        }
        catch (Exception ex)
        {
            // async void 没有 catch 的话，异常会直接把进程带走
            Log.Error("Account", "删除账号失败：" + ex);
            Toast.Show(this, "删除失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async Task RemoveAccountAsync(Models.Account acc)
    {
        var ok = await ConfirmDialog.ShowAsync(this, "删除账号",
            $"要从启动器里移除「{acc.Name}」吗？游戏存档和模组不受影响，只是不再用这个账号启动。", "删除", true);
        if (!ok) return;
        _app.Accounts.Remove(acc);
        RenderAccounts();
        Toast.Show(this, "已删除", ToastKind.Info);
    }

    private void OnSwitchSkin(object? sender, RoutedEventArgs e) => Navigate(NavKey.Skin);

    private void OnOpenAssistant(object? sender, RoutedEventArgs e) => Navigate(NavKey.Assistant);

    // ------------------------------------------------------ 外观：壁纸 / 毛玻璃

    /// <summary>应用背景壁纸、模糊、压暗与卡片不透明度。</summary>
    public void ApplyBackdrop(bool rebuildPage = false)
    {
        var img = this.FindControl<Image>("WallpaperImage");
        var tint = this.FindControl<Border>("WallpaperTint");
        if (img is null || tint is null) return;

        var path = _app.Settings.BackgroundPath;
        var has = !string.IsNullOrWhiteSpace(path) && File.Exists(path);

        Bitmap? custom = null;
        if (has)
        {
            try
            {
                using var stream = File.OpenRead(path!);
                custom = new Bitmap(stream);
            }
            catch { custom = null; }
        }

        // 自定义壁纸读不到（被删 / 损坏）就当没设，回落到编译进 exe 的内置默认壁纸。
        // 内置壁纸是硬编码进程序集的，换机器、删数据目录都还在。
        img.Source = custom ?? Ui.DefaultWallpaper;
        img.IsVisible = img.Source is not null;
        has = img.Source is not null;

        // 面板半透明只在有壁纸时启用；没有壁纸就恢复不透明，避免界面灰蒙蒙
        ThemeInit.SetSurface(has ? Math.Clamp(_app.Settings.PanelOpacity, 0.15, 1.0) : 1.0);

        var blur = _app.Settings.BackgroundBlur;
        img.Effect = has && blur > 0.5 ? new BlurEffect { Radius = blur } : null;
        tint.Opacity = has ? Math.Clamp(_app.Settings.BackgroundDim, 0, 0.9) : 0;

        ApplyWallpaperMotion(img, has);

        if (WindowFx.UseOpaqueShell)
        {
            // 不透明外壳：卡片不透明，壁纸层在 RootGrid 里照常显示在内容下面。
            // 面板本身是半透明的，所以壁纸会从侧栏 / 卡片下面透出来，同时输入法仍然正常。
            WindowFx.SetSurface(this, Ui.Res("AppBrush"));
            WindowFx.EnableAcrylic(this, false);
            if (rebuildPage) ReloadCurrentPage();
            return;
        }

        // 透明外壳：有壁纸时把窗口底色也调透明，露出桌面
        var baseBrush = Ui.Res("AppBrush") as ISolidColorBrush;
        var color = baseBrush?.Color ?? Colors.Black;
        var alpha = has ? Math.Clamp(_app.Settings.PanelOpacity, 0.15, 1.0) : 1.0;
        WindowFx.SetSurface(this, new SolidColorBrush(Color.FromArgb((byte)(alpha * 255), color.R, color.G, color.B)));
        WindowFx.EnableAcrylic(this, _app.Settings.AcrylicBlur);
        if (rebuildPage) ReloadCurrentPage();
    }

    // 动态壁纸：壁纸缓慢平移 + 轻微呼吸缩放。纯变换动画，不重绘位图，几乎不占 CPU。
    private Avalonia.Threading.DispatcherTimer? _wallTimer;
    private double _wallPhase;
    private void ApplyWallpaperMotion(Image img, bool has)
    {
        _wallTimer?.Stop();
        _wallTimer = null;
        img.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        if (!has || !_app.Settings.DynamicWallpaper)
        {
            img.RenderTransform = null;
            return;
        }

        var scale = new ScaleTransform(1.08, 1.08);
        var move = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(move);
        img.RenderTransform = group;

        _wallPhase = 0;
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            _wallPhase += 0.0055;
            move.X = Math.Sin(_wallPhase) * 14;
            move.Y = Math.Cos(_wallPhase * 0.73) * 10;
            var s = 1.08 + Math.Sin(_wallPhase * 0.41) * 0.02;
            scale.ScaleX = s;
            scale.ScaleY = s;
        };
        timer.Start();
        _wallTimer = timer;
    }

    /// <summary>等比缩放开 / 关：开 = 窗口变大时整体放大（比例一丝不变），关 = 只缩不放。</summary>
    /// <summary>
    /// 整窗等比缩放开关。
    ///
    /// 开：窗口变大时把整个界面等比放大（元素比例不变）。
    /// 关：**完全不做缩放**——界面按正常布局自适应窗口尺寸。
    ///
    /// 之前「关」只是 DownOnly（窗口变小时才缩），窗口放大时虽然不放大，
    /// 但 Viewbox 本身仍参与布局测量，拖动窗口过程中会在「缩放」和「原始尺寸」之间跳，
    /// 表现就是界面偶尔「往中间缩一下」。现在关闭时把 Viewbox 的缩放彻底交给
    /// Stretch=None 的等价行为：直接返回内容原始尺寸。
    /// </summary>
    public void ApplyLayoutScale()
    {
        if (this.FindControl<Viewbox>("ScaleHost") is not { } host) return;
        if (_app.Settings.LayoutScale)
        {
            host.Stretch = Stretch.Uniform;
            host.StretchDirection = StretchDirection.Both;
        }
        else
        {
            // Stretch=None 表示「不做任何缩放，按内容自身尺寸」；
            // 这样窗口尺寸变化不会引起整屏缩放跳变。
            host.Stretch = Stretch.None;
            host.StretchDirection = StretchDirection.DownOnly;
        }
    }

    // ------------------------------------------------------ 游戏目录

    private void OnSwitchGameDir(object? sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();

        foreach (var dir in _app.Settings.GameDirs)
        {
            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = (dir == _app.CurrentGameDir ? "● " : "　") + dir,
                    FontSize = 12,
                },
            };
            var captured = dir;
            item.Click += (_, _) => SetGameDir(captured);
            flyout.Items.Add(item);
        }

        flyout.Items.Add(new Separator());

        var add = new MenuItem { Header = "添加游戏目录…" };
        add.Click += async (_, _) =>
        {
            var dir = await FilePicker.PickFolderAsync(this, "选择 .minecraft 目录");
            if (string.IsNullOrWhiteSpace(dir)) return;
            if (!_app.Settings.GameDirs.Contains(dir)) _app.Settings.GameDirs.Add(dir);
            _app.Settings.Save();
            SetGameDir(dir);
        };
        flyout.Items.Add(add);

        var import = new MenuItem { Header = "从其他启动器导入…" };
        import.Click += (_, _) => _ = ImportGameAsync();
        flyout.Items.Add(import);

        if (sender is Control anchor) flyout.ShowAt(anchor);
    }

    private void SetGameDir(string dir)
    {
        var old = _app.CurrentGameDir;
        if (!_app.Settings.GameDirs.Contains(dir)) _app.Settings.GameDirs.Insert(0, dir);
        _app.Settings.GameDirs.Remove(dir);
        _app.Settings.GameDirs.Insert(0, dir);
        _app.Settings.Save();

        if (this.FindControl<TextBlock>("GameDirText") is { } text) text.Text = dir;

        _ = Task.Run(async () =>
        {
            try
            {
                await _app.Instances.ScanAsync();
                _app.Skins.Initialize(dir);
            }
            catch (Exception ex) { Log.Warn("GameDir", ex.Message); }
            Dispatcher.UIThread.Post(async () =>
            {
                RenderAccounts();
                if (_host?.Content is PageBase page) await page.LoadAsync();
            });
        });

        if (!string.Equals(old, dir, StringComparison.OrdinalIgnoreCase))
            Toast.Show(this, "已切换游戏目录", ToastKind.Info);
    }

    private async Task ImportGameAsync()
    {
        var dialog = new Views.Dialogs.ImportGameDialog(_app);
        await dialog.ShowDialog(this);
        if (dialog.Succeeded)
        {
            RenderAccounts();
            if (_host?.Content is PageBase page) await page.LoadAsync();
        }
    }

    /// <summary>
    /// 左栏底部的「安装版本」按钮。
    ///
    /// 它以前是 NavItems 里的一个 Action 项，混在导航列表中间：
    /// 既占了选中指示器的一格（导致圆圈套错位置），语义上也不算一个「页面」。
    /// 现在单独放在底部，点击后直接打开安装对话框。
    /// </summary>
    internal void OnInstallVersionClick(object? sender, RoutedEventArgs e) => Navigate(NavKey.InstallVersion);

    /// <summary>侧边栏加号：直接安装 / 导入版本（版本粒度，可复制或引用原位置）。</summary>
    public async void OnAddGame(object? sender, RoutedEventArgs e)
    {
        try
        {
            var imported = await Views.Dialogs.AddGameDialog.ShowAndRunAsync(this, _app);
            if (imported is not null)
            {
                if (_host?.Content is PageBase page) await page.LoadAsync();
                if (_app.Settings.SelectedInstance != imported.Name)
                {
                    _app.Settings.SelectedInstance = imported.Name;
                    _app.Settings.Save();
                }
                Toast.Show(this, $"已添加 {imported.DisplayName ?? imported.Name}", ToastKind.Success);
                Navigate(NavKey.Instances);
            }
        }
        catch (Exception ex)
        {
            Toast.Show(this, "添加失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    public async Task OpenInstallGameAsync(string? presetVersion = null)
    {
        try
        {
            var dialog = new CreateInstanceDialog(_app) { PresetVersion = presetVersion };
            await dialog.ShowDialog(this);
            if (dialog.Outcome is { } outcome)
            {
                await _app.Instances.ScanAsync();
                if (_host?.Content is PageBase page) await page.LoadAsync();
                Toast.Show(this, $"已安装 {outcome.InstalledId}", ToastKind.Success);
            }
        }
        catch (Exception ex)
        {
            Toast.Show(this, "安装失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // 关窗前先给启动流程踩刹车：置位后 LaunchService 不会再 spawn 新的 java。
        // 之前后台的启动任务会在窗口关掉之后继续跑，走到开进程那一步就把游戏拉起来了，
        // 表现出来就是「刚退出游戏、正要关启动器，它又给我启动一个」。
        global::Quartzcraft.App.ShuttingDown = true;
        try { _launchCts?.Cancel(); } catch { }
        try
        {
            // 最大化状态下保存「还原后」的尺寸，否则下次启动会直接铺满全屏
            var restore = WindowFx.RestoreBoundsOf(this);
            _app.Settings.WindowWidth = (int)(restore?.Width > 400 ? restore.Value.Width : Width);
            _app.Settings.WindowHeight = (int)(restore?.Height > 300 ? restore.Value.Height : Height);
            _app.Settings.Save();
            _app.Downloads.CancelAll();
        }
        catch { }

        // 兜底：管理着 Java 子进程的应用偶尔会因后台任务卡住而关不掉窗口，
        // 这里在关闭 8 秒后强制退出，避免留下占着可执行文件的僵尸进程。
        _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ =>
        {
            Log.Warn("App", "关闭超时，强制退出");
            Environment.Exit(0);
        });
    }
}
