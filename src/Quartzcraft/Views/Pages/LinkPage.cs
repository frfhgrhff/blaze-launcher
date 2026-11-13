using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 陶瓦联机（对应 G11）：安装 / 启动外部组件，创建或加入房间，展示状态与日志。
/// 只以未修改的二进制 + 本机 HTTP 接口调用，界面标注其版权。
/// </summary>
public sealed class LinkPage : PageBase
{
    private readonly TextBlock _status = new() { FontSize = 13, Foreground = Ui.Res("TextSecondaryBrush") };
    private readonly Border _statusDot = new() { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _roomCode = new() { FontSize = 22, FontWeight = FontWeight.Bold, FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _roomHint = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _playerName = new() { Watermark = "联机昵称", MinHeight = 34, Width = 220 };
    private readonly TextBox _joinCode = new() { Watermark = "粘贴好友的邀请码，例如 U/ABCD-EFGH-1234-5678", MinHeight = 34 };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 190,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace"),
        FontSize = 11,
    };
    private readonly StackPanel _componentActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _roomActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _installInfo = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _timer;

    private bool _busy;
    private string _lastCode = "";
    private bool? _lastRunning;
    private bool _lastInstalled;

    public LinkPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var root = new StackPanel { Spacing = 14 };
        root.Children.Add(BuildHeader());
        root.Children.Add(BuildComponentCard());
        root.Children.Add(BuildRoomCard());
        root.Children.Add(BuildLogCard());
        root.Children.Add(new TextBlock
        {
            Text = TerracottaService.Notice,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 720,
        });

        Content = new ScrollViewer
        {
            Content = root,
            Padding = new Thickness(28, 8, 28, 28),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _playerName.Text = string.IsNullOrWhiteSpace(app.Settings.PlayerName) ? app.Accounts.Current?.Name ?? "" : app.Settings.PlayerName;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
    }

    public override async Task LoadAsync()
    {
        RenderComponent();
        await PollAsync();
    }

    public override void OnNavigatedAway() => _timer.Stop();

    // ---------------------------------------------------------------- 结构

    private Control BuildHeader()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { Spacing = 3 };
        left.Children.Add(new TextBlock { Text = "联机", FontSize = 22, FontWeight = FontWeight.Bold });
        left.Children.Add(new TextBlock
        {
            Text = "通过陶瓦联机与好友直连，不需要公网 IP，也不用改路由器。",
            FontSize = 12.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        grid.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_statusDot);
        right.Children.Add(_status);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private Control BuildComponentCard()
    {
        var stack = new StackPanel { Spacing = 12 };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new StackPanel { Spacing = 3 };
        title.Children.Add(new TextBlock { Text = "联机组件", FontSize = 16, FontWeight = FontWeight.SemiBold });
        title.Children.Add(_installInfo);
        head.Children.Add(title);
        var badge = Ui.Pill("AGPL-3.0 例外", "TextMutedBrush", "Panel2Brush");
        Grid.SetColumn(badge, 1);
        head.Children.Add(badge);
        stack.Children.Add(head);
        stack.Children.Add(_componentActions);
        return Ui.Card(stack, "18");
    }

    private Control BuildRoomCard()
    {
        var stack = new StackPanel { Spacing = 14 };
        var head = new StackPanel { Spacing = 3 };
        head.Children.Add(new TextBlock { Text = "房间", FontSize = 16, FontWeight = FontWeight.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = "开房的一方启动游戏后，把房间码发给好友；好友在下面输入房间码加入。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(head);

        var codeRow = new StackPanel { Spacing = 4 };
        codeRow.Children.Add(new TextBlock { Text = "当前房间码", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        codeRow.Children.Add(_roomCode);
        codeRow.Children.Add(_roomHint);
        stack.Children.Add(codeRow);
        stack.Children.Add(_roomActions);

        stack.Children.Add(new Border { Classes = { "hairline" } });

        var nameRow = new StackPanel { Spacing = 6 };
        nameRow.Children.Add(new TextBlock { Text = "联机昵称", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameLine.Children.Add(_playerName);
        nameLine.Children.Add(Ui.Button("保存昵称", _ => SavePlayerName(), icon: Ui.Icon(Ico.Check, 14)));
        nameRow.Children.Add(nameLine);
        stack.Children.Add(nameRow);

        var joinRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        joinRow.Children.Add(_joinCode);
        var join = Ui.Button("加入房间", b => _ = JoinAsync(), accent: true, icon: Ui.Icon(Ico.Link, 14, "TextPrimaryBrush"));
        Grid.SetColumn(join, 1);
        join.Margin = new Thickness(8, 0, 0, 0);
        joinRow.Children.Add(join);
        stack.Children.Add(joinRow);

        return Ui.Card(stack, "18");
    }

    private Control BuildLogCard()
    {
        var stack = new StackPanel { Spacing = 8 };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock { Text = "联机日志", FontSize = 16, FontWeight = FontWeight.SemiBold });
        var refresh = Ui.Button("刷新", b => _ = RefreshLogsAsync(), icon: Ui.Icon(Ico.Refresh, 13));
        Grid.SetColumn(refresh, 1);
        head.Children.Add(refresh);
        stack.Children.Add(head);
        stack.Children.Add(_log);
        return Ui.Card(stack, "18");
    }

    // ---------------------------------------------------------------- 状态

    private void RenderComponent()
    {
        var tc = App.Terracotta;
        var installed = tc.IsInstalled;
        _componentActions.Children.Clear();

        if (!installed)
        {
            _installInfo.Text = "尚未安装。点击「下载并安装」会从 GitHub / gitee 拉取官方发布包，解压到启动器数据目录。";
            _componentActions.Children.Add(Ui.Button("下载并安装", b => _ = InstallAsync(), accent: true, icon: Ui.Icon(Ico.Download, 14, "TextPrimaryBrush")));
        }
        else if (tc.IsRunning)
        {
            _installInfo.Text = "运行中。可以创建房间，或在「实例库 → 联机」里用当前实例开黑。";
            _componentActions.Children.Add(Ui.Button("停止联机组件", _ => { tc.Stop(); Toast.Show(this, "已停止", ToastKind.Info); RenderComponent(); }, icon: Ui.Icon(Ico.Power, 14)));
        }
        else
        {
            _installInfo.Text = "已安装，未启动。启动后才能开房或加入房间。";
            _componentActions.Children.Add(Ui.Button("启动联机组件", b => _ = StartAsync(), accent: true, icon: Ui.Icon(Ico.Play, 14, "TextPrimaryBrush")));
            _componentActions.Children.Add(Ui.Button("重新下载", b => _ = InstallAsync(true), icon: Ui.Icon(Ico.Refresh, 14)));
        }

        _componentActions.Children.Add(Ui.Button("打开目录", _ => global::Quartzcraft.App.OpenUrl(tc.InstallDir), icon: Ui.Icon(Ico.Folder, 14)));
        _componentActions.Children.Add(Ui.Button("项目主页", _ => global::Quartzcraft.App.OpenUrl(TerracottaService.DownloadLandingPage), icon: Ui.Icon(Ico.External, 13)));

        _lastRunning = tc.IsRunning;
        _lastInstalled = installed;
        _statusDot.Background = tc.IsRunning ? Ui.Res("SuccessBrush") : installed ? Ui.Res("WarningBrush") : Ui.Res("TextMutedBrush");
        _status.Text = tc.IsRunning ? "组件运行中" : installed ? "组件已安装" : "组件未安装";
        RenderRoomActions();
    }

    private void RenderRoomActions()
    {
        var running = App.Terracotta.IsRunning;
        _roomActions.Children.Clear();
        _roomActions.Children.Add(Ui.Button("创建房间", b => _ = CreateRoomAsync(), accent: running, icon: Ui.Icon(Ico.Users, 14, running ? "TextPrimaryBrush" : "TextMutedBrush")));
        _roomActions.Children.Add(Ui.Button("复制房间码", async _ =>
        {
            var code = _lastCode;
            if (string.IsNullOrEmpty(code))
            {
                Toast.Show(this, "还没有房间码", ToastKind.Warning, 1800);
                return;
            }
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(code);
            Toast.Show(this, "房间码已复制：" + code, ToastKind.Success);
        }, icon: Ui.Icon(Ico.Copy, 14)));
        _roomActions.Children.Add(Ui.Button("离开房间", b => _ = LeaveAsync(), icon: Ui.Icon(Ico.Close, 13)));
    }

    private async Task PollAsync()
    {
        if (!IsVisible) return;
        var tc = App.Terracotta;
        try
        {
            if (tc.IsRunning)
            {
                var state = await tc.GetStateAsync();
                var text = TerracottaService.StateText(state);
                if (!string.IsNullOrWhiteSpace(text)) _status.Text = text;
                var code = TerracottaService.ExtractRoomCode(state);
                if (!string.IsNullOrEmpty(code) && code != _lastCode)
                {
                    _lastCode = code;
                    App.Settings.LastRoomCode = code;
                    App.Settings.Save();
                }
                _roomCode.Text = string.IsNullOrEmpty(_lastCode) ? "— — —" : _lastCode;
                _roomHint.Text = string.IsNullOrEmpty(_lastCode)
                    ? "点「创建房间」后，这里会显示邀请码。"
                    : "把完整邀请码（含 U/ 前缀）发给好友，他们在自己的启动器里粘贴即可加入。";
                await RefreshLogsAsync();
            }
            else
            {
                _roomCode.Text = "— — —";
                _roomHint.Text = "启动联机组件后即可创建房间。";
            }
        }
        catch (Exception ex)
        {
            Log.Debug("Link", ex.Message);
        }
        if (_lastRunning != tc.IsRunning || _lastInstalled != tc.IsInstalled) RenderComponent();
    }

    private async Task RefreshLogsAsync()
    {
        if (!App.Terracotta.IsRunning) return;
        try
        {
            var lines = await App.Terracotta.LogsAsync();
            if (lines.Count == 0) return;
            var text = string.Join(Environment.NewLine, lines.TakeLast(200));
            if (_log.Text != text)
            {
                _log.Text = text;
                _log.CaretIndex = text.Length;
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- 动作

    private async Task InstallAsync(bool force = false)
    {
        if (_busy) return;
        _busy = true;
        _installInfo.Text = "正在下载陶瓦联机…";
        try
        {
            var ok = await Task.Run(() => App.Terracotta.TryDownloadAsync(line =>
                Dispatcher.UIThread.Post(() => _installInfo.Text = line)));
            _installInfo.Text = ok ? "安装完成，点「启动联机组件」开始。" : "安装失败，请检查网络或到项目主页手动下载。";
            Toast.Show(this, ok ? "陶瓦联机已安装" : "安装失败", ok ? ToastKind.Success : ToastKind.Error, 5000);
        }
        catch (Exception ex)
        {
            _installInfo.Text = "安装失败：" + ex.Message;
            Toast.Show(this, ex.Message, ToastKind.Error, 6000);
        }
        finally
        {
            _busy = false;
            RenderComponent();
        }
    }

    private async Task StartAsync()
    {
        if (_busy) return;
        var name = (_playerName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) name = App.Accounts.Current?.Name ?? "Player";
        _busy = true;
        _installInfo.Text = "正在启动联机组件…";
        try
        {
            var ok = await Task.Run(() => App.Terracotta.StartAsync(name, line =>
                Dispatcher.UIThread.Post(() => _installInfo.Text = line)));
            _installInfo.Text = ok ? "已启动，可以创建房间了。" : "启动失败，看「联机日志」排查。";
            Toast.Show(this, ok ? "联机组件已启动" : "启动失败", ok ? ToastKind.Success : ToastKind.Error, 5000);
        }
        catch (Exception ex)
        {
            _installInfo.Text = "启动失败：" + ex.Message;
            Toast.Show(this, ex.Message, ToastKind.Error, 6000);
        }
        finally
        {
            _busy = false;
            RenderComponent();
            await RefreshLogsAsync();
        }
    }

    private void SavePlayerName()
    {
        var name = (_playerName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        App.Settings.PlayerName = name;
        App.Settings.Save();
        if (App.Terracotta.IsRunning) _ = App.Terracotta.SetPlayerNameAsync(name);
        Toast.Show(this, "昵称已保存", ToastKind.Success, 1600);
    }

    private async Task CreateRoomAsync()
    {
        if (!App.Terracotta.IsRunning)
        {
            Toast.Show(this, "先启动联机组件", ToastKind.Warning, 2000);
            return;
        }
        var name = (_playerName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) name = App.Settings.PlayerName;
        var ok = await App.Terracotta.CreateRoomAsync(string.IsNullOrWhiteSpace(name) ? "Quartzcraft" : name);
        Toast.Show(this, ok ? "已请求创建房间，稍等几秒" : "创建失败，查看日志", ok ? ToastKind.Info : ToastKind.Error, 4000);
        await Task.Delay(2500);
        await PollAsync();
    }

    private async Task JoinAsync()
    {
        if (!App.Terracotta.IsRunning)
        {
            Toast.Show(this, "先启动联机组件", ToastKind.Warning, 2000);
            return;
        }
        var code = (_joinCode.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            Toast.Show(this, "请输入房间码", ToastKind.Warning, 1800);
            return;
        }
        var ok = await App.Terracotta.JoinRoomAsync(code);
        Toast.Show(this, ok ? "正在加入房间…" : "加入失败，检查房间码", ok ? ToastKind.Info : ToastKind.Error, 4000);
        await Task.Delay(2000);
        await PollAsync();
    }

    private async Task LeaveAsync()
    {
        if (!App.Terracotta.IsRunning) return;
        var ok = await App.Terracotta.LeaveAsync();
        if (ok)
        {
            _lastCode = "";
            App.Settings.LastRoomCode = null;
            App.Settings.Save();
            Toast.Show(this, "已离开房间", ToastKind.Success);
        }
        await PollAsync();
    }
}
