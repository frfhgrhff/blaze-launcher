using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 假人 BOT：通过 RCON 连接本地服务端，用 Carpet 的 /player 指令生成与控制假人。
/// 支持自然语言（"让 Alex 跟着我"）转成指令，后续可接入 LLM 做更复杂的编排。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "RCON 长连接在 OnNavigatedAway 里 DisposeAsync，页面生命周期由导航控制。")]
public sealed class BotPage : PageBase
{
    private readonly ComboBox _serverBox = new() { Width = 220 };
    private readonly TextBox _hostBox = new() { Text = "127.0.0.1", Width = 150 };
    private readonly TextBox _portBox = new() { Text = "25575", Width = 84 };
    private readonly TextBox _passwordBox = new() { PasswordChar = '●', Watermark = "rcon.password", Width = 200 };
    private readonly TextBlock _connState = new() { Text = "未连接", FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _botBox = new() { Width = 160, IsEditable = true };
    private readonly TextBox _nameBox = new() { Watermark = "假人名字，例如 Alex", Width = 170 };
    private readonly TextBox _targetBox = new() { Watermark = "跟随目标（玩家名）", Width = 190 };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 160,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11.5,
    };
    private readonly TextBox _nlBox = new()
    {
        Watermark = "用一句话指挥：让 Alex 跟着我 / 让 Alex 停下 / 生成假人 Steve / 攻击最近的怪",
        MinHeight = 36,
    };
    private readonly WrapPanel _botChips = new() { Orientation = Orientation.Horizontal };
    private readonly AssistantService _assistant = new();
    private RconClient? _rcon;
    private readonly List<string> _bots = new();
    private string _selfName = "";

    public BotPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        var header = new StackPanel { Spacing = 2, Margin = new Thickness(22, 8, 22, 12) };
        header.Children.Add(new TextBlock { Text = "假人 BOT", FontSize = 20, FontWeight = FontWeight.Bold });
        header.Children.Add(Ui.Wrap("用 RCON 远程控制服务端里的假人。需要服务端安装 Carpet（或 Fabric Carpet）并开启 RCON。", 12, "TextMutedBrush"));
        var llm = AssistantService.IsConfigured(App.Settings);
        header.Children.Add(new TextBlock
        {
            Text = llm
                ? $"自然语言解析：Blaze 助手 · {AssistantService.GetProvider(App.Settings.AssistantProvider).Name}"
                : "自然语言解析：本地规则（在 Blaze 助手设置里接入大模型后，可理解更复杂的指令）",
            FontSize = 11,
            Foreground = llm ? Ui.Res("AccentBrush") : Ui.Res("TextMutedBrush"),
        });
        root.Children.Add(header);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("360,*"),
            Margin = new Thickness(22, 0, 22, 12),
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // 左栏：连接 + 生成
        var left = new StackPanel { Spacing = 12 };

        var connCard = new StackPanel { Spacing = 9 };
        connCard.Children.Add(new TextBlock { Text = "服务端连接", FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        _serverBox.ItemsSource = new List<string>();
        _serverBox.SelectionChanged += (_, _) => FillFromServer();
        connCard.Children.Add(Row("服务端", _serverBox));

        var addrRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addrRow.Children.Add(_hostBox);
        addrRow.Children.Add(new TextBlock { Text = ":", VerticalAlignment = VerticalAlignment.Center });
        addrRow.Children.Add(_portBox);
        connCard.Children.Add(Row("RCON 地址", addrRow));
        connCard.Children.Add(Row("密码", _passwordBox));

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(Ui.Button("连接", _b => { _ = ConnectAsync(); }, accent: true, icon: Ui.Icon(Ico.Link, 14, "TextPrimaryBrush")));
        btnRow.Children.Add(Ui.Button("断开", _b => { _ = DisconnectAsync(); }, icon: Ui.Icon(Ico.Close, 14)));
        btnRow.Children.Add(_connState);
        connCard.Children.Add(btnRow);
        connCard.Children.Add(Ui.Wrap("在 server.properties 设置 enable-rcon=true 与 rcon.password，改完重启服务端。", 11, "TextMutedBrush"));
        left.Children.Add(Ui.Card(connCard, "14"));

        var spawnCard = new StackPanel { Spacing = 9 };
        spawnCard.Children.Add(new TextBlock { Text = "生成假人", FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameRow.Children.Add(_nameBox);
        nameRow.Children.Add(Ui.Button("生成", _b => { _ = SpawnAsync(); }, accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush")));
        spawnCard.Children.Add(nameRow);
        var targetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        targetRow.Children.Add(_targetBox);
        targetRow.Children.Add(Ui.Button("记住我", _ => RememberSelf(), icon: Ui.Icon(Ico.Users, 14)));
        spawnCard.Children.Add(targetRow);
        spawnCard.Children.Add(new TextBlock { Text = "已在线假人", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        spawnCard.Children.Add(_botChips);
        left.Children.Add(Ui.Card(spawnCard, "14"));

        left.Children.Add(Ui.Wrap("提示：假人由 Carpet 模组提供；原版服务端没有 /player 指令。联机时请确认假人名字不与他人重复。", 11.5));
        body.Children.Add(left);

        // 右栏：控制台
        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(16, 0, 0, 0) };
        var botRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        botRow.Children.Add(Ui.Icon(Ico.Bot, 16, "AccentBrush"));
        botRow.Children.Add(new TextBlock { Text = "当前假人", FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        botRow.Children.Add(_botBox);
        botRow.Children.Add(Ui.Button("踢出", _b => { _ = DespawnAsync(); }, icon: Ui.Icon(Ico.Trash, 14)));
        right.Children.Add(botRow);

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, command) in new (string, string)[]
                 {
                     ("跟随我", "follow"),
                     ("停下", "stop"),
                     ("攻击", "attack"),
                     ("持续攻击", "attack continuous"),
                     ("跳跃", "jump"),
                     ("使用", "use"),
                     ("丢物品", "drop"),
                     ("看向我", "look at"),
                 })
            actions.Children.Add(ActionChip(label, command));
        Grid.SetRow(actions, 1);
        right.Children.Add(actions);

        var logCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(12),
            Margin = new Thickness(0, 10, 0, 0),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Children =
                {
                    new TextBlock { Text = "指令日志", FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) },
                    _log,
                },
            },
        };
        Grid.SetRow(_log, 1);
        Grid.SetRow(logCard, 2);
        right.Children.Add(logCard);

        var nlRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        nlRow.Children.Add(_nlBox);
        var send = Ui.Button("执行", _b => { _ = RunNaturalAsync(); }, accent: true, icon: Ui.Icon(Ico.Sparkle, 14, "TextPrimaryBrush"));
        Grid.SetColumn(send, 1);
        nlRow.Children.Add(send);
        Grid.SetRow(nlRow, 3);
        right.Children.Add(nlRow);

        body.Children.Add(right);
        Grid.SetColumn(right, 1);

        Content = root;
    }

    private static Control Row(string label, Control control)
    {
        var panel = new StackPanel { Spacing = 3 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        panel.Children.Add(control);
        return panel;
    }

    private Button ActionChip(string label, string command)
    {
        var button = new Button
        {
            Content = label,
            Classes = { "chip" },
            Margin = new Thickness(0, 0, 6, 6),
        };
        button.Click += (s, e) => { _ = SendPlayerCommandAsync(command); };
        return button;
    }

    public override Task LoadAsync()
    {
        App.Servers.Discover();
        var servers = App.Servers.Store.Servers;
        _serverBox.ItemsSource = servers.Select(s => $"{s.Instance} · {s.McVersion}").ToList();
        if (servers.Count > 0) _serverBox.SelectedIndex = 0;
        else FillFromServer();
        Append("就绪。连接 RCON 后即可生成假人。");
        return Task.CompletedTask;
    }

    private void FillFromServer()
    {
        if (_serverBox.SelectedIndex < 0 || _serverBox.SelectedIndex >= App.Servers.Store.Servers.Count) return;
        var entry = App.Servers.Store.Servers[_serverBox.SelectedIndex];
        var props = ReadProperties(Path.Combine(entry.Dir, "server.properties"));
        _hostBox.Text = props.TryGetValue("rcon.host", out var h) && !string.IsNullOrWhiteSpace(h) ? h : "127.0.0.1";
        _portBox.Text = props.TryGetValue("rcon.port", out var p) ? p : "25575";
        _passwordBox.Text = props.TryGetValue("rcon.password", out var pw) ? pw : "";
        if (props.TryGetValue("enable-rcon", out var en) && en != "true")
            Append("注意：这个服务端的 enable-rcon 不是 true，连接会失败。");
    }

    private static Dictionary<string, string> ReadProperties(string file)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;
                result[trimmed[..eq].Trim()] = trimmed[(eq + 1)..].Trim();
            }
        }
        catch { }
        return result;
    }

    private async Task ConnectAsync()
    {
        if (!int.TryParse(_portBox.Text, out var port) || port <= 0 || port > 65535)
        {
            Toast.Show(Shell, "RCON 端口不对", ToastKind.Error);
            return;
        }
        _connState.Text = "连接中…";
        try
        {
            _rcon = new RconClient();
            await _rcon.ConnectAsync(_hostBox.Text?.Trim() ?? "127.0.0.1", port, _passwordBox.Text ?? "");
            _connState.Text = "已连接";
            _connState.Foreground = Ui.Res("AccentBrush");
            Append($"已连接 RCON {_hostBox.Text}:{port}");
            var carpet = await _rcon.SendCommandAsync("carpet");
            Append("Carpet 检测：" + (carpet.Contains("Unknown", StringComparison.OrdinalIgnoreCase) || carpet.Contains("未知", StringComparison.OrdinalIgnoreCase)
                ? "未安装或未启用（假人指令不可用）"
                : carpet.Trim()));
            await RefreshBotListAsync();
        }
        catch (Exception ex)
        {
            _connState.Text = "未连接";
            _connState.Foreground = Ui.Res("TextMutedBrush");
            Append("连接失败：" + ex.Message);
            Toast.Show(Shell, "RCON 连接失败：" + ex.Message, ToastKind.Error, 6000);
            await DisconnectAsync();
        }
    }

    private async Task DisconnectAsync()
    {
        // 走 DisposeAsync 而不是只 Disconnect：RconClient 的同步量 _gate 只有 Dispose 才释放，
        // 只断开连接的话每连一次就漏一个 SemaphoreSlim。
        if (_rcon is not null) await _rcon.DisposeAsync();
        _rcon = null;
        _connState.Text = "未连接";
        _connState.Foreground = Ui.Res("TextMutedBrush");
    }

    /// <summary>
    /// 离开页面时断开 RCON。这是长连接，不断开的话每进一次页面就多一个常驻 socket，
    /// 服务端那边也会一直挂着一个 RCON 会话。
    /// </summary>
    public override void OnNavigatedAway()
    {
        var client = _rcon;
        _rcon = null;
        // 走 AsTask()：直接用 _ = client.DisposeAsync() 会丢掉 ValueTask，
        // 释放异常没人接，属于用法错误。
        if (client is not null) _ = client.DisposeAsync().AsTask();
    }

    private async Task SpawnAsync()
    {
        var name = _nameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Toast.Show(Shell, "先填假人名字", ToastKind.Info);
            return;
        }
        if (!IsGameName(name)) name = new string(name.Where(c => c < 128 && (char.IsLetterOrDigit(c) || c == '_')).ToArray());
        if (!IsGameName(name))
        {
            Toast.Show(Shell, "假人名字只能是 1~16 位英文字母、数字或下划线", ToastKind.Error);
            return;
        }
        await ExecuteAsync($"player {name} spawn");
        if (!_bots.Contains(name, StringComparer.OrdinalIgnoreCase)) _bots.Add(name);
        RefreshBots();
        _botBox.SelectedItem = _bots.FirstOrDefault(b => b.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private async Task DespawnAsync()
    {
        var name = CurrentBot();
        if (name is null) { Toast.Show(Shell, "先选一个假人", ToastKind.Info); return; }
        await ExecuteAsync($"player {name} kill");
        _bots.RemoveAll(b => b.Equals(name, StringComparison.OrdinalIgnoreCase));
        RefreshBots();
    }

    private string? CurrentBot()
    {
        if (_botBox.SelectedItem is string s && !string.IsNullOrWhiteSpace(s)) return s.Trim();
        if (!string.IsNullOrWhiteSpace(_botBox.Text)) return _botBox.Text!.Trim();
        return _bots.FirstOrDefault();
    }

    private async Task SendPlayerCommandAsync(string command)
    {
        var name = CurrentBot();
        if (name is null) { Toast.Show(Shell, "先选一个假人", ToastKind.Info); return; }
        if (command is "follow" or "look at")
        {
            var target = string.IsNullOrWhiteSpace(_targetBox.Text) ? _selfName : _targetBox.Text!.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                Toast.Show(Shell, "填一下跟随目标（你的游戏名）", ToastKind.Info);
                return;
            }
            command += " " + target;
        }
        await ExecuteAsync($"player {name} {command}");
    }

    private async Task ExecuteAsync(string command)
    {
        if (_rcon is null || !_rcon.Connected)
        {
            Append("未连接 RCON，无法执行：" + command);
            Toast.Show(Shell, "先连接 RCON", ToastKind.Info);
            return;
        }
        try
        {
            Append("> /" + command);
            var result = await _rcon.SendCommandAsync(command);
            if (!string.IsNullOrWhiteSpace(result)) Append(result.Trim());
        }
        catch (Exception ex)
        {
            Append("执行失败：" + ex.Message);
        }
    }

    private async Task RefreshBotListAsync()
    {
        if (_rcon is null || !_rcon.Connected) return;
        try
        {
            var list = await _rcon.SendCommandAsync("list");
            Append(list.Trim());
            var idx = list.IndexOf(':');
            if (idx >= 0)
            {
                var names = list[(idx + 1)..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                foreach (var n in names)
                {
                    if (IsGameName(n) && !_bots.Contains(n, StringComparer.OrdinalIgnoreCase))
                        _bots.Add(n);
                }
                RefreshBots();
            }
        }
        catch (Exception ex)
        {
            Append("读取在线列表失败：" + ex.Message);
        }
    }

    private void RefreshBots()
    {
        _botBox.ItemsSource = null;
        _botBox.ItemsSource = _bots.ToList();
        _botChips.Children.Clear();
        if (_bots.Count == 0)
        {
            _botChips.Children.Add(new TextBlock { Text = "暂无", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
            return;
        }
        foreach (var bot in _bots)
        {
            var pill = Ui.Pill(bot, "TextPrimaryBrush", "AccentBrushSofter");
            pill.Margin = new Thickness(0, 0, 6, 6);
            pill.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            pill.PointerPressed += (_, _) => _botBox.SelectedItem = bot;
            _botChips.Children.Add(pill);
        }
    }

    private void RememberSelf()
    {
        var name = _targetBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Toast.Show(Shell, "先填你的游戏名", ToastKind.Info);
            return;
        }
        _selfName = name;
        Toast.Show(Shell, $"已记住跟随目标：{_selfName}", ToastKind.Success);
    }

    /// <summary>把一句话翻译成 /player 指令：先走本地规则，规则没命中再交给 Blaze 助手的大模型。</summary>
    private async Task RunNaturalAsync()
    {
        var text = _nlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_rcon is null || !_rcon.Connected)
        {
            Toast.Show(Shell, "先连接 RCON", ToastKind.Info);
            return;
        }

        var name = CurrentBot()
                   ?? _nameBox.Text?.Trim()
                   ?? ExtractName(text)
                   ?? "Bot";
        var lower = text.ToLowerInvariant();

        string? command = null;
        if (lower.Contains("生成") || lower.Contains("召唤") || lower.Contains("spawn"))
            command = $"player {ExtractName(text) ?? name} spawn";
        else if (lower.Contains("停下") || lower.Contains("stop") || lower.Contains("别动"))
            command = $"player {name} stop";
        else if (lower.Contains("攻击") || lower.Contains("attack"))
            command = $"player {name} attack continuous";
        else if (lower.Contains("跟随") || lower.Contains("跟着") || lower.Contains("follow"))
            command = $"player {name} follow {(!string.IsNullOrWhiteSpace(_selfName) ? _selfName : ExtractName(text) ?? name)}";
        else if (lower.Contains("跳") || lower.Contains("jump"))
            command = $"player {name} jump";
        else if (lower.Contains("丢") || lower.Contains("扔") || lower.Contains("drop"))
            command = $"player {name} drop";
        else if (lower.Contains("用") || lower.Contains("use"))
            command = $"player {name} use";
        else if (lower.Contains("踢") || lower.Contains("kill") || lower.Contains("移除"))
            command = $"player {name} kill";
        else if (lower.Contains("来") || lower.Contains("过来"))
            command = $"player {name} follow {_selfName ?? name}";

        // 本地规则只覆盖常见短句；复杂编排（多个假人、条件动作）交给已配置的大模型。
        if (command is null && AssistantService.IsConfigured(App.Settings))
        {
            Append("本地规则未命中，正在让 Blaze 助手解析…");
            try
            {
                var system = "你是 Minecraft Carpet 假人指令翻译器。把用户请求翻译成一条服务端命令，" +
                             "只输出命令本身，不要解释，不要加斜杠或代码块。格式必须是：player <假人名字> <动作>。" +
                             "动作只能是 spawn、kill、stop、follow <玩家>、attack、attack continuous、jump、use、drop、look at <玩家>。" +
                             $"当前选中的假人：{name}；跟随目标：{_selfName}；在线假人：{string.Join('、', _bots)}。";
                var reply = await _assistant.ChatAsync(App.Settings, new[]
                {
                    new AssistantService.ChatTurn("system", system),
                    new AssistantService.ChatTurn("user", text),
                });
                command = ExtractServerCommand(reply);
                if (command is null) Append("LLM 返回内容无法识别为指令：" + reply.Replace('\n', ' '));
            }
            catch (Exception ex)
            {
                Append("LLM 解析失败：" + ex.Message);
            }
        }

        if (command is null)
        {
            Append("没听懂：" + text + "。可以试试「让 Alex 跟着我」「让 Alex 停下」「生成假人 Steve」。");
            Toast.Show(Shell, "没听懂这句话", ToastKind.Info);
            return;
        }
        _nlBox.Text = "";
        Append("自然语言 → /" + command);
        await ExecuteAsync(command);
    }

    /// <summary>从模型回复里取出第一条安全命令（只接受 player 指令，避免误执行 op / stop 之类）。</summary>
    private static string? ExtractServerCommand(string reply)
    {
        foreach (var raw in reply.Replace("`", "").Split('\n'))
        {
            var line = raw.Trim().TrimStart('/').Trim();
            if (line.StartsWith("player ", StringComparison.OrdinalIgnoreCase) && line.Length <= 120)
                return line;
        }
        return null;
    }

    private static bool IsGameName(string s) =>
        s.Length is > 0 and <= 16 &&
        s.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '_')) &&
        s.Any(char.IsLetter);

    private static string? ExtractName(string text)
    {
        var token = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('，', '。', ',', '.', '：', ':', '“', '”', '"', '\''))
            .FirstOrDefault(IsGameName);
        return token;
    }

    private void Append(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        _log.Text = (_log.Text is null or "" ? "" : _log.Text + Environment.NewLine) + $"[{stamp}] {line}";
        _log.CaretIndex = _log.Text?.Length ?? 0;
    }
}
