using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Views.Chrome;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// AI 助手小Q。
///
/// 这里的「AI」是本地意图识别，不是联网大模型：启动器要干的事就那么几类，
/// 用关键词加正则匹配反而更快、更稳，也不需要用户去填 API Key。
/// 匹配到动作就真的去执行（装版本、装模组、启动游戏、查 Java、清缓存），
/// 匹配不到就老老实实说明能做什么，不编造。
///
/// 交互上有一条硬规则：按下发送的同一帧必须出现「正在…」的气泡，
/// 否则用户会以为是个不回话的空壳。
/// </summary>
public sealed class AssistantDialog : Window
{
    private readonly AppServices _app;
    private readonly MainWindow _shell;
    private readonly StackPanel _chat = new() { Spacing = 10 };
    private readonly TextBox _input = new() { Watermark = "说人话就行：装个 sodium / 启动游戏 / 检查 Java", MinHeight = 38 };
    private readonly ScrollViewer _scroll;
    private readonly Button _send;

    private bool _busy;
    private string _typingBase = "";
    private TextBlock? _typingLabel;
    private DispatcherTimer? _dots;
    private int _dotPhase;
    private readonly List<AssistantService.ChatTurn> _history = new();
    private readonly TextBlock _providerLabel = new() { FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush") };
    private const string FallbackMarker = "__BREEZE_LLM_FALLBACK__";

    /// <summary>
    /// 输入法是否正在组字。
    ///
    /// 踩过的坑：反射读 TextBox 内部的 PendingComposition 不可靠（成员类型随版本变，
    /// 读不到就静默返回 false，回车照样把半截拼音发出去）。
    /// Avalonia 也没有跨版本稳定的公开 API 直接查询组字状态。
    ///
    /// 现在用两条不依赖内部实现的路：
    ///   1. Key.ImeProcessed —— Avalonia 明确标记「这键被输入法吃掉」，最可靠；
    ///   2. CompositionText —— 输入法的组字缓冲区文本，通过 TextInputMethodClient 暴露。
    /// 任一条成立就认为在组字。取不到 API 时返回 false（退化成「回车即发送」），
    /// 但下面 SubmitAsync 还会再兜一层：发现输入框里是「纯拼音」就拒绝发送。
    /// </summary>
    private bool IsImeComposing()
    {
        try
        {
            var top = TopLevel.GetTopLevel(_input);
            if (top is null) return false;

            // Avalonia 的文本输入客户端挂在 TopLevel 上；属性名在不同小版本可能不同，
            // 用反射找一次并缓存，找不到就当作不支持（不抛异常）。
            var prop = top.GetType().GetProperty("TextInputMethodClient");
            if (prop?.GetValue(top) is { } client)
            {
                var comp = client.GetType().GetProperty("CompositionText");
                if (comp?.GetValue(client) is string text && !string.IsNullOrEmpty(text))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 输入框里看起来像「还没上屏的拼音」——纯 ASCII 字母且不是常见英文指令。
    /// 用于最后一道防护：即使 IME 判断失效，也不会把 "qidongyouxi" 这种半成品发出去。
    /// </summary>
    private bool LooksLikeRawPinyin(string text)
    {
        var t = text.Trim();
        if (t.Length < 2) return false;
        if (t.Any(c => c > 0x7F)) return false;          // 已含中文 → 不是拼音
        if (t.Contains(' ') || t.Contains(',') || t.Contains('.')) return false; // 多个词 → 应是正常英文

        // 全是小写字母（可带数字）→ 很可能是拼音串
        if (!t.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;

        // 常见英文/指令词白名单，避免误伤
        string[] allow =
        {
            "java", "fabric", "forge", "quilt", "neoforge", "sodium", "iris", "mod", "mods",
            "sodium", "lithium", "optifine", "help", "start", "launch", "quit", "exit",
        };
        return !allow.Contains(t.ToLowerInvariant());
    }

    public AssistantDialog(AppServices app, MainWindow shell)
    {
        _app = app;
        _shell = shell;

        Title = "AI 助手 Breeze";
        Width = 540;
        Height = 660;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Ui.Res("AppBrush");
        SystemDecorations = SystemDecorations.None;

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(0, 0, 0, 12),
        };

        var logo = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("AccentBrushSoft"),
            ClipToBounds = true,
            Child = Ui.Img("breeze.png") is { } logoBmp
                ? new Image { Source = logoBmp, Stretch = Stretch.Uniform }
                : Ui.Icon(Ico.Bot, 18, "AccentBrush"),
        };
        header.Children.Add(logo);

        var titles = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        titles.Children.Add(new TextBlock { Text = "Breeze", FontSize = 15, FontWeight = FontWeight.Bold });
        titles.Children.Add(_providerLabel);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        var settings = new Button
        {
            Classes = { "cap" },
            Content = Ui.Icon(Ico.Settings, 13, "TextSecondaryBrush"),
            Margin = new Thickness(0, 0, 6, 0),
        };
        ToolTip.SetTip(settings, "配置在线大模型");
        settings.Click += async (_, _) =>
        {
            await new AssistantSettingsDialog(_app).ShowDialog(this);
            UpdateProviderLabel();
        };
        Grid.SetColumn(settings, 2);
        header.Children.Add(settings);

        var close = new Button
        {
            Classes = { "cap", "capclose" },
            Content = Ui.Icon(Ico.WinClose, 13, "TextSecondaryBrush"),
        };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 3);
        header.Children.Add(close);

        _scroll = new ScrollViewer
        {
            Content = _chat,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, -4, 0),
            Padding = new Thickness(0, 0, 4, 0),
        };

        _send = new Button
        {
            Classes = { "primary" },
            Content = "发送",
            Padding = new Thickness(16, 8),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _send.Click += async (_, _) => await SubmitAsync();

        var inputRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        inputRow.Children.Add(_input);
        Grid.SetColumn(_send, 1);
        inputRow.Children.Add(_send);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(20, 16, 20, 16),
        };
        root.Children.Add(header);

        Grid.SetRow(_scroll, 1);
        root.Children.Add(_scroll);

        var chips = BuildChips();
        Grid.SetRow(chips, 2);
        root.Children.Add(chips);

        Grid.SetRow(inputRow, 3);
        root.Children.Add(inputRow);

        Content = root;
        if (Environment.GetEnvironmentVariable("QC_IME_NOSHELL") == "1")
            SystemDecorations = SystemDecorations.Full;
        else
            WindowFx.MakeCard(this, 15);

        _input.KeyDown += async (_, e) =>
        {
            // ImeProcessed = 这个按键已经被输入法接管（组字中按回车选词就是这么来的）。
            // 绝对不能拦，否则输入法收不到回车，拼音永远上不了屏。
            if (e.Key == Key.ImeProcessed) return;

            // 实时的组字判断：这一下回车如果是用来「选词 / 上屏」的，就交给输入法
            if (IsImeComposing()) return;

            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await SubmitAsync();
            }
        };

        // 部分输入法把上屏文本以 TextInput 投递，不走 KeyDown；这里兜住换行提交
        _input.TextInput += (_, e) =>
        {
            if (e.Text is "\r" or "\n")
            {
                e.Handled = true;
                _ = SubmitAsync();
            }
        };

        UpdateProviderLabel();
        LoadHistory();

        Opened += (_, _) => _input.Focus();
    }

    private void UpdateProviderLabel()
    {
        var provider = AssistantService.GetProvider(_app.Settings.AssistantProvider);
        var configured = AssistantService.IsConfigured(_app.Settings);
        _providerLabel.Text = provider.Key == "local"
            ? "本地指令模式 · 不联网"
            : configured
                ? $"{provider.Name} · {AssistantService.ResolveModel(_app.Settings)}"
                : $"{provider.Name} · 未配置 Key（点右上角齿轮）";
        _providerLabel.Foreground = Ui.Res(configured && provider.Key != "local" ? "TextSecondaryBrush" : "TextMutedBrush");
    }

    private void LoadHistory()
    {
        try
        {
            var store = Json.Load<AssistantChatStore>(Paths.AssistantChatFile);
            if (store is null || store.Messages.Count == 0)
            {
                Say("你好，我是 Breeze。装版本、装模组、启动游戏这些我能直接动手；" +
                    "闲聊和复杂问题可以点右上角齿轮接一个免费大模型。\n" +
                    "· 本地动作：「补前置模组」「装个 sodium」「启动游戏」「检查 Java」\n" +
                    "· 在线对话：配好模型后直接问，例如「帮我看看这个报错」", record: false);
                return;
            }
            foreach (var msg in store.Messages.TakeLast(40))
                Say(msg.Text, msg.Mine, record: false);
            if (AssistantService.IsConfigured(_app.Settings))
                _history.AddRange(store.Messages.TakeLast(20).Select(m => new AssistantService.ChatTurn(m.Mine ? "user" : "assistant", m.Text)));
        }
        catch (Exception ex)
        {
            Log.Warn("Assistant", "读取聊天记录失败：" + ex.Message);
        }
    }

    private void Persist(bool mine, string text)
    {
        try
        {
            var store = Json.Load<AssistantChatStore>(Paths.AssistantChatFile) ?? new AssistantChatStore();
            store.Messages.Add(new AssistantChatEntry { Mine = mine, Text = text });
            if (store.Messages.Count > 60) store.Messages.RemoveRange(0, store.Messages.Count - 60);
            Json.Save(Paths.AssistantChatFile, store);
        }
        catch (Exception ex)
        {
            Log.Debug("Assistant", "保存聊天记录失败：" + ex.Message);
        }
    }

    private Control BuildChips()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var text in new[] { "检查 Java", "启动游戏", "装个 sodium", "补前置模组" })
        {
            var label = text;
            var chip = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 11.5 },
                Padding = new Thickness(10, 5),
                CornerRadius = new CornerRadius(999),
                Background = Ui.Res("Panel2Brush"),
                BorderBrush = Ui.Res("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
            };
            chip.Click += async (_, _) =>
            {
                if (_busy) return;
                _input.Text = label;
                await SubmitAsync();
            };
            row.Children.Add(chip);
        }
        return row;
    }

    // ---------------------------------------------------------------- 气泡

    private void Say(string text, bool mine = false, bool record = true)
    {
        var bubble = new Border
        {
            MaxWidth = 400,
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(12),
            Background = mine ? Ui.Res("AccentBrushSoft") : Ui.Res("Panel2Brush"),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.4,   // 中文长句需要更宽松的行高
                Foreground = mine ? Ui.Res("AccentBrush") : Ui.Res("TextPrimaryBrush"),
            },
        };
        _chat.Children.Add(bubble);
        if (record)
        {
            _history.Add(new AssistantService.ChatTurn(mine ? "user" : "assistant", text));
            if (_history.Count > 30) _history.RemoveAt(0);
            Persist(mine, text);
        }
        ScrollToEnd();
    }

    /// <summary>「正在…」气泡：发送后立刻出现，三个点会动，明确告诉用户小Q 在干活。</summary>
    private Border AddTyping(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            Foreground = Ui.Res("TextSecondaryBrush"),
        };
        var bubble = new Border
        {
            MaxWidth = 400,
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = label,
        };
        _chat.Children.Add(bubble);

        _typingBase = text;
        _typingLabel = label;
        _dotPhase = 0;
        _dots?.Stop();
        _dots = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _dots.Tick += (_, _) =>
        {
            _dotPhase = (_dotPhase + 1) % 3;
            if (_typingLabel is not null)
                _typingLabel.Text = _typingBase + new string('·', _dotPhase + 1);
        };
        _dots.Start();

        ScrollToEnd();
        return bubble;
    }

    private void UpdateTyping(string text)
    {
        _typingBase = text;
        if (_typingLabel is not null) _typingLabel.Text = text;
        ScrollToEnd();
    }

    private void ScrollToEnd()
    {
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    // ---------------------------------------------------------------- 提交

    private async Task SubmitAsync()
    {
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0 || _busy) return;

        // 最后一道防护：如果输入框里是「qidongyouxi」这种未上屏的拼音，
        // 说明用户是在选词途中按了回车。这时不要发送，也不要清空，
        // 直接让输入法继续处理——否则用户会看到自己发出去一串拼音。
        if (LooksLikeRawPinyin(text))
        {
            Log.Debug("Assistant", "检测到疑似未上屏拼音，暂不发送：" + text);
            return;
        }

        _input.Text = "";
        Say(text, mine: true);

        _busy = true;
        _send.IsEnabled = false;
        var bubble = AddTyping("正在理解");

        string reply;
        try
        {
            reply = await HandleAsync(text, UpdateTyping);
            if (reply == FallbackMarker)
            {
                if (AssistantService.IsConfigured(_app.Settings))
                {
                    UpdateTyping("Breeze 正在思考");
                    reply = await ChatWithLlmAsync(text);
                }
                else
                {
                    reply = "这句我没太听懂。试试：「补前置模组」「装个 sodium」「装个 1.21.4 fabric」「检查 Java」「启动游戏」。\n" +
                            "想闲聊或问复杂问题的话，点右上角齿轮接一个免费大模型（Pollinations 不用 Key）。";
                }
            }
        }
        catch (Exception ex)
        {
            reply = "这条没做成：" + FsGuard.Explain(ex);
        }
        finally
        {
            _busy = false;
            _send.IsEnabled = true;
            _dots?.Stop();
            _dots = null;
            _typingLabel = null;
            _chat.Children.Remove(bubble);
        }

        Say(reply);
        _input.Focus();
    }

    // ---------------------------------------------------------------- 意图

    private static readonly string[] StopWords =
    {
        "帮我", "给我", "麻烦", "请", "能不能", "可以", "我想", "我要", "一下",
        "装一个", "装个", "安装", "下载", "获取", "弄个", "来一个", "来个",
        "模组", "mod", "模组包", "光影", "着色器", "资源包", "材质包", "整合包",
        "shader", "resourcepack", "modpack", "到", "进去", "里面", "吧", "啊", "呀", "呢",
    };

    private static string ExtractQuery(string text)
    {
        var s = text;
        foreach (var w in StopWords)
            s = s.Replace(w, " ", StringComparison.OrdinalIgnoreCase);
        s = Regex.Replace(s, @"[，。！？、,.!?""'（）()\[\]【】:：;；]+", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    private async Task<string> HandleAsync(string text, Action<string> status)
    {
        var t = text.ToLowerInvariant();
        var hasVerb = t.Contains("装") || t.Contains("安装") || t.Contains("下载") || t.Contains("弄") || t.Contains("来");

        // ---- 装前置（Fabric API / QSL 这一类）：必须排在普通「装模组」之前判断，
        //      否则「装个 fabric api」会先被当成关键字去搜模组，装回来一堆同名附属品。
        if (t.Contains("前置") || t.Contains("依赖") || t.Contains("fabric api") || t.Contains("fabric-api")
            || t.Contains("api") && (t.Contains("fabric") || t.Contains("装") || t.Contains("补")))
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            if (instance is null) return "还没有实例，先让我装一个版本（比如「装个 1.21.4 fabric」）。";

            if (instance.Loaders.Count == 0)
                return "当前实例是原版，没有加载器读取不了模组。先建一个 Fabric / Quilt 实例，我再帮你补前置。";

            // 说的是某个具体前置名，就只装那个
            var named = DependencyInstaller.KnownDependencies
                .FirstOrDefault(d => t.Contains(d.Slug) || t.Contains(d.DisplayName.ToLowerInvariant()));
            if (named is not null)
            {
                status($"正在安装 {named.DisplayName}");
                var outcome = await _app.Depends.InstallAsync(instance, named, false, msg => status(msg));
                return outcome.Ok
                    ? (outcome.Skipped ? $"{named.DisplayName} 早就装好了（{outcome.FileName}），没重复下载。" : outcome.Message)
                    : outcome.Message;
            }

            status("正在补齐基础前置");
            var results = await _app.Depends.InstallEssentialsAsync(instance, msg => status(msg));
            var lines = results.Select(r => (r.Ok ? "· " : "× ") + r.Message).ToList();
            await _app.Instances.ScanAsync();
            return $"{instance.LoaderText} 实例「{instance.DisplayName ?? instance.Name}」的前置检查结果：\n" +
                   string.Join("\n", lines) +
                   "\n\n还需要 Architectury / Cloth Config 这类库的话，去「实例库 → 模组 → 前置模组」里按需勾。";
        }

        // ---- 装版本（先判断，避免「装个 1.21.11 的 sodium」被误判）
        var version = Regex.Match(text, @"(?<![\d.])(\d+\.\d+(?:\.\d+)?)(?![\d.])");
        if (hasVerb && version.Success && !t.Contains("模组") && !t.Contains("光影") && !t.Contains("资源包") && !t.Contains("整合包"))
        {
            var mc = version.Groups[1].Value;
            var type = t.Contains("neoforge") ? "neoforge"
                : t.Contains("forge") ? "forge"
                : t.Contains("quilt") ? "quilt"
                : t.Contains("fabric") ? "fabric"
                : "vanilla";

            var dir = _app.CurrentGameDir;
            if (string.IsNullOrEmpty(dir)) return "现在还没绑定游戏目录，先去设置里选一个。";

            status($"正在安装 {mc}（{type}）");
            var name = await _app.Installer.InstallAsync(new VersionInstaller.InstallRequest
            {
                GameDir = dir,
                McVersion = mc,
                Type = type,
            }, msg => status(msg), CancellationToken.None);

            await _app.Instances.ScanAsync();
            _shell.Navigate(NavKey.Instances);
            return $"装好了：{name}。\n已经切到「实例库」，点一下就能启动。";
        }

        // ---- 装资源（模组 / 光影 / 资源包 / 整合包）
        if (hasVerb && (t.Contains("模组") || t.Contains("mod") || t.Contains("光影") || t.Contains("着色器")
                        || t.Contains("资源包") || t.Contains("材质包") || t.Contains("整合包")
                        || ExtractQuery(text).Length > 0))
        {
            var kind = t.Contains("光影") || t.Contains("着色器") ? "shader"
                : t.Contains("资源包") || t.Contains("材质包") ? "resourcepack"
                : t.Contains("整合包") ? "modpack"
                : "mod";

            // 「装个 sodium」这类句子：动词去掉之后剩下的就是名字
            var query = ExtractQuery(text);
            var looksLikeResource = kind != "mod"
                || t.Contains("模组") || t.Contains("mod")
                || (query.Length > 0 && !Regex.IsMatch(query, @"^\d"));

            if (looksLikeResource && !string.IsNullOrWhiteSpace(query))
            {
                var instance = _app.Instances.Instances.FirstOrDefault();
                if (instance is null) return "还没有实例，先让我装个版本（比如「装个 1.21.11 fabric」），资源才有地方放。";

                status($"正在搜索「{query}」");
                var loader = instance.Loaders.FirstOrDefault();
                var hits = await _app.Modrinth.SearchAsync(query, kind, loader, kind == "mod" ? instance.VersionId : null,
                    5, 0, "relevance", CancellationToken.None);

                if (hits.Count == 0)
                    return $"没搜到「{query}」。换个英文名会更准，比如 sodium、iris、create。";

                var hit = hits[0];
                status($"正在安装 {hit.Title}");
                var ok = await _app.Modrinth.InstallAsync(_app, hit, instance, loader,
                    kind == "mod" ? instance.VersionId : null, msg => status(msg), CancellationToken.None);

                return ok
                    ? $"装好了：{hit.Title}\n装到了「{instance.DisplayName ?? instance.Name}」。进游戏就能用。"
                    : $"{hit.Title} 没有适配 {instance.VersionId} 的版本。可以让我换个实例，或者去「资源下载」手动挑版本。";
            }
        }

        // ---- 检查 Java（缺了顺手装）
        if (t.Contains("java"))
        {
            status("正在扫描 Java");
            await _app.Java.DiscoverAsync(force: true);
            var javas = _app.Java.Cached;
            if (javas.Count > 0)
            {
                var lines = javas.Take(5).Select(j => $"· Java {j.Major} · {j.Vendor} · {j.Path}");
                return $"找到 {javas.Count} 个 Java：\n" + string.Join("\n", lines);
            }

            status("没找到 Java，正在装一个");
            var major = 21;
            var installed = await JavaInstaller.InstallAsync(major, msg => status(msg), CancellationToken.None);
            return installed is null
                ? "没找到 Java，自动下载也失败了。可以去「设置 → Java」手动指定路径。"
                : $"没找到 Java，已经下好一个 Java {major}：\n{installed}\n启动时会自动用它。";
        }

        // ---- 启动 / 结束游戏
        if (t.Contains("启动") || t.Contains("开始游戏") || t.Contains("结束游戏") || t.Contains("停游戏"))
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            if (instance is null) return "现在还没有实例，先让我装一个，比如「装个 1.21.11 fabric」。";
            status("正在准备启动");
            await _shell.ToggleGameAsync(instance);
            return _app.Launch.IsRunningInstance(instance)
                ? $"已经在跑「{instance.DisplayName ?? instance.Name}」了，要停的话跟我说「结束游戏」。"
                : $"正在启动「{instance.DisplayName ?? instance.Name}」。";
        }

        // ---- 清理缓存
        if (t.Contains("清理") || t.Contains("缓存"))
        {
            status("正在清理缓存");
            long freed = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(Paths.CacheDir, "*", SearchOption.AllDirectories))
                {
                    try { freed += new FileInfo(f).Length; File.Delete(f); } catch { }
                }
            }
            catch { }
            return $"清掉了 {freed / 1024.0 / 1024.0:0.#} MB 缓存。存档和实例一个都没动。";
        }

        // ---- 打开目录
        if (t.Contains("目录") || t.Contains("文件夹") || t.Contains("路径"))
        {
            if (t.Contains("日志")) { global::Quartzcraft.App.OpenUrl(Paths.LogsDir); return "已经打开日志目录。"; }
            global::Quartzcraft.App.OpenUrl(_app.CurrentGameDir);
            return "已经打开游戏目录：" + _app.CurrentGameDir;
        }

        // ---- 皮肤
        if (t.Contains("皮肤") || t.Contains("换肤"))
        {
            _shell.Navigate(NavKey.Skin);
            return "切到皮肤页了，左边可以拖动旋转看 3D 效果。";
        }

        // ---- 下载任务
        if (t.Contains("下载") && (t.Contains("任务") || t.Contains("进度")))
        {
            _shell.Navigate(NavKey.Tasks);
            return "切到下载任务页了。";
        }

        // ---- 帮助
        if (t.Contains("你能") || t.Contains("帮助") || t.Contains("怎么用") || t.Contains("会什么"))
            return "我能真的做事：补前置模组（Fabric API）、装模组 / 光影 / 资源包、装游戏版本、启动或结束游戏、" +
                   "检查并安装 Java、清理缓存、打开目录、切换皮肤。\n" +
                   "直接说人话就行，比如「补前置」「装个 sodium」「装个 1.21.4 fabric」「启动游戏」。";

        return FallbackMarker;
    }

    private async Task<string> ChatWithLlmAsync(string text)
    {
        var provider = AssistantService.GetProvider(_app.Settings.AssistantProvider);
        var system =
            "你是 Breeze Launcher（一个开源的 Minecraft Java 版启动器）内置的助手，名字叫 Breeze。" +
            "请用简洁、友好的中文回答。你可以解释启动器功能（实例库、资源下载、种子地图、皮肤、假人 BOT、下载任务、联机、设置），" +
            "也可以回答 Minecraft 相关问题。启动器的实际操作由「本地指令模式」执行；如果用户想执行安装、启动、检查 Java 等动作，" +
            "请提示他直接说对应指令。不要编造已经执行的操作。\n" +
            $"当前环境：数据目录 {Paths.DataDir}；游戏目录 {_app.CurrentGameDir}；实例数 {_app.Instances.Instances.Count}。" +
            $"当前模型提供方：{provider.Name}。";
        var turns = new List<AssistantService.ChatTurn> { new("system", system) };
        turns.AddRange(_history.TakeLast(16));
        if (!turns.Any(t => t.Role == "user" && t.Content == text))
            turns.Add(new AssistantService.ChatTurn("user", text));
        return await new AssistantService().ChatAsync(_app.Settings, turns);
    }

    public static async Task ShowAsync(Window owner, AppServices app)
    {
        if (owner is not MainWindow shell) return;
        var dialog = new AssistantDialog(app, shell);
        await dialog.ShowDialog(owner);
    }
}
