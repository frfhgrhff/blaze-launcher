using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 本地服务器（对应 G10）：创建 / 启停 / 实时控制台 / EULA / server.properties 编辑。
/// </summary>
public sealed class ServerPage : PageBase
{
    private readonly StackPanel _list = new() { Spacing = 8 };
    private readonly StackPanel _detail = new() { Spacing = 14 };
    private readonly Border _detailHost = new() { Classes = { "card" }, Padding = new Thickness(20) };
    // 控制台与指令框每次重建时都换成新实例：旧实例仍挂在上一轮的可视父级上，
    // 复用同一个对象再 Add 一次会抛「控件已有可视父级」。
    private TextBox _console = NewConsoleBox();
    private TextBox _command = NewCommandBox();
    private ServerEntry? _selected;
    private TextBox? _propsBox;
    private bool _busy;

    private static TextBox NewConsoleBox() => new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 300,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace"),
        FontSize = 11,
    };

    private static TextBox NewCommandBox() => new() { Watermark = "输入指令，例如 say hello / stop", MinHeight = 34 };

    public ServerPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("330,*") };
        grid.Children.Add(BuildLeft());
        var scroll = new ScrollViewer
        {
            Content = _detail,
            Padding = new Thickness(4, 4, 6, 24),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        _detailHost.Child = scroll;
        _detailHost.Margin = new Thickness(6, 8, 24, 24);
        Grid.SetColumn(_detailHost, 1);
        grid.Children.Add(_detailHost);
        Content = grid;

        App.Servers.OutputReceived += OnOutput;
        App.Servers.RunningChanged += OnRunningChanged;
    }

    public override async Task LoadAsync()
    {
        App.Servers.Discover();
        _selected ??= App.Servers.Store.Servers.FirstOrDefault();
        await RenderListAsync();
        RenderDetail();
    }

    public override void OnNavigatedAway()
    {
        App.Servers.OutputReceived -= OnOutput;
        App.Servers.RunningChanged -= OnRunningChanged;
    }

    private void OnOutput(ServerEntry entry, string line) => Dispatcher.UIThread.Post(() =>
    {
        if (_selected is null || !string.Equals(entry.Dir, _selected.Dir, StringComparison.OrdinalIgnoreCase)) return;
        AppendConsole(line);
    });

    private void OnRunningChanged(ServerEntry entry, bool running) => Dispatcher.UIThread.Post(() =>
    {
        if (_selected is not null && string.Equals(entry.Dir, _selected.Dir, StringComparison.OrdinalIgnoreCase))
            RenderDetail();
        _ = RenderListAsync();
    });

    private void AppendConsole(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        var text = _console.Text ?? "";
        var lines = text.Split('\n');
        var trimmed = lines.Length > 600 ? string.Join('\n', lines.Skip(lines.Length - 400)) : text;
        _console.Text = trimmed.Length == 0 ? line : trimmed + Environment.NewLine + line;
        _console.CaretIndex = _console.Text?.Length ?? 0;
    }

    // ---------------------------------------------------------------- 左栏

    private Control BuildLeft()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var header = new StackPanel { Spacing = 10, Margin = new Thickness(24, 8, 12, 10) };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "服务器", FontSize = 22, FontWeight = FontWeight.Bold });
        title.Children.Add(new TextBlock
        {
            Text = "为实例创建本地服务端，用陶瓦联机开给好友",
            FontSize = 12,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        header.Children.Add(title);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(Ui.Button("创建", b => _ = CreateAsync(), accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush")));
        actions.Children.Add(Ui.Button("刷新", b => _ = RefreshAsync(), icon: Ui.Icon(Ico.Refresh, 14)));
        header.Children.Add(actions);
        grid.Children.Add(header);

        var scroll = new ScrollViewer
        {
            Content = _list,
            Padding = new Thickness(24, 4, 12, 24),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        return grid;
    }

    private async Task RefreshAsync()
    {
        App.Servers.Discover();
        await RenderListAsync();
        RenderDetail();
    }

    private async Task RenderListAsync()
    {
        _list.Children.Clear();
        var servers = App.Servers.Store.Servers.ToList();
        if (servers.Count == 0)
        {
            // 左栏只有 330px，长句子会横向溢出被裁掉，这里用短文案。
            _list.Children.Add(Ui.Card(Ui.EmptyState(Ico.Server, "还没有服务端",
                "创建一个服务端后，就能在这里启动与控制台。",
                "创建服务器", b => _ = CreateAsync()), "14"));
            await Task.CompletedTask;
            return;
        }

        foreach (var entry in servers)
            _list.Children.Add(ServerCard(entry));
        await Task.CompletedTask;
    }

    private Control ServerCard(ServerEntry entry)
    {
        var running = App.Servers.IsRunning(entry);
        var selected = _selected is not null && string.Equals(_selected.Dir, entry.Dir, StringComparison.OrdinalIgnoreCase);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        grid.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(11),
            Background = running ? Ui.Res("AccentBrushSoft") : Ui.Res("Panel2Brush"),
            Child = Ui.Icon(Ico.Server, 18, running ? "AccentBrush" : "TextMutedBrush"),
        });

        var info = new StackPanel { Spacing = 3, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = $"{Label(entry.Type)} {entry.McVersion}", FontSize = 13, FontWeight = FontWeight.SemiBold });
        info.Children.Add(new TextBlock
        {
            Text = $"{entry.Instance} · 端口 {ServerService.ReadPort(entry.Dir)}",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = running ? Ui.Res("SuccessBrush") : Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(dot, 2);
        grid.Children.Add(dot);

        var card = new Border
        {
            Classes = { "card2" },
            Padding = new Thickness(10),
            Background = selected ? Ui.Res("AccentBrushSofter") : Ui.Res("Panel2Brush"),
            BorderBrush = selected ? Ui.Res("AccentBrush") : Ui.Res("BorderBrushSoft"),
            Child = grid,
        };
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            _selected = entry;
            _ = RenderListAsync();
            RenderDetail();
        };
        return card;
    }

    private static string Label(string type) => type switch
    {
        "vanilla" => "原版",
        "paper" => "Paper",
        "purpur" => "Purpur",
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "unknown" => "自定义",
        _ => type
    };

    // ---------------------------------------------------------------- 详情

    private void RenderDetail()
    {
        _detail.Children.Clear();
        if (_selected is null)
        {
            _detail.Children.Add(Ui.EmptyState(Ico.Server, "选择或创建一个服务端",
                "左侧列表里点选服务端即可查看状态、控制台与配置。"));
            return;
        }

        var entry = _selected;
        var running = App.Servers.IsRunning(entry);
        var eulaOk = entry.EulaAccepted || ServerService.ReadEula(entry);

        // 头部
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new StackPanel { Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new TextBlock { Text = $"{Label(entry.Type)} {entry.McVersion}", FontSize = 22, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(Ui.Pill(running ? "运行中" : "已停止", running ? "SuccessBrush" : "TextMutedBrush", running ? "AccentBrushSoft" : "Panel2Brush"));
        title.Children.Add(titleRow);
        var pathLine = new TextBlock
        {
            Text = $"端口 {ServerService.ReadPort(entry.Dir)} · {entry.Dir}",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(pathLine, entry.Dir);
        title.Children.Add(pathLine);
        head.Children.Add(title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (running)
        {
            buttons.Children.Add(Ui.Button("停止", _ => { App.Servers.Stop(entry); Toast.Show(this, "已发送 stop 指令", ToastKind.Info); }, icon: Ui.Icon(Ico.Power, 14)));
            buttons.Children.Add(Ui.Button("强制结束", _ => { App.Servers.Kill(entry); RenderDetail(); }, icon: Ui.Icon(Ico.Close, 14)));
        }
        else
        {
            buttons.Children.Add(Ui.Button("启动", b => _ = StartAsync(entry), accent: true, icon: Ui.Icon(Ico.Play, 14, "TextPrimaryBrush")));
        }
        var folder = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Folder, 17) };
        ToolTip.SetTip(folder, "打开服务端目录");
        folder.Click += (_, _) => global::Quartzcraft.App.OpenUrl(entry.Dir);
        buttons.Children.Add(folder);

        var more = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.More, 18) };
        more.Click += (_, _) =>
        {
            var menu = new MenuFlyout();
            var copyIp = new MenuItem { Header = "复制本机地址" };
            copyIp.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                    await cb.SetTextAsync($"127.0.0.1:{ServerService.ReadPort(entry.Dir)}");
                Toast.Show(this, "已复制 127.0.0.1:" + ServerService.ReadPort(entry.Dir), ToastKind.Success, 1600);
            };
            menu.Items.Add(copyIp);
            var openProps = new MenuItem { Header = "用文本编辑器打开 server.properties" };
            openProps.Click += (_, _) => global::Quartzcraft.App.OpenUrl(Path.Combine(entry.Dir, "server.properties"));
            menu.Items.Add(openProps);
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = "删除服务端…" };
            remove.Click += async (_, _) =>
            {
                if (!await ConfirmDialog.ShowAsync(Shell, "删除服务端", "会停止进程并删除 server 目录（含存档），确定吗？", "删除", danger: true)) return;
                App.Servers.RemoveServer(entry, deleteFiles: true);
                _selected = null;
                await RefreshAsync();
            };
            menu.Items.Add(remove);
            menu.ShowAt(more);
        };
        buttons.Children.Add(more);
        Grid.SetColumn(buttons, 1);
        head.Children.Add(buttons);
        _detail.Children.Add(head);
        _detail.Children.Add(new Border { Classes = { "hairline" } });

        // EULA
        if (!eulaOk)
        {
            var eula = new StackPanel { Spacing = 8 };
            eula.Children.Add(new TextBlock { Text = "需要先同意 Minecraft 最终用户协议", FontSize = 13.5, FontWeight = FontWeight.SemiBold });
            eula.Children.Add(new TextBlock
            {
                Text = "服务端首次启动前必须写入 eula=true。请阅读 https://aka.ms/MinecraftEULA 后再确认。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(Ui.Button("我已阅读并同意", _ =>
            {
                if (App.Servers.AcceptEula(entry, true))
                {
                    Toast.Show(this, "已写入 eula=true", ToastKind.Success);
                    RenderDetail();
                }
            }, accent: true, icon: Ui.Icon(Ico.Check, 14, "TextPrimaryBrush")));
            row.Children.Add(Ui.Button("查看协议", _ => global::Quartzcraft.App.OpenUrl("https://aka.ms/MinecraftEULA"), icon: Ui.Icon(Ico.External, 13)));
            eula.Children.Add(row);
            _detail.Children.Add(new Border
            {
                Classes = { "card2" },
                BorderBrush = Ui.Res("WarningBrush"),
                Background = Ui.Res("Panel2Brush"),
                Child = eula,
            });
        }

        // 控制台
        _console = NewConsoleBox();
        _command = NewCommandBox();
        var consoleSection = new StackPanel { Spacing = 8 };
        var consoleHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        consoleHead.Children.Add(new TextBlock { Text = "控制台", FontSize = 15, FontWeight = FontWeight.SemiBold });
        var consoleActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        consoleActions.Children.Add(Ui.Button("清屏", _ => { _console.Text = ""; }, icon: Ui.Icon(Ico.Trash, 13)));
        consoleActions.Children.Add(Ui.Button("复制全部", async _ =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(_console.Text ?? "");
            Toast.Show(this, "控制台内容已复制", ToastKind.Success, 1600);
        }, icon: Ui.Icon(Ico.Copy, 13)));
        Grid.SetColumn(consoleActions, 1);
        consoleHead.Children.Add(consoleActions);
        consoleSection.Children.Add(consoleHead);

        _console.Text = string.Join(Environment.NewLine, App.Servers.Console(entry).TakeLast(200));
        _console.CaretIndex = _console.Text?.Length ?? 0;
        consoleSection.Children.Add(_console);

        var cmdRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        cmdRow.Children.Add(_command);
        var send = Ui.Button("发送", _ => SendCommand(entry), accent: true, icon: Ui.Icon(Ico.ChevronRight, 14, "TextPrimaryBrush"));
        Grid.SetColumn(send, 1);
        send.Margin = new Thickness(8, 0, 0, 0);
        cmdRow.Children.Add(send);
        _command.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SendCommand(entry);
                e.Handled = true;
            }
        };
        consoleSection.Children.Add(cmdRow);
        consoleSection.Children.Add(new TextBlock
        {
            Text = running ? "支持所有服务端指令：say / op / whitelist / stop …" : "服务端未运行，指令会在启动后才生效。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        _detail.Children.Add(consoleSection);

        // server.properties
        _detail.Children.Add(new Border { Classes = { "hairline" } });
        var propsSection = new StackPanel { Spacing = 8 };
        var propsHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        propsHead.Children.Add(new TextBlock { Text = "server.properties", FontSize = 15, FontWeight = FontWeight.SemiBold });
        var saveProps = Ui.Button("保存配置", _ => SaveProperties(entry), accent: true, icon: Ui.Icon(Ico.Check, 13, "TextPrimaryBrush"));
        Grid.SetColumn(saveProps, 1);
        propsHead.Children.Add(saveProps);
        propsSection.Children.Add(propsHead);
        propsSection.Children.Add(new TextBlock
        {
            Text = "改动会在下次启动时生效；端口、正版验证、难度、白名单都在这里。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        var propsBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 220,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace"),
            FontSize = 11,
            Name = "PropsBox",
        };
        _propsBox = propsBox;
        var propsPath = Path.Combine(entry.Dir, "server.properties");
        try { propsBox.Text = File.Exists(propsPath) ? File.ReadAllText(propsPath) : ""; } catch { }
        propsSection.Children.Add(propsBox);
        _detail.Children.Add(propsSection);
    }

    private void SendCommand(ServerEntry entry)
    {
        var text = (_command.Text ?? "").Trim();
        if (text.Length == 0) return;
        if (!App.Servers.IsRunning(entry))
        {
            Toast.Show(this, "服务端未运行", ToastKind.Warning, 1800);
            return;
        }
        App.Servers.SendCommand(entry, text);
        _command.Text = "";
    }

    private void SaveProperties(ServerEntry entry)
    {
        var box = _propsBox;
        if (box?.Text is null) return;
        var values = new Dictionary<string, string>();
        foreach (var line in box.Text.Replace("\r", "").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var idx = trimmed.IndexOf('=');
            if (idx <= 0) continue;
            values[trimmed[..idx].Trim()] = trimmed[(idx + 1)..].Trim();
        }
        try
        {
            App.Servers.SaveProperties(entry, values);
            entry.Port = ServerService.ReadPort(entry.Dir);
            App.Servers.Save();
            Toast.Show(this, "配置已保存，重启后生效", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(this, ex.Message, ToastKind.Error);
        }
    }

    private async Task StartAsync(ServerEntry entry)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await App.Servers.StartAsync(entry);
            Toast.Show(this, "服务端已启动，首次启动需要生成世界，请耐心等待", ToastKind.Success, 5000);
            RenderDetail();
            await RenderListAsync();
        }
        catch (Exception ex)
        {
            Toast.Show(this, ex.Message, ToastKind.Error, 6000);
            Log.Error("Server", ex.ToString());
        }
        finally { _busy = false; }
    }

    private async Task CreateAsync()
    {
        if (App.Instances.Instances.Count == 0)
        {
            Toast.Show(this, "先在实例库创建一个实例", ToastKind.Warning);
            Shell.Navigate(NavKey.Instances);
            return;
        }
        var dialog = new ServerCreateDialog(App, _selected is null ? null : App.Instances.FindByName(_selected.Instance));
        var ok = await dialog.ShowDialog<bool>(Shell);
        if (!ok) return;
        _selected = dialog.Created ?? App.Servers.Store.Servers.LastOrDefault();
        await RefreshAsync();
        Toast.Show(this, "服务端创建完成", ToastKind.Success);
    }
}
