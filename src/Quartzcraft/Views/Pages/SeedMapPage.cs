using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 种子地图（基于 cubiomes 的精确世界生成）。
///
/// 和旧版的区别：旧版拿种子哈希拼一张「看着像地形」的示意图，海岸线、村庄位置全是假的。
/// 现在直接调 cubiomes —— 和游戏内同一套生物群系算法，所以能真的按坐标找群系、找结构、找要塞。
/// </summary>
public sealed class SeedMapPage : PageBase
{
    /// <summary>一次渲染的格子数（256×256 在 0.3 秒内算完，够看清结构分布）。</summary>
    private const int Cells = 256;

    private static readonly int[] ZoomLevels = { 1, 4, 16, 64, 256 };
    private static readonly string[] ZoomLabels = { "1:1（细看）", "1:4", "1:16（推荐）", "1:64", "1:256（全局）" };
    private static readonly string[] DimLabels = { "主世界", "下界", "末地" };
    private static readonly int[] DimValues = { 0, -1, 1 };

    // ------------------------------------------------------------------ 状态

    private long _seed;
    private int _mc;
    private int _dim;
    private int _zoomIndex = 2;
    private int _centerX, _centerZ;
    private bool _centerSet;

    private int[]? _grid;
    private int _gridLeft, _gridTop, _gridScale = 16;
    private List<SeedMapNative.StructureHit> _structures = new();
    private (int X, int Z)? _spawn;

    private bool _showStructures = true;
    private bool _showSpawn = true;
    private bool _showChunkGrid = true;
    private bool _largeBiomes;

    private int _epoch;
    private bool _rendering;
    private bool _renderAgain;
    private DispatcherTimer? _debounce;

    private List<McInstance> _instances = new();
    private List<WorldService.WorldInfo> _worlds = new();

    // ------------------------------------------------------------------ 控件

    private readonly ComboBox _instanceBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
        PlaceholderText = "选择实例",
    };
    private readonly ComboBox _worldBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
        PlaceholderText = "选择存档",
    };
    private readonly TextBox _seedBox = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
        FontSize = 12.5,
        MinHeight = 32,
        Watermark = "输入世界种子",
    };
    private readonly ComboBox _versionBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
    private readonly ComboBox _zoomBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
    private readonly TextBox _xBox = new() { Width = 86, MinHeight = 30, FontSize = 12, Watermark = "X" };
    private readonly TextBox _zBox = new() { Width = 86, MinHeight = 30, FontSize = 12, Watermark = "Z" };

    private readonly List<ToggleButton> _dimButtons = new();
    private readonly StackPanel _legend = new() { Spacing = 4 };
    /// <summary>版本超出 cubiomes 支持范围时的警告文案（null = 无警告）。</summary>
    private string? _versionWarning;
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Border _mapHost;
    private readonly Border _loadingVeil;
    private readonly TextBlock _coordReadout = new()
    {
        FontSize = 11.5,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
        Foreground = Brushes.White,
    };
    private readonly TextBlock _scaleReadout = new() { FontSize = 11, Foreground = Brushes.White };

    // 拖拽
    private Point? _dragOrigin;
    private int _dragCenterX, _dragCenterZ;
    private readonly TranslateTransform _dragOffset = new();

    public SeedMapPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _mapHost = BuildMapHost(out _loadingVeil);
        Content = BuildRoot();
        WireEvents();
    }

    // ------------------------------------------------------------------ 布局

    private Control BuildRoot()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };

        // 顶部
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(22, 8, 22, 12),
        };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "种子地图", FontSize = 20, FontWeight = FontWeight.Bold });
        title.Children.Add(Ui.Wrap("按游戏真实算法生成，群系边界与结构位置和进入游戏后一致。", 12, "TextMutedBrush"));
        header.Children.Add(title);

        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerRight.Children.Add(Badge(SeedMapNative.Available ? "cubiomes 已就绪" : "原生库缺失",
            SeedMapNative.Available));
        headerRight.Children.Add(Ui.Button("在 Chunkbase 打开", _ => OpenOnline(), icon: Ui.Icon(Ico.Link, 14)));
        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerRight);
        root.Children.Add(header);

        // 主体
        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("288,*"),
            ColumnSpacing = 14,
            Margin = new Thickness(22, 0, 22, 22),
        };
        Grid.SetRow(body, 1);

        var leftScroll = new ScrollViewer
        {
            Content = BuildSidePanel(),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        body.Children.Add(leftScroll);

        Grid.SetColumn(_mapHost, 1);
        body.Children.Add(_mapHost);

        root.Children.Add(body);
        return root;
    }

    private Control BuildSidePanel()
    {
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 6, 0) };

        // ---- 世界
        var world = new StackPanel { Spacing = 8 };
        world.Children.Add(Section("存档"));
        world.Children.Add(Label("实例"));
        world.Children.Add(_instanceBox);
        world.Children.Add(Label("世界"));
        world.Children.Add(_worldBox);
        world.Children.Add(Ui.Hairline());

        world.Children.Add(Label("种子"));
        var seedRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        seedRow.Children.Add(_seedBox);
        var copy = Ui.Button("复制", _ => CopySeed(), icon: Ui.Icon(Ico.Copy, 13));
        copy.FontSize = 11.5;
        Grid.SetColumn(copy, 1);
        seedRow.Children.Add(copy);
        world.Children.Add(seedRow);

        var seedActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var roll = Ui.Button("随机", _ => RollRandom(), icon: Ui.Icon(Ico.Refresh, 13));
        roll.FontSize = 11.5;
        roll.Padding = new Thickness(10, 5);
        seedActions.Children.Add(roll);
        var import = Ui.Button("导入存档文件夹…", _b => { _ = ImportFolderAsync(); }, icon: Ui.Icon(Ico.Folder, 13));
        import.FontSize = 11.5;
        import.Padding = new Thickness(10, 5);
        seedActions.Children.Add(import);
        world.Children.Add(seedActions);
        world.Children.Add(Ui.Hairline());

        world.Children.Add(Label("Minecraft 版本"));
        world.Children.Add(_versionBox);
        world.Children.Add(Ui.Wrap("cubiomes 只跟踪每个大版本的最新补丁，选最接近的即可。", 10.5, "TextMutedBrush"));
        panel.Children.Add(Ui.Card(world, "14"));

        // ---- 视图
        var view = new StackPanel { Spacing = 8 };
        view.Children.Add(Section("视图"));

        view.Children.Add(Label("维度"));
        var dims = new UniformGrid { Columns = 3, Height = 30 };
        for (var i = 0; i < DimLabels.Length; i++)
        {
            var dim = DimValues[i];
            var btn = new ToggleButton
            {
                Content = new TextBlock { Text = DimLabels[i], FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(i == 0 ? 0 : 3, 0, i == 2 ? 0 : 3, 0),
                IsChecked = i == 0,
            };
            btn.Click += (_, _) => SetDimension(dim);
            _dimButtons.Add(btn);
            dims.Children.Add(btn);
        }
        view.Children.Add(dims);

        view.Children.Add(Label("缩放"));
        view.Children.Add(_zoomBox);

        view.Children.Add(Label("跳转到坐标"));
        var jump = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 6 };
        jump.Children.Add(_xBox);
        Grid.SetColumn(_zBox, 1);
        jump.Children.Add(_zBox);
        var go = Ui.Button("前往", _ => JumpTo());
        go.FontSize = 11.5;
        go.Padding = new Thickness(10, 5);
        Grid.SetColumn(go, 2);
        jump.Children.Add(go);
        view.Children.Add(jump);

        view.Children.Add(Ui.Hairline());
        view.Children.Add(Check("显示结构", _showStructures, v => { _showStructures = v; ScheduleRender(); }));
        view.Children.Add(Check("显示区块网格", _showChunkGrid, v => { _showChunkGrid = v; ScheduleRender(); }));
        view.Children.Add(Check("标记出生点", _showSpawn, v => { _showSpawn = v; ScheduleRender(); }));
        view.Children.Add(Check("巨型生物群系世界", _largeBiomes, v => { _largeBiomes = v; ScheduleRender(); }));
        view.Children.Add(Ui.Wrap("拖拽平移 · 滚轮缩放 · 双击回到出生点", 10.5, "TextMutedBrush"));
        panel.Children.Add(Ui.Card(view, "14"));

        // ---- 图例
        var legendCard = new StackPanel { Spacing = 6 };
        legendCard.Children.Add(Section("图例"));
        legendCard.Children.Add(_legend);
        panel.Children.Add(Ui.Card(legendCard, "14"));

        panel.Children.Add(_status);
        return panel;
    }

    private Border BuildMapHost(out Border veil)
    {
        var inner = new Grid();
        inner.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0E1116")),
        });
        inner.Children.Add(_image);

        // 左上：坐标 + 群系
        var readout = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B3000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 5),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = _coordReadout,
            IsHitTestVisible = false,
        };
        inner.Children.Add(readout);

        // 右上：缩放级别
        var scalePill = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B3000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 5),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = _scaleReadout,
            IsHitTestVisible = false,
        };
        inner.Children.Add(scalePill);

        // 右下：操作提示
        var hint = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#99000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 5),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "滚轮缩放 · 拖拽平移",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse("#B0FFFFFF")),
            },
        };
        inner.Children.Add(hint);

        // 加载遮罩
        veil = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#66000000")),
            IsVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new ProgressBar { IsIndeterminate = true, Width = 120, Height = 4 },
                    new TextBlock
                    {
                        Text = "正在生成世界…",
                        FontSize = 11.5,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
            },
        };
        inner.Children.Add(veil);

        return new Border
        {
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#0E1116")),
            Child = inner,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
    }

    private void WireEvents()
    {
        _instanceBox.SelectionChanged += (_, _) => LoadWorlds();
        _worldBox.SelectionChanged += (_, _) => ApplyWorld();
        _versionBox.SelectionChanged += (_, _) =>
        {
            if (_versionBox.SelectedIndex >= 0 && _versionBox.SelectedIndex < SeedMapNative.Versions.Count)
            {
                _mc = SeedMapNative.Versions[_versionBox.SelectedIndex].Mc;
                ResetCenter();
                ScheduleRender();
            }
        };
        _zoomBox.SelectionChanged += (_, _) =>
        {
            if (_zoomBox.SelectedIndex >= 0 && _zoomBox.SelectedIndex != _zoomIndex)
            {
                _zoomIndex = _zoomBox.SelectedIndex;
                ScheduleRender(0);
            }
        };
        _seedBox.TextChanged += (_, _) =>
        {
            if (!long.TryParse((_seedBox.Text ?? "").Trim(), out var seed)) return;
            if (seed == _seed) return;
            _seed = seed;
            ScheduleRender(260);
        };
        _seedBox.LostFocus += (_, _) => NormalizeSeedText();

        _mapHost.PointerPressed += OnMapPressed;
        _mapHost.PointerMoved += OnMapMoved;
        _mapHost.PointerReleased += OnMapReleased;
        _mapHost.PointerWheelChanged += OnMapWheel;
        _mapHost.DoubleTapped += (_, _) =>
        {
            if (_spawn is { } sp) { _centerX = sp.X; _centerZ = sp.Z; ScheduleRender(0); }
        };
    }

    // ------------------------------------------------------------------ 生命周期

    public override async Task LoadAsync()
    {
        _zoomBox.ItemsSource = ZoomLabels.ToList();
        _zoomBox.SelectedIndex = _zoomIndex;

        if (!SeedMapNative.Available)
        {
            _status.Text = "cubiomes.dll 未加载：" + (SeedMapNative.Error ?? "文件缺失") +
                           "\n请确认 cubiomes.dll 与 BlazeLauncher.exe 在同一目录。";
        }
        else
        {
            _versionBox.ItemsSource = SeedMapNative.Versions.Select(v => v.Name).ToList();
            var defaultIndex = IndexOfVersion(_seed == 0 ? "1.21" : _seed.ToString());
            _versionBox.SelectedIndex = Math.Max(0, Math.Min(SeedMapNative.Versions.Count - 1,
                _mc != 0 ? FindMcIndex(_mc) : defaultIndex));
        }

        try
        {
            _instances = await App.Instances.ScanAsync();
            _instanceBox.ItemsSource = _instances.Select(i => i.DisplayName ?? i.Name).ToList();
            if (_instances.Count > 0) _instanceBox.SelectedIndex = 0;
            else _status.Text = "还没有实例，可以直接输入种子或用「导入存档文件夹」。";
        }
        catch (Exception ex)
        {
            _status.Text = "扫描实例失败：" + ex.Message;
        }

        if (_seed == 0)
        {
            _seed = 1234567890;
            _seedBox.Text = _seed.ToString();
        }
        ResetCenter();
        await RenderAsync();

        // 开发验证：QC_SEEDMAP_SHOTS=<目录> 会把各个维度 / 缩放 / 图层的画面
        // 渲染成 PNG。自动化点击在部分机器上会被 UIPI 拦掉，直接离屏渲染更可靠。
        if (Environment.GetEnvironmentVariable("QC_SEEDMAP_SHOTS") is { Length: > 0 } shotDir)
            await CaptureShotsAsync(shotDir);
    }

    /// <summary>把页面在各状态下渲染成 PNG（仅用于开发验证，不影响正常使用）。</summary>
    public async Task CaptureShotsAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);

        await WaitIdleAsync();
        await SnapAsync(dir, "01-overworld-zoom16", force: true);

        SetDimension(-1);
        await WaitIdleAsync();
        await SnapAsync(dir, "02-nether");

        SetDimension(1);
        await WaitIdleAsync();
        await SnapAsync(dir, "03-end");

        SetDimension(0);
        await WaitIdleAsync();
        await SnapAsync(dir, "04-overworld-again");

        _zoomIndex = 0;
        _zoomBox.SelectedIndex = 0;
        await WaitIdleAsync();
        await RenderAsync();
        await WaitIdleAsync();
        await SnapAsync(dir, "05-zoom-1");

        _zoomIndex = 4;
        _zoomBox.SelectedIndex = 4;
        await WaitIdleAsync();
        await RenderAsync();
        await WaitIdleAsync();
        await SnapAsync(dir, "06-zoom-256");

        _zoomIndex = 2;
        _zoomBox.SelectedIndex = 2;
        _showStructures = false;
        await RenderAsync();
        await WaitIdleAsync();
        await SnapAsync(dir, "07-no-structures");

        _showStructures = true;
        if (_spawn is { } sp)
        {
            _centerX = sp.X;
            _centerZ = sp.Z;
        }
        await RenderAsync();
        await WaitIdleAsync();
        await SnapAsync(dir, "08-spawn-view");

        Log.Info("SeedMap", $"演示截图完成：{dir}");
    }

    private async Task SnapAsync(string dir, string name, bool force = false)
    {
        // RenderAsync 在并发时会直接 return（把新请求标记成 renderAgain），
        // 所以这里必须等它真的跑完，否则截到的还是上一步的画面。
        if (force) await RenderAsync();
        await WaitIdleAsync();
        await Task.Delay(280);

        var width = (int)Math.Round(Bounds.Width);
        var height = (int)Math.Round(Bounds.Height);
        if (width < 10 || height < 10) { width = 1000; height = 700; }

        try
        {
            using var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            rtb.Render(this);
            rtb.Save(System.IO.Path.Combine(dir, name + ".png"));
            Log.Info("SeedMap", $"{name}: 维度 {_dim} / 1:{_gridScale}，结构 {_structures.Count} 个，群系 {(_grid is null ? 0 : _grid.Distinct().Count())} 种");
        }
        catch (Exception ex)
        {
            Log.Warn("SeedMap", $"截图失败 {name}：{ex.Message}");
        }
    }

    private async Task WaitIdleAsync()
    {
        // 先让 debounce 定时器有机会触发（它排在 UI 队列上），否则 _rendering
        // 还停留在 false，下面的等待会立刻返回，截到的就是上一帧。
        await Task.Delay(300);
        for (var i = 0; i < 200 && _rendering; i++) await Task.Delay(50);
        await Task.Delay(80);
    }

    private int IndexOfVersion(string text) => FindMcIndex(SeedMapNative.ResolveVersion(text));

    private int FindMcIndex(int mc)
    {
        for (var i = 0; i < SeedMapNative.Versions.Count; i++)
            if (SeedMapNative.Versions[i].Mc == mc) return i;
        return Math.Max(0, SeedMapNative.Versions.Count - 1);
    }

    private void LoadWorlds()
    {
        if (_instanceBox.SelectedIndex < 0 || _instanceBox.SelectedIndex >= _instances.Count) return;
        var instance = _instances[_instanceBox.SelectedIndex];
        try
        {
            _worlds = App.Worlds.Scan(instance)
                .Where(w => w.HasLevelDat)
                .OrderByDescending(w => w.LastPlayed)
                .ToList();
        }
        catch (Exception ex)
        {
            _worlds = new List<WorldService.WorldInfo>();
            _status.Text = "扫描存档失败：" + ex.Message;
        }

        _worldBox.ItemsSource = _worlds.Count == 0
            ? new List<string> { "（这个实例没有存档）" }
            : _worlds.Select(w => w.Name).ToList();
        _worldBox.SelectedIndex = 0;

        // 没有存档时按实例版本设定生成器，别让用户对着 1.21 的表看 1.8 的世界
        if (_worlds.Count == 0)
        {
            var (ver, exceeded, warn) = SeedMapNative.ResolveVersionWithWarning(instance.VersionId);
            _versionWarning = exceeded ? warn : null;
            var idx = FindMcIndex(ver);
            if (idx >= 0 && _versionBox.SelectedIndex != idx) _versionBox.SelectedIndex = idx;
        }
    }

    private void ApplyWorld()
    {
        if (_worldBox.SelectedIndex < 0 || _worldBox.SelectedIndex >= _worlds.Count) return;
        var world = _worlds[_worldBox.SelectedIndex];
        _seed = world.Seed;
        _seedBox.Text = world.Seed.ToString();

        var (wver, wexc, wwarn) = SeedMapNative.ResolveVersionWithWarning(world.Version);
        _versionWarning = wexc ? wwarn : null;
        var idx = FindMcIndex(wver);
        if (idx >= 0) _versionBox.SelectedIndex = idx;

        ResetCenter();
        ScheduleRender(0);
        _status.Text = $"{world.Name} · 种子 {world.Seed}";
    }

    // ------------------------------------------------------------------ 渲染

    private void ResetCenter()
    {
        _centerX = 0;
        _centerZ = 0;
        _centerSet = false;
    }

    private void ScheduleRender(int delayMs = 180)
    {
        _debounce?.Stop();
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _debounce.Tick += (_, _) =>
        {
            _debounce?.Stop();
            _ = RenderAsync();
        };
        _debounce.Start();
    }

    private async Task RenderAsync()
    {
        if (!SeedMapNative.Available) return;
        if (_rendering) { _renderAgain = true; return; }

        _rendering = true;
        var epoch = ++_epoch;
        var scale = ZoomLevels[Math.Clamp(_zoomIndex, 0, ZoomLevels.Length - 1)];
        var span = Cells * scale;
        var left = AlignDown(_centerX - span / 2, scale);
        var top = AlignDown(_centerZ - span / 2, scale);

        var mc = _mc;
        var seed = _seed;
        var dim = _dim;
        var large = _largeBiomes;
        var wantStruct = _showStructures;
        var wantSpawn = _showSpawn;

        _loadingVeil.IsVisible = true;
        _scaleReadout.Text = $"1:{scale} · {span}×{span} 方块";

        try
        {
            var result = await Task.Run(() =>
            {
                var grid = SeedMapNative.GenerateBiomes(mc, seed, dim, scale, left, top, Cells, Cells, large);
                var structs = wantStruct
                    ? SeedMapNative.Structures(mc, seed, dim, left, top, span, span, BlockedMask(span), 3000)
                    : new List<SeedMapNative.StructureHit>();
                var spawn = wantSpawn && dim == 0 ? SeedMapNative.Spawn(mc, seed, large) : null;
                return (grid, structs, spawn);
            });

            if (epoch != _epoch) return;   // 有更新的请求，丢弃这张

            if (result.grid is null)
            {
                _status.Text = "生成失败：当前版本 / 维度组合不受支持，换个版本试试。";
                return;
            }

            _grid = result.grid;
            _gridLeft = left;
            _gridTop = top;
            _gridScale = scale;
            _structures = result.structs;
            _spawn = result.spawn;

            // 首次渲染把视图对准出生点：用户想看的是「我这个世界的周边」，
            // 而不是恰好落在坐标原点的那片海。
            if (!_centerSet && _spawn is { } sp && (sp.X != 0 || sp.Z != 0))
            {
                _centerSet = true;
                _centerX = sp.X;
                _centerZ = sp.Z;
                _rendering = false;
                _loadingVeil.IsVisible = false;
                await RenderAsync();
                return;
            }
            _centerSet = true;

            Compose(scale);
            UpdateLegend();
            UpdateCoordReadout(_centerX, _centerZ);

            // 版本超出 cubiomes 支持范围时，把「这是近似结果」说清楚 ——
            // 否则用户会以为地图不准是启动器的 bug。
            if (!string.IsNullOrWhiteSpace(_versionWarning))
                _status.Text = "⚠ " + _versionWarning;
            else
            _status.Text = result.structs.Count > 0
                ? $"视野内 {result.structs.Count} 个结构 · {Cells}×{Cells} 格"
                : $"{Cells}×{Cells} 格（这个范围没有标记的结构）";
        }
        catch (Exception ex)
        {
            _status.Text = "渲染失败：" + ex.Message;
        }
        finally
        {
            _loadingVeil.IsVisible = false;
            _rendering = false;
            if (_renderAgain)
            {
                _renderAgain = false;
                ScheduleRender(30);
            }
        }
    }

    /// <summary>
    /// 结构显示策略：视野越大，能画的结构越少。
    /// 1:256 时视野是 6.5 万方块，一个村庄 region 才 544 方块，全画出来是一千多个点，
    /// 地图直接糊成一片 —— 那种尺度下只有要塞这种「跨区域」结构还有参考价值。
    /// </summary>
    private static ulong BlockedMask(int spanBlocks)
    {
        int[] shown;
        if (spanBlocks > 16384)
            shown = new[] { SeedMapNative.StrongholdType };                    // 1:256
        else if (spanBlocks > 4096)
            shown = new[] { 5, 9, 13, 20, SeedMapNative.StrongholdType };      // 1:64
        else
            shown = SeedMapNative.DefaultShownStructures;                      // 1:1 ~ 1:16

        ulong mask = 0;
        for (var t = 1; t < 32; t++)
        {
            if (Array.IndexOf(shown, t) >= 0) continue;
            mask |= 1UL << t;
        }
        return mask;
    }

    private static int AlignDown(int value, int unit)
    {
        var q = (int)Math.Floor(value / (double)unit);
        return q * unit;
    }

    private void Compose(int scale)
    {
        var grid = _grid;
        if (grid is null) return;

        // 1:64 以上一格就是几百个方块，相邻格经常分属不同群系，直接上色是一张噪点图。
        // 做一次 3×3 众数滤波，让大尺度视图呈现「区域分布」而不是雪花屏（数据本身不变）。
        if (_gridScale >= 64) grid = ModeSmooth(grid);

        var colors = SeedMapNative.Colors;
        var pixels = new int[Cells * Cells];

        for (var y = 0; y < Cells; y++)
        {
            for (var x = 0; x < Cells; x++)
            {
                var id = grid[y * Cells + x];
                var ci = Math.Clamp(id, 0, 255) * 3;
                byte r = colors[ci], g = colors[ci + 1], b = colors[ci + 2];
                if (r == 0 && g == 0 && b == 0) { r = g = b = 60; }   // 未定义 ID 别画成纯黑

                // 海洋压暗一点，海岸线更清楚
                if (IsOcean(id)) { r = (byte)(r * 0.86); g = (byte)(g * 0.86); b = (byte)(b * 0.92); }

                pixels[y * Cells + x] = unchecked((int)(0xFF000000 | (uint)(r << 16) | (uint)(g << 8) | b));
            }
        }

        if (_showChunkGrid)
        {
            // 参考网格：每 16 格一条（16 格 × scale 方块，刚好是整数个区块跨度）。
            // 以前按 scale 判断步长，1:16 下每 1 格画一条线，整张图糊成方格纸。
            const int step = 16;
            for (var y = 0; y < Cells; y += step)
                for (var x = 0; x < Cells; x++) Blend(ref pixels[y * Cells + x], 0.16);
            for (var x = 0; x < Cells; x += step)
                for (var y = 0; y < Cells; y++) Blend(ref pixels[y * Cells + x], 0.16);
        }

        // 结构标记
        foreach (var s in _structures)
        {
            var px = (s.X - _gridLeft) / scale;
            var pz = (s.Z - _gridTop) / scale;
            if (px < 2 || pz < 2 || px >= Cells - 2 || pz >= Cells - 2) continue;
            var (r, g, b) = SeedMapNative.StructureColor(s.Type);
            DrawMarker(pixels, px, pz, r, g, b);
        }

        // 出生点
        if (_showSpawn && _spawn is { } spawn)
        {
            var px = (spawn.X - _gridLeft) / scale;
            var pz = (spawn.Z - _gridTop) / scale;
            if (px >= 0 && pz >= 0 && px < Cells && pz < Cells)
                DrawCross(pixels, px, pz);
        }

        var bitmap = new WriteableBitmap(new PixelSize(Cells, Cells), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var fb = bitmap.Lock())
        {
            for (var y = 0; y < Cells; y++)
                Marshal.Copy(pixels, y * Cells, fb.Address + y * fb.RowBytes, Cells);
        }

        _dragOffset.X = 0;
        _dragOffset.Y = 0;
        _image.RenderTransform = _dragOffset;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.None);
        _image.Source = bitmap;
    }

    /// <summary>3×3 众数滤波：把每个格子替换成邻域里出现最多的群系。</summary>
    private static int[] ModeSmooth(int[] grid)
    {
        var result = new int[grid.Length];
        var counts = new Dictionary<int, int>(16);

        for (var z = 0; z < Cells; z++)
        {
            for (var x = 0; x < Cells; x++)
            {
                counts.Clear();
                var best = grid[z * Cells + x];
                var bestCount = 0;

                for (var dz = -1; dz <= 1; dz++)
                {
                    var zz = Math.Clamp(z + dz, 0, Cells - 1);
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var xx = Math.Clamp(x + dx, 0, Cells - 1);
                        var v = grid[zz * Cells + xx];
                        counts[v] = counts.TryGetValue(v, out var c) ? c + 1 : 1;
                        if (counts[v] > bestCount) { bestCount = counts[v]; best = v; }
                    }
                }
                result[z * Cells + x] = best;
            }
        }
        return result;
    }

    private static bool IsOcean(int id) => id is 0 or 7 or 10 or 11 or 24 or 44 or 45 or 46 or 47 or 48 or 49 or 50;

    private static void Blend(ref int pixel, double amount)
    {
        var r = (pixel >> 16) & 0xFF;
        var g = (pixel >> 8) & 0xFF;
        var b = pixel & 0xFF;
        r = (int)(r * (1 - amount) + 255 * amount * 0.6);
        g = (int)(g * (1 - amount) + 255 * amount * 0.6);
        b = (int)(b * (1 - amount) + 255 * amount * 0.6);
        pixel = unchecked((int)(0xFF000000 | (uint)(r << 16) | (uint)(g << 8) | (uint)b));
    }

    /// <summary>结构用「方框 + 中心点」，在纯色群系上比圆点更容易识别。</summary>
    private static void DrawMarker(int[] pixels, int cx, int cz, byte r, byte g, byte b)
    {
        var color = unchecked((int)(0xFF000000 | (uint)(r << 16) | (uint)(g << 8) | b));
        var dark = unchecked((int)(0xFF000000 | (uint)(r * 0.35) | (uint)(g * 0.35) | (uint)(b * 0.35)));
        const int radius = 2;

        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var x = cx + dx;
                var z = cz + dy;
                if (x < 0 || z < 0 || x >= Cells || z >= Cells) continue;
                var edge = Math.Abs(dx) == radius || Math.Abs(dy) == radius;
                pixels[z * Cells + x] = edge ? dark : color;
            }
        }
    }

    private static void DrawCross(int[] pixels, int cx, int cz)
    {
        var white = unchecked((int)0xFFFFFFFF);
        var red = unchecked((int)0xFF3D6BFF);   // BGR: 亮红
        for (var d = -6; d <= 6; d++)
        {
            Set(cz, cx + d, d is >= -1 and <= 1 ? red : white);
            Set(cz + d, cx, d is >= -1 and <= 1 ? red : white);
        }

        void Set(int z, int x, int color)
        {
            if (x < 0 || z < 0 || x >= Cells || z >= Cells) return;
            pixels[z * Cells + x] = color;
        }
    }

    private void UpdateLegend()
    {
        _legend.Children.Clear();
        if (_grid is null) return;

        var counts = new Dictionary<int, int>();
        foreach (var id in _grid)
            counts[id] = counts.TryGetValue(id, out var c) ? c + 1 : 1;

        var total = _grid.Length;
        var top = counts.OrderByDescending(kv => kv.Value).Take(10).ToList();
        foreach (var (id, count) in top)
        {
            var ci = Math.Clamp(id, 0, 255) * 3;
            var colors = SeedMapNative.Colors;
            var swatch = new Border
            {
                Width = 12,
                Height = 12,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromRgb(colors[ci], colors[ci + 1], colors[ci + 2])),
            };
            var name = new TextBlock { Text = SeedMapNative.BiomeName(id), FontSize = 11.5 };
            var pct = new TextBlock
            {
                Text = $"{count * 100.0 / total:0.#}%",
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
            row.Children.Add(swatch);
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            Grid.SetColumn(pct, 2);
            row.Children.Add(pct);
            _legend.Children.Add(row);
        }
    }

    private void UpdateCoordReadout(int x, int z)
    {
        var biome = "—";
        if (_grid is not null)
        {
            var gx = (x - _gridLeft) / Math.Max(1, _gridScale);
            var gz = (z - _gridTop) / Math.Max(1, _gridScale);
            if (gx >= 0 && gz >= 0 && gx < Cells && gz < Cells)
                biome = SeedMapNative.BiomeName(_grid[gz * Cells + gx]);
        }
        _coordReadout.Text = $"X {x}  Z {z}   ·   {biome}";
    }

    // ------------------------------------------------------------------ 交互

    private void OnMapPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_mapHost).Properties.IsLeftButtonPressed) return;
        _dragOrigin = e.GetPosition(_mapHost);
        _dragCenterX = _centerX;
        _dragCenterZ = _centerZ;
        _mapHost.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Pointer.Capture(_mapHost);
    }

    private void OnMapMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(_mapHost);

        if (_dragOrigin is { } origin)
        {
            var dx = pos.X - origin.X;
            var dy = pos.Y - origin.Y;
            _dragOffset.X = dx;
            _dragOffset.Y = dy;
        }

        // 悬停坐标（拖拽时不更新，避免数字乱跳）
        if (_dragOrigin is null && _grid is not null)
        {
            var (u, v) = ToCellFraction(pos);
            if (u is >= 0 and < 1 && v is >= 0 and < 1)
            {
                var scale = _gridScale;
                var bx = _gridLeft + (int)(u * Cells) * scale;
                var bz = _gridTop + (int)(v * Cells) * scale;
                UpdateCoordReadout(bx, bz);
            }
        }
    }

    private void OnMapReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragOrigin is not { } origin) return;
        var pos = e.GetPosition(_mapHost);
        var dx = pos.X - origin.X;
        var dy = pos.Y - origin.Y;

        var display = Math.Max(1.0, Math.Min(_image.Bounds.Width, _image.Bounds.Height));
        var span = Cells * ZoomLevels[Math.Clamp(_zoomIndex, 0, ZoomLevels.Length - 1)];
        var perPixel = span / display;

        _dragOrigin = null;
        _dragOffset.X = 0;
        _dragOffset.Y = 0;
        _mapHost.Cursor = new Cursor(StandardCursorType.Hand);
        e.Pointer.Capture(null);

        if (Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;   // 当成点击，不动视图

        _centerX = Clamp(_dragCenterX - (int)(dx * perPixel));
        _centerZ = Clamp(_dragCenterZ - (int)(dy * perPixel));
        _ = RenderAsync();
    }

    private void OnMapWheel(object? sender, PointerWheelEventArgs e)
    {
        var delta = e.Delta.Y;
        if (Math.Abs(delta) < 0.01) return;

        var next = _zoomIndex + (delta > 0 ? -1 : 1);
        next = Math.Clamp(next, 0, ZoomLevels.Length - 1);
        if (next == _zoomIndex) return;

        _zoomIndex = next;
        _zoomBox.SelectedIndex = next;
        _ = RenderAsync();
        e.Handled = true;
    }

    private (double U, double V) ToCellFraction(Point pos)
    {
        var w = _image.Bounds.Width;
        var h = _image.Bounds.Height;
        if (w <= 1 || h <= 1) return (-1, -1);

        var display = Math.Min(w, h);
        var ox = (w - display) / 2;
        var oy = (h - display) / 2;
        return ((pos.X - ox) / display, (pos.Y - oy) / display);
    }

    private static int Clamp(int value) => Math.Clamp(value, -29_999_000, 29_999_000);

    private void SetDimension(int dim)
    {
        _dim = dim;
        for (var i = 0; i < _dimButtons.Count; i++)
            _dimButtons[i].IsChecked = DimValues[i] == dim;
        ScheduleRender(0);
    }

    private void JumpTo()
    {
        if (!int.TryParse((_xBox.Text ?? "").Trim(), out var x)) x = _centerX;
        if (!int.TryParse((_zBox.Text ?? "").Trim(), out var z)) z = _centerZ;
        _centerX = Clamp(x);
        _centerZ = Clamp(z);
        _ = RenderAsync();
    }

    private void NormalizeSeedText()
    {
        if (!long.TryParse((_seedBox.Text ?? "").Trim(), out var seed)) _seedBox.Text = _seed.ToString();
        else _seedBox.Text = seed.ToString();
    }

    private void RollRandom()
    {
        _seed = Random.Shared.NextInt64();
        _seedBox.Text = _seed.ToString();
        ResetCenter();
        ScheduleRender(0);
    }

    private async void CopySeed()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(Shell)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(_seedBox.Text ?? _seed.ToString());
            Toast.Show(Shell, "种子已复制", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "复制失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void OpenOnline()
    {
        var url = $"https://www.chunkbase.com/apps/seed-map#seed={_seed}";
        try { global::Quartzcraft.App.OpenUrl(url); }
        catch (Exception ex) { Toast.Show(Shell, "打不开浏览器：" + ex.Message, ToastKind.Error); }
    }

    private async Task ImportFolderAsync()
    {
        var dir = await FilePicker.PickFolderAsync(Shell, "选择存档文件夹（里面应有 level.dat）");
        if (dir is null) return;
        if (!System.IO.File.Exists(System.IO.Path.Combine(dir, "level.dat")))
        {
            Toast.Show(Shell, "这里没有 level.dat，请选择单个世界文件夹", ToastKind.Error, 5000);
            return;
        }
        try
        {
            var info = ReadSingleWorld(dir);
            _seed = info.Seed;
            _seedBox.Text = info.Seed.ToString();
            var idx = FindMcIndex(SeedMapNative.ResolveVersion(info.Version));
            if (idx >= 0) _versionBox.SelectedIndex = idx;
            ResetCenter();
            await RenderAsync();
            Toast.Show(Shell, "已读取存档种子", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "读取失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private static WorldService.WorldInfo ReadSingleWorld(string dir)
    {
        var data = NbtIO.ReadFile(System.IO.Path.Combine(dir, "level.dat"));
        var root = data["Data"] as NbtCompound ?? data;
        var info = new WorldService.WorldInfo
        {
            Folder = System.IO.Path.GetFileName(dir),
            Path = dir,
            HasLevelDat = true,
        };
        if (root.TryGetString("LevelName", out var name)) info.Name = name;
        if (root.TryGetString("Version", out var ver)) info.Version = ver;
        if (root["Version"] is NbtCompound vc && vc.TryGetString("Name", out var vn)) info.Version = vn;
        if (root.TryGetInt("GameType", out var gt)) info.GameMode = WorldService.GameModeName(gt);
        if (root.TryGetByte("Difficulty", out var diff) && diff < WorldService.Difficulties.Length) info.Difficulty = WorldService.Difficulties[diff];
        if (root.TryGetLong("LastPlayed", out var lp)) info.LastPlayedUnix = lp;
        if (root.TryGetLong("RandomSeed", out var seed)) info.Seed = seed;
        else if (root["WorldGenSettings"] is NbtCompound wgs && wgs.TryGetLong("seed", out var seed2)) info.Seed = seed2;
        return info;
    }

    // ------------------------------------------------------------------ 小组件

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeight.SemiBold,
        Foreground = Ui.Res("TextMutedBrush"),
        LetterSpacing = 0.6,
    };

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = Ui.Res("TextSecondaryBrush"),
    };

    private static Border Badge(string text, bool ok)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 4),
            Background = new SolidColorBrush(ok ? Color.Parse("#1B3A2A") : Color.Parse("#3A1B1B")),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = new SolidColorBrush(ok ? Color.Parse("#6BD08C") : Color.Parse("#E08B8B")),
            },
        };
    }

    private static CheckBox Check(string text, bool value, Action<bool> onChange)
    {
        var box = new CheckBox
        {
            Content = text,
            IsChecked = value,
            FontSize = 12,
            MinHeight = 24,
            Padding = new Thickness(6, 0, 0, 0),
        };
        box.IsCheckedChanged += (_, _) => onChange(box.IsChecked == true);
        return box;
    }
}
