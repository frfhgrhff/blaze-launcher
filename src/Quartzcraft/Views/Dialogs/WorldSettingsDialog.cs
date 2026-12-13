using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using KeyBindingService = Quartzcraft.Services.KeyBindings;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 世界设置（对应 G08）：三个页签分别负责
/// 1) 世界本身——名称、游戏模式、难度、作弊、种子、游戏规则，真实写 level.dat；
/// 2) 视频设置——写该实例游戏目录的 options.txt；
/// 3) 快捷键——读 options.txt 里所有 key_ 行，点击后按新键重新绑定。
/// 保存 level.dat 后会重新读取磁盘逐字段核对，失败自动回滚并报错。
/// </summary>
public sealed class WorldSettingsDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly WorldSettings _settings;
    private readonly McInstance? _instance;

    private readonly string _levelDatPath;
    private readonly string _optionsPath;
    private readonly bool _levelDatExists;

    private readonly WorldSettingsSnapshot _snapshot;
    private readonly GameOptionsDocument _options;
    private VideoOptions _video;

    private readonly Dictionary<string, string> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _originalBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _bindingTexts = new(StringComparer.Ordinal);
    private Dictionary<string, string> _originalVideo = new(StringComparer.Ordinal);
    private string? _captureId;

    // 世界页
    private readonly TextBox _nameBox;
    private readonly ComboBox _gameModeBox;
    private readonly ComboBox _difficultyBox;
    private readonly CheckBox _allowCommandsBox;
    private readonly TextBox _seedBox;

    // 规则页
    private readonly Dictionary<string, CheckBox> _ruleChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NumericUpDown> _ruleNumbers = new(StringComparer.Ordinal);

    // 视频页
    private readonly ComboBox _graphicsBox;
    private readonly NumericUpDown _renderDistanceBox;
    private readonly NumericUpDown _simulationDistanceBox;
    private readonly NumericUpDown _maxFpsBox;
    private readonly ComboBox _guiScaleBox;
    private readonly ComboBox _particlesBox;
    private readonly Slider _fovSlider;
    private readonly Slider _gammaSlider;
    private readonly TextBlock _fovText;
    private readonly TextBlock _gammaText;
    private readonly CheckBox _fullscreenBox;
    private readonly CheckBox _aoBox;
    private readonly CheckBox _entityShadowsBox;
    private readonly CheckBox _vsyncBox;
    private readonly CheckBox _bobViewBox;
    private readonly CheckBox _autoJumpBox;

    // 页签
    private readonly List<ToggleButton> _tabs = new();
    private StackPanel? _pageHost;

    public bool Saved { get; private set; }

    /// <summary>
    /// 保留原来的两参调用方式；instance 可选，用来定位该实例真实的 options.txt。
    /// 未传实例时会从存档路径反推游戏根目录（…/saves/世界 → …）。
    /// </summary>
    public WorldSettingsDialog(AppServices app, WorldSettings settings, McInstance? instance = null)
        : base("世界设置", BuildSubtitle(settings), 680)
    {
        _app = app;
        _settings = settings;
        _instance = instance;
        _levelDatPath = Path.Combine(settings.Path, "level.dat");
        _levelDatExists = File.Exists(_levelDatPath);
        _optionsPath = ResolveOptionsPath(settings.Path, instance);

        _snapshot = _levelDatExists
            ? WorldSettingsStore.Read(_levelDatPath)
            : new WorldSettingsSnapshot
            {
                LevelName = settings.Name,
                GameType = WorldService.GameModeId(settings.GameMode ?? "生存"),
                Difficulty = DifficultyIndex(settings.Difficulty),
                AllowCommands = settings.AllowCommands,
                Seed = settings.Seed,
                HasSeed = settings.Seed != 0,
            };

        _options = GameOptionsDocument.Load(_optionsPath);
        _video = VideoOptions.Read(_options);
        _originalVideo = _video.ToMap();

        foreach (var row in KeyBindingService.ReadAll(_options))
            _bindings[row.OptionKey] = row.Value;
        foreach (var (key, value) in _bindings)
            _originalBindings[key] = value;

        _nameBox = Input(_snapshot.LevelName, "世界在存档列表里显示的名字");
        _gameModeBox = new ComboBox
        {
            ItemsSource = WorldService.GameModes,
            SelectedIndex = Math.Clamp(_snapshot.GameType, 0, 3),
            MinHeight = 34,
        };
        _difficultyBox = new ComboBox
        {
            ItemsSource = WorldService.Difficulties,
            SelectedIndex = Math.Clamp(_snapshot.Difficulty, 0, 3),
            MinHeight = 34,
        };
        _allowCommandsBox = Check("允许作弊（命令方块与 /gamemode 等指令）", _snapshot.AllowCommands);
        _seedBox = Input(
            _snapshot.HasSeed ? _snapshot.Seed.ToString(CultureInfo.InvariantCulture) : "",
            "留空表示不修改种子");

        _graphicsBox = new ComboBox
        {
            ItemsSource = new[] { "流畅（0）", "高品质（1）", "极佳（2）" },
            SelectedIndex = Math.Clamp(_video.GraphicsMode, 0, 2),
            MinHeight = 34,
        };
        _renderDistanceBox = NumberBox(_video.RenderDistance, 2, 32);
        _simulationDistanceBox = NumberBox(_video.SimulationDistance, 5, 32);
        _maxFpsBox = NumberBox(_video.MaxFps, 10, 260, 10);
        _guiScaleBox = new ComboBox
        {
            ItemsSource = new[] { "自动", "1x", "2x", "3x", "4x" },
            SelectedIndex = Math.Clamp(_video.GuiScale, 0, 4),
            MinHeight = 34,
        };
        _particlesBox = new ComboBox
        {
            ItemsSource = new[] { "全部", "减少", "最少" },
            SelectedIndex = Math.Clamp(_video.Particles, 0, 2),
            MinHeight = 34,
        };

        _fovText = ValueText($"{_video.Fov:0}");
        _fovSlider = new Slider
        {
            Minimum = 30,
            Maximum = 110,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(_video.Fov, 30, 110),
            Width = 330,
        };
        _fovSlider.ValueChanged += (_, _) => _fovText.Text = $"{_fovSlider.Value:0}";

        _gammaText = ValueText($"{_video.Gamma * 100:0}%");
        _gammaSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(_video.Gamma * 100, 0, 100),
            Width = 330,
        };
        _gammaSlider.ValueChanged += (_, _) => _gammaText.Text = $"{_gammaSlider.Value:0}%";

        _fullscreenBox = Check("全屏", _video.Fullscreen);
        _aoBox = Check("平滑光照（ao）", _video.Ao);
        _entityShadowsBox = Check("实体阴影（entityShadows）", _video.EntityShadows);
        _vsyncBox = Check("垂直同步（enableVsync）", _video.Vsync);
        _bobViewBox = Check("视角摇晃（bobView）", _video.BobView);
        _autoJumpBox = Check("自动跳跃（autoJump）", _video.AutoJump);

        BuildLayout();

        AddCancel();
        AddFooter("保存", () =>
        {
            Save();
            return Task.CompletedTask;
        }, primary: true);

        // 捕获按键必须比 DialogBase 的 Esc 关闭更早处理，所以走隧道阶段。
        AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnCapturePointerPressed, RoutingStrategies.Tunnel);
    }

    private static string BuildSubtitle(WorldSettings settings) =>
        $"{settings.Name} · 直接读写存档里的 level.dat；视频与按键写入该实例的 options.txt";

    private static TextBlock ValueText(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = FontWeight.Bold,
        Foreground = Ui.Res("AccentBrush"),
        VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 46,
        TextAlignment = TextAlignment.Right,
    };

    private static NumericUpDown NumberBox(double value, double min, double max, double step = 1) => new()
    {
        Minimum = (decimal)min,
        Maximum = (decimal)max,
        Increment = (decimal)step,
        Value = (decimal)value,
        MinHeight = 34,
        Width = 160,
        FormatString = "0",
    };

    // ---------------------------------------------------------------- 布局

    private void BuildLayout()
    {
        var tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _pageHost = new StackPanel { Spacing = 12 };

        Body.Children.Add(tabBar);
        Body.Children.Add(_pageHost);

        var worldPage = BuildWorldPage();
        var rulesPage = BuildRulesPage();
        var videoPage = BuildVideoPage();
        var keysPage = BuildKeysPage();

        AddTab(tabBar, "世界", worldPage, selected: true);
        AddTab(tabBar, "游戏规则", rulesPage);
        AddTab(tabBar, "视频设置", videoPage);
        AddTab(tabBar, "快捷键", keysPage);
    }

    private void AddTab(StackPanel bar, string text, Control page, bool selected = false)
    {
        var tab = new ToggleButton
        {
            Content = text,
            Classes = { "chip" },
            FontSize = 12.5,
            MinHeight = 30,
            Padding = new Thickness(14, 5),
            IsChecked = selected,
        };
        tab.Click += (_, _) =>
        {
            // 切页签时结束正在进行的按键捕获，免得在另一个页签里误绑。
            if (_captureId is not null) CancelCapture("已取消绑定");
            ShowPage(page);
            foreach (var other in _tabs) other.IsChecked = ReferenceEquals(other, tab);
        };
        _tabs.Add(tab);
        bar.Children.Add(tab);

        if (selected) ShowPage(page);
    }

    private void ShowPage(Control page)
    {
        if (_pageHost is null) return;
        _pageHost.Children.Clear();
        _pageHost.Children.Add(page);
    }

    private Control BuildWorldPage()
    {
        var page = new StackPanel { Spacing = 12 };

        page.Children.Add(Field("世界名称", _nameBox, "游戏内显示的名字，也是存档列表标题（写入 Data.LevelName）。"));
        page.Children.Add(Field("游戏模式", _gameModeBox,
            "写入 Data.GameType；检测到玩家数据时同步更新 playerGameType，进入后立即生效。"));
        page.Children.Add(_allowCommandsBox);
        page.Children.Add(Field("种子", _seedBox));

        // 种子的说明必须是“原版机制”，不能让人误以为改完地形会重算。
        page.Children.Add(new Border
        {
            Classes = { "card2" },
            Child = new TextBlock
            {
                Text = "修改种子会写入 Data.RandomSeed（64 位整数），并同步 WorldGenSettings.seed。\n" +
                       "已经生成的区块保存在 region/*.mca 里，不会因为改种子而重写、变形或消失——" +
                       "这是原版机制：种子只决定之后新生成区块的地形。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
            },
        });

        var backupRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var backup = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(12, 7),
            Content = new TextBlock { Text = "备份 level.dat", FontSize = 12 },
        };
        backup.Click += (_, _) => BackupNow();
        backupRow.Children.Add(backup);

        var latest = LevelDatEditor.FindLatestBackup(_levelDatPath);
        var restore = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(12, 7),
            Content = new TextBlock { Text = "还原最近备份", FontSize = 12 },
            IsEnabled = latest is not null,
        };
        ToolTip.SetTip(restore, latest is null ? "还没有 level.dat 备份" : "将复制回：" + Path.GetFileName(latest));
        restore.Click += (_, _) => RestoreLatest(latest);
        backupRow.Children.Add(restore);
        page.Children.Add(backupRow);

        page.Children.Add(new TextBlock
        {
            Text = "存档文件：" + _levelDatPath,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });

        if (!_levelDatExists)
        {
            page.Children.Add(new TextBlock
            {
                Text = "找不到 level.dat：这个存档可能还没真正生成。请先进入一次世界再回来设置。",
                FontSize = 11.5,
                Foreground = Ui.Res("DangerBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
            });
        }

        return page;
    }

    private Control BuildRulesPage()
    {
        var page = new StackPanel { Spacing = 10 };
        page.Children.Add(Field("难度", _difficultyBox,
            "写入 Data.Difficulty（0 和平 / 1 简单 / 2 普通 / 3 困难）。"));

        page.Children.Add(new TextBlock
        {
            Text = $"规则容器：{_snapshot.RuleFormatName}" +
                   (_snapshot.RuleContainerPresent ? "" : "（当前存档没有规则容器，保存时会新建）"),
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
        });

        foreach (var def in GameRulesCatalog.All)
            page.Children.Add(BuildRuleRow(def));

        return page;
    }

    private Control BuildRuleRow(GameRuleDef def)
    {
        var current = _snapshot.Rules.TryGetValue(def.Id, out var raw)
            ? raw
            : WorldSettingsSnapshot.DefaultText(def);

        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = def.Label, FontSize = 12.5 });
        labels.Children.Add(new TextBlock
        {
            Text = def.Id,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 30 };
        row.Children.Add(labels);

        if (def.Kind == GameRuleKind.Bool)
        {
            var check = Check("", current.Equals("true", StringComparison.OrdinalIgnoreCase));
            _ruleChecks[def.Id] = check;
            ToolTip.SetTip(check, def.Hint);
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
        }
        else
        {
            var number = new NumericUpDown
            {
                Minimum = def.Min,
                Maximum = def.Max,
                Increment = 1,
                Value = int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? Math.Clamp(n, def.Min, def.Max)
                    : def.DefaultInt,
                MinHeight = 32,
                Width = 140,
                FormatString = "0",
                VerticalAlignment = VerticalAlignment.Center,
            };
            _ruleNumbers[def.Id] = number;
            ToolTip.SetTip(number, def.Hint);
            Grid.SetColumn(number, 1);
            row.Children.Add(number);
        }

        ToolTip.SetTip(row, def.Hint);
        return Ui.Card2(row);
    }

    private Control BuildVideoPage()
    {
        var page = new StackPanel { Spacing = 12 };

        page.Children.Add(new TextBlock
        {
            Text = (_options.ExistedAtLoad ? "options.txt：" : "options.txt（尚不存在，保存时会新建）：") + _optionsPath,
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        page.Children.Add(SectionTitle("画质"));
        page.Children.Add(Field("图像质量", _graphicsBox,
            "同时写 graphicsMode 与 fancyGraphics，兼容新旧版本。"));
        page.Children.Add(Field("渲染距离", _renderDistanceBox, "2–32 个区块；越高越吃显存。"));
        page.Children.Add(Field("模拟距离", _simulationDistanceBox, "5–32 个区块；影响实体与随机刻。"));
        page.Children.Add(Field("界面缩放", _guiScaleBox, "自动为 0；数值越大界面越大。"));
        page.Children.Add(Field("粒子效果", _particlesBox, "全部 / 减少 / 最少。"));

        page.Children.Add(SectionTitle("视角"));
        page.Children.Add(Field("视野（FOV）", new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { _fovSlider, _fovText },
        }, "30–110，只影响镜头，不改渲染距离。"));
        page.Children.Add(Field("亮度（gamma）", new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { _gammaSlider, _gammaText },
        }, "0–100，对应 options.txt 的 gamma 0.0–1.0。"));

        page.Children.Add(SectionTitle("性能与显示"));
        page.Children.Add(Field("最大帧率", _maxFpsBox, "10–260；260 表示不限制（原版写法）。"));
        var checks = new WrapPanel { Orientation = Orientation.Horizontal };
        checks.Children.Add(_fullscreenBox);
        checks.Children.Add(_aoBox);
        checks.Children.Add(_entityShadowsBox);
        checks.Children.Add(_vsyncBox);
        checks.Children.Add(_bobViewBox);
        checks.Children.Add(_autoJumpBox);
        page.Children.Add(checks);

        page.Children.Add(new TextBlock
        {
            Text = "保存时会先备份成 options.txt.bak，写回后重新读取文件逐项核对。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
        });

        return page;
    }

    private Control BuildKeysPage()
    {
        var page = new StackPanel { Spacing = 10 };

        page.Children.Add(new TextBlock
        {
            Text = "点击右侧按键，然后按下新的键盘按键（也可以按鼠标键）；Esc 取消本次绑定。\n" +
                   "同一个按键重复绑定时，原功能会自动解绑，和游戏内行为一致。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
        });

        page.Children.Add(new TextBlock
        {
            Text = "options.txt：" + _optionsPath,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        foreach (var row in KeyBindingService.ReadAll(_options))
        {
            var value = _bindings.TryGetValue(row.OptionKey, out var current) ? current : row.Value;
            var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = row.Label, FontSize = 12.5 });
            label.Children.Add(new TextBlock
            {
                Text = row.OptionKey,
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
            });

            var valueText = new TextBlock
            {
                Text = KeyBindingService.Pretty(value),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            _bindingTexts[row.OptionKey] = valueText;

            var button = new Button
            {
                Classes = { "ghost" },
                Padding = new Thickness(10, 5),
                MinWidth = 150,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = valueText,
            };
            ToolTip.SetTip(button, "点击后按下新按键");
            button.Click += (_, _) => BeginCapture(row.OptionKey);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 30 };
            grid.Children.Add(label);
            Grid.SetColumn(button, 1);
            grid.Children.Add(button);
            page.Children.Add(Ui.Card2(grid));
        }

        return page;
    }

    // ---------------------------------------------------------------- 按键捕获

    private void BeginCapture(string optionKey)
    {
        if (_captureId is not null) EndCaptureVisuals();

        _captureId = optionKey;
        if (_bindingTexts.TryGetValue(optionKey, out var text))
        {
            text.Text = "按下新的按键…";
            text.Foreground = Ui.Res("AccentBrush");
        }
        SetStatus($"正在绑定「{KeyBindingService.LabelFor(optionKey)}」：按键盘或鼠标键，Esc 取消。");
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_captureId is null) return;

        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            CancelCapture("已取消绑定");
            return;
        }

        var glfw = ToGlfwKey(e.Key);
        if (glfw is null)
        {
            SetStatus("这个键无法映射成 Minecraft 的按键名，请换一个键（Esc 取消）。");
            return;
        }
        ApplyCapture(glfw);
    }

    private void OnCapturePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_captureId is null) return;

        var value = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => "key.mouse.left",
            PointerUpdateKind.RightButtonPressed => "key.mouse.right",
            PointerUpdateKind.MiddleButtonPressed => "key.mouse.middle",
            PointerUpdateKind.XButton1Pressed => "key.mouse.3",
            PointerUpdateKind.XButton2Pressed => "key.mouse.4",
            _ => null,
        };
        if (value is null) return;

        e.Handled = true;
        ApplyCapture(value);
    }

    private void ApplyCapture(string glfwName)
    {
        if (_captureId is null) return;
        var id = _captureId;

        // 同一个键只允许绑一个功能：后绑的生效，先绑的置为未绑定（原版行为）。
        var conflict = _bindings
            .FirstOrDefault(kv => kv.Key != id &&
                                  KeyBindingService.Normalize(kv.Value) == KeyBindingService.Normalize(glfwName))
            .Key;
        if (conflict is not null)
        {
            _bindings[conflict] = KeyBindingService.Unknown;
            if (_bindingTexts.TryGetValue(conflict, out var other))
                other.Text = KeyBindingService.Pretty(KeyBindingService.Unknown);
        }

        _bindings[id] = glfwName;
        if (_bindingTexts.TryGetValue(id, out var text))
        {
            text.Text = KeyBindingService.Pretty(glfwName);
            text.ClearValue(TextBlock.ForegroundProperty);
        }

        _captureId = null;
        SetStatus(conflict is null
            ? $"已绑定为 {KeyBindingService.Pretty(glfwName)}，点「保存」写入 options.txt。"
            : $"已绑定为 {KeyBindingService.Pretty(glfwName)}；「{KeyBindingService.LabelFor(conflict)}」已解绑。");
    }

    private void CancelCapture(string message)
    {
        if (_captureId is not null && _bindingTexts.TryGetValue(_captureId, out var text))
        {
            text.Text = KeyBindingService.Pretty(_bindings.TryGetValue(_captureId, out var value) ? value : null);
            text.ClearValue(TextBlock.ForegroundProperty);
        }
        _captureId = null;
        SetStatus(message);
    }

    private void EndCaptureVisuals()
    {
        if (_captureId is null) return;
        if (_bindingTexts.TryGetValue(_captureId, out var text))
        {
            text.Text = KeyBindingService.Pretty(_bindings.TryGetValue(_captureId, out var value) ? value : null);
            text.ClearValue(TextBlock.ForegroundProperty);
        }
        _captureId = null;
    }

    /// <summary>Avalonia 的 Key → Minecraft/GLFW 在 options.txt 里使用的名称。</summary>
    private static string? ToGlfwKey(Key key)
    {
        var name = key.ToString();

        // 字母、数字、小键盘、功能键用名字判断，不依赖枚举值是否连续。
        if (name.Length == 1 && name[0] is >= 'A' and <= 'Z')
            return "key.keyboard." + char.ToLowerInvariant(name[0]);
        if (name.Length == 2 && name[0] == 'D' && char.IsDigit(name[1]))
            return "key.keyboard." + name[1];
        if (name.StartsWith("NumPad", StringComparison.Ordinal) &&
            int.TryParse(name[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var numPad))
            return "key.keyboard.kp." + numPad;
        if (name.Length > 1 && name[0] == 'F' &&
            int.TryParse(name[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fn) &&
            fn is >= 1 and <= 24)
            return "key.keyboard.f" + fn;

        return key switch
        {
            Key.Space => "key.keyboard.space",
            Key.Escape => "key.keyboard.escape",
            Key.Enter => "key.keyboard.enter",
            Key.Tab => "key.keyboard.tab",
            Key.Back => "key.keyboard.backspace",
            Key.Delete => "key.keyboard.delete",
            Key.Insert => "key.keyboard.insert",
            Key.Home => "key.keyboard.home",
            Key.End => "key.keyboard.end",
            Key.PageUp => "key.keyboard.page.up",
            Key.PageDown => "key.keyboard.page.down",
            Key.Up => "key.keyboard.up",
            Key.Down => "key.keyboard.down",
            Key.Left => "key.keyboard.left",
            Key.Right => "key.keyboard.right",
            Key.LeftShift => "key.keyboard.left.shift",
            Key.RightShift => "key.keyboard.right.shift",
            Key.LeftCtrl => "key.keyboard.left.control",
            Key.RightCtrl => "key.keyboard.right.control",
            Key.LeftAlt => "key.keyboard.left.alt",
            Key.RightAlt => "key.keyboard.right.alt",
            Key.LWin => "key.keyboard.left.super",
            Key.RWin => "key.keyboard.right.super",
            Key.CapsLock => "key.keyboard.caps.lock",
            Key.Scroll => "key.keyboard.scroll.lock",
            Key.NumLock => "key.keyboard.num.lock",
            Key.PrintScreen => "key.keyboard.print.screen",
            Key.Pause => "key.keyboard.pause",
            Key.Apps => "key.keyboard.menu",
            Key.OemPlus => "key.keyboard.equal",
            Key.OemMinus => "key.keyboard.minus",
            Key.OemComma => "key.keyboard.comma",
            Key.OemPeriod => "key.keyboard.period",
            Key.OemSemicolon => "key.keyboard.semicolon",
            Key.OemQuestion => "key.keyboard.slash",
            Key.OemTilde => "key.keyboard.grave",
            Key.OemOpenBrackets => "key.keyboard.left.bracket",
            Key.OemPipe => "key.keyboard.backslash",
            Key.OemCloseBrackets => "key.keyboard.right.bracket",
            Key.OemQuotes => "key.keyboard.apostrophe",
            Key.Decimal => "key.keyboard.kp.decimal",
            Key.Divide => "key.keyboard.kp.divide",
            Key.Multiply => "key.keyboard.kp.multiply",
            Key.Subtract => "key.keyboard.kp.subtract",
            Key.Add => "key.keyboard.kp.add",
            _ => null,
        };
    }

    // ---------------------------------------------------------------- 保存

    private void Save()
    {
        if (!_levelDatExists)
        {
            SetStatus("找不到 level.dat，无法保存世界设置");
            return;
        }
        if (string.IsNullOrWhiteSpace(_nameBox.Text))
        {
            SetStatus("世界名称不能为空");
            return;
        }

        long? seed = null;
        var seedText = (_seedBox.Text ?? "").Trim();
        if (seedText.Length > 0)
        {
            if (!long.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeed))
            {
                SetStatus("种子必须是 64 位整数（可以为负数）；留空表示不修改");
                return;
            }
            seed = parsedSeed;
        }

        var gameType = Math.Clamp(_gameModeBox.SelectedIndex >= 0 ? _gameModeBox.SelectedIndex : _snapshot.GameType, 0, 3);
        var difficulty = Math.Clamp(_difficultyBox.SelectedIndex >= 0 ? _difficultyBox.SelectedIndex : _snapshot.Difficulty, 0, 3);

        var request = new WorldEditRequest
        {
            LevelName = _nameBox.Text!.Trim(),
            GameType = gameType,
            Difficulty = difficulty,
            AllowCommands = _allowCommandsBox.IsChecked == true,
            Seed = seed,
            Rules = CollectRules(),
        };

        WorldSaveResult levelResult;
        try
        {
            levelResult = WorldSettingsStore.Apply(_levelDatPath, request);
        }
        catch (WorldSaveVerificationException ex)
        {
            SetStatus(ex.Message);
            return;
        }
        catch (Exception ex)
        {
            SetStatus("保存 level.dat 失败：" + ex.Message);
            return;
        }

        // 先更新内存里的设置对象，再写 options（失败时也保证下次打开显示最新世界信息）。
        _settings.Name = request.LevelName!;
        _settings.GameMode = WorldService.GameModes[gameType];
        _settings.Difficulty = WorldService.Difficulties[difficulty];
        _settings.AllowCommands = request.AllowCommands!.Value;
        _settings.Seed = seed ?? _snapshot.Seed;

        try
        {
            SaveOptionsIfChanged();
        }
        catch (Exception ex)
        {
            SetStatus($"level.dat 已保存（{levelResult.PassedCount} 项校验通过），但 options.txt 写入失败：" + ex.Message);
            // 世界设置已经生效，不能让用户以为整次保存失败；保持窗口打开便于重试。
            Saved = true;
            return;
        }

        Saved = true;
        Close(true);
    }

    private Dictionary<string, string> CollectRules()
    {
        var rules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var def in GameRulesCatalog.All)
        {
            if (def.Kind == GameRuleKind.Bool)
            {
                var value = _ruleChecks.TryGetValue(def.Id, out var check) && check.IsChecked == true;
                rules[def.Id] = value ? "true" : "false";
            }
            else
            {
                var number = _ruleNumbers.TryGetValue(def.Id, out var box)
                    ? (int)(box.Value ?? def.DefaultInt)
                    : def.DefaultInt;
                rules[def.Id] = Math.Clamp(number, def.Min, def.Max).ToString(CultureInfo.InvariantCulture);
            }
        }
        return rules;
    }

    private VideoOptions CollectVideo() => new()
    {
        GraphicsMode = Math.Clamp(_graphicsBox.SelectedIndex, 0, 2),
        RenderDistance = (int)(_renderDistanceBox.Value ?? 12),
        SimulationDistance = (int)(_simulationDistanceBox.Value ?? 12),
        GuiScale = Math.Clamp(_guiScaleBox.SelectedIndex, 0, 4),
        Particles = Math.Clamp(_particlesBox.SelectedIndex, 0, 2),
        Fov = _fovSlider.Value,
        Gamma = _gammaSlider.Value / 100.0,
        MaxFps = (int)(_maxFpsBox.Value ?? 120),
        Fullscreen = _fullscreenBox.IsChecked == true,
        Ao = _aoBox.IsChecked == true,
        EntityShadows = _entityShadowsBox.IsChecked == true,
        Vsync = _vsyncBox.IsChecked == true,
        BobView = _bobViewBox.IsChecked == true,
        AutoJump = _autoJumpBox.IsChecked == true,
    };

    private void SaveOptionsIfChanged()
    {
        var video = CollectVideo();
        var videoMap = video.ToMap();
        var videoChanged = videoMap.Any(kv =>
            !_originalVideo.TryGetValue(kv.Key, out var old) || !string.Equals(old, kv.Value, StringComparison.Ordinal));

        var bindingChanged = _bindings.Any(kv =>
                                  !_originalBindings.TryGetValue(kv.Key, out var old) ||
                                  !string.Equals(old, kv.Value, StringComparison.Ordinal)) ||
                              _originalBindings.Keys.Any(key => !_bindings.ContainsKey(key));

        if (!videoChanged && !bindingChanged) return;

        if (videoChanged)
        {
            video.ApplyTo(_options);
            _video = video;
        }
        if (bindingChanged)
        {
            foreach (var (key, value) in _bindings)
                _options.Set(key, value);
        }

        var result = _options.Save();

        _originalVideo = videoMap;
        _originalBindings.Clear();
        foreach (var (key, value) in _bindings) _originalBindings[key] = value;

        Log.Info("World", $"options.txt 已保存，{result.Checks.Count} 项校验通过");
    }

    // ---------------------------------------------------------------- 备份 / 路径

    private void BackupNow()
    {
        try
        {
            var backup = LevelDatEditor.CreateBackup(_levelDatPath);
            SetStatus("已备份：" + Path.GetFileName(backup));
        }
        catch (Exception ex)
        {
            SetStatus("备份失败：" + ex.Message);
        }
    }

    private void RestoreLatest(string? backup)
    {
        if (backup is null) return;
        try
        {
            File.Copy(backup, _levelDatPath, overwrite: true);
            Log.Info("World", $"已还原 {Path.GetFileName(backup)} → {_levelDatPath}");
            Saved = true;
            Close(true);
        }
        catch (Exception ex)
        {
            SetStatus("还原失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 定位该存档对应的 options.txt：优先用实例真实运行目录（--gameDir），
    /// 其次实例目录；没有实例时从 …/saves/世界 反推 …/options.txt。
    /// </summary>
    private static string ResolveOptionsPath(string worldDir, McInstance? instance)
    {
        if (instance is not null)
        {
            var content = Path.Combine(instance.ContentRoot, "options.txt");
            if (File.Exists(content)) return content;
            var instanceDir = Path.Combine(instance.Dir, "options.txt");
            if (File.Exists(instanceDir)) return instanceDir;
            return content;
        }

        try
        {
            var normalized = worldDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var savesDir = Path.GetDirectoryName(normalized);
            var gameDir = savesDir is null ? null : Path.GetDirectoryName(savesDir);
            if (gameDir is not null &&
                string.Equals(Path.GetFileName(savesDir), "saves", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(gameDir, "options.txt");
        }
        catch
        {
            // 路径不规整就退回存档目录，至少不会写到别人的目录里。
        }

        return Path.Combine(worldDir, "options.txt");
    }

    private static int DifficultyIndex(string? difficulty) => difficulty switch
    {
        "和平" => 0,
        "简单" => 1,
        "困难" => 3,
        _ => 2,
    };
}
