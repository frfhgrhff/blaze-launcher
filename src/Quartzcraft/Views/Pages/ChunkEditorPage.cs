using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
using Quartzcraft.Services.World;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 区块编辑器（MCA Selector 的用法，长在种子地图上）。
///
/// 两层数据叠在一起看：
/// <list type="bullet">
///   <item>底层是 cubiomes 按种子算出来的群系 —— 「这个世界本来的样子」；</item>
///   <item>上层是这个存档里真实存在的区块，颜色取自区块 NBT 里的地表方块 —— 「实际被生成/改动过的样子」。</item>
/// </list>
/// 有存档数据的格子会把群系色压下去，所以两块区域的边界一眼可见：没生成过的地方是纯群系色，
/// 玩过的地方是真实地表色，玩家待过的区块再单独描一圈暖色边。
///
/// 编辑只做区块粒度的操作（删除 / 仅保留 / 撤销），这也是 MCA Selector 的核心用法：
/// 删掉区块再进游戏，那一片就会按种子重新生成，用来洗掉跑图时误加载的区块、修掉坏掉的区块。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "页面级位图在 OnNavigatedAway 里释放，页面生命周期由导航控制。")]
public sealed class ChunkEditorPage : PageBase
{
    /// <summary>视口格子数（区块粒度）。</summary>
    private const int Cells = 256;
    /// <summary>每个格子画成 4×4 像素，留出画描边和网格的空间。</summary>
    private const int Px = 4;
    private const int Img = Cells * Px;

    private static readonly int[] ScaleLevels = { 16, 32, 64 };
    private static readonly string[] ScaleLabels = { "1 格 = 1 区块（编辑）", "1 格 = 2×2 区块", "1 格 = 4×4 区块" };
    private static readonly string[] DimLabels = { "主世界", "下界", "末地" };
    private static readonly int[] DimValues = { 0, -1, 1 };

    // ------------------------------------------------------------------ 状态

    private int _scaleIndex;
    private int _scale = 16;
    private int _agg = 1;            // 一格覆盖几个区块（边长）
    private int _dim;
    private int _mc;
    private long _seed;
    private int _leftChunkX = -128;  // 视图左上角的区块坐标
    private int _leftChunkZ = -128;
    private bool _viewPlaced;

    private ChunkMap? _map;
    private bool _busy;
    private int _renderEpoch;

    private List<McInstance> _instances = new();
    private List<WorldService.WorldInfo> _worlds = new();

    // 图层
    private bool _showSeed = true;
    private bool _showWorld = true;
    private bool _markInhabited = true;
    private bool _showGrid = true;

    // 选区（格子坐标，含端点）
    private (int X, int Z)? _selA;
    private (int X, int Z)? _selB;

    // 位图
    private WriteableBitmap? _bitmap;
    private readonly int[] _pixels = new int[Img * Img];

    // 拖拽
    private Point? _panOrigin;
    private int _panLeftChunkX, _panLeftChunkZ;
    private bool _selecting;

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

    private readonly ComboBox _scaleBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
    };

    private readonly List<ToggleButton> _dimButtons = new();
    private readonly TextBlock _selTitle = new() { FontSize = 12.5, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _selStats = new()
    {
        FontSize = 11,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 17,
    };
    private readonly TextBlock _status = new()
    {
        FontSize = 11,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 17,
    };
    private readonly ProgressBar _progress = new()
    {
        Height = 3,
        IsVisible = false,
        IsIndeterminate = true,
    };

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Border _mapHost;
    private readonly TextBlock _readout = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
        FontSize = 11.5,
        Foreground = Brushes.White,
    };
    private readonly TextBlock _scaleReadout = new() { FontSize = 11, Foreground = Brushes.White };

    private Button? _deleteButton;
    private Button? _keepButton;
    private Button? _undoButton;

    public ChunkEditorPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _mapHost = BuildMapHost();
        Content = BuildRoot();
        WireEvents();
    }

    // ------------------------------------------------------------------ 布局

    private Control BuildRoot()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("352,*") };

        var side = new ScrollViewer
        {
            Content = BuildSidePanel(),
            Padding = new Thickness(18, 18, 12, 18),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        var sideBorder = new Border
        {
            Background = Ui.Res("PanelBrush"),
            BorderBrush = Ui.Res("HairlineBrush"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = side,
        };
        grid.Children.Add(sideBorder);

        var mapWrap = new Border { Padding = new Thickness(14), Child = _mapHost };
        Grid.SetColumn(mapWrap, 1);
        grid.Children.Add(mapWrap);

        return grid;
    }

    private Control BuildSidePanel()
    {
        var panel = new StackPanel { Spacing = 10 };

        // 标题
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        title.Children.Add(Ui.Icon(Ico.Layers, 20, "AccentBrush"));
        title.Children.Add(new TextBlock
        {
            Text = "区块编辑器",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        title.Children.Add(Ui.Pill("MCA", "AccentBrush", "AccentBrushSoft"));
        panel.Children.Add(title);
        panel.Children.Add(Ui.Wrap("底图是种子生成的地形，叠上来的是存档里真实存在的区块。删掉区块再进游戏，那一片会按种子重新长出来。", 11.5));

        panel.Children.Add(Ui.Hairline());

        // 实例 / 存档
        panel.Children.Add(Label("实例"));
        panel.Children.Add(_instanceBox);
        panel.Children.Add(Label("存档"));
        panel.Children.Add(_worldBox);

        // 维度
        panel.Children.Add(Label("维度"));
        var dimRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        for (var i = 0; i < DimLabels.Length; i++)
        {
            var button = new ToggleButton
            {
                Content = new TextBlock
                {
                    Text = DimLabels[i],
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0, 5),
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                IsChecked = DimValues[i] == _dim,
            };
            var value = DimValues[i];
            button.Click += (_, _) => SetDimension(value);
            _dimButtons.Add(button);
            dimRow.Children.Add(button);
        }
        panel.Children.Add(dimRow);

        // 缩放
        panel.Children.Add(Label("缩放"));
        _scaleBox.ItemsSource = ScaleLabels.ToList();
        _scaleBox.SelectedIndex = _scaleIndex;
        panel.Children.Add(_scaleBox);

        panel.Children.Add(Ui.Hairline());

        // 图层
        panel.Children.Add(Label("图层"));
        panel.Children.Add(Check("存档地表（真实区块）", _showWorld, v => { _showWorld = v; ScheduleRender(0); }));
        panel.Children.Add(Check("种子群系（底图）", _showSeed, v => { _showSeed = v; ScheduleRender(0); }));
        panel.Children.Add(Check("标出玩家活动过的区块", _markInhabited, v => { _markInhabited = v; ScheduleRender(0); }));
        panel.Children.Add(Check("区块网格", _showGrid, v => { _showGrid = v; ScheduleRender(0); }));

        panel.Children.Add(Ui.Hairline());

        // 选区
        panel.Children.Add(_selTitle);
        panel.Children.Add(_selStats);

        var selRow1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        selRow1.Children.Add(Ui.Button("全选可见", _ => SelectVisible()));
        selRow1.Children.Add(Ui.Button("清空选择", _ => { _selA = null; _selB = null; ScheduleRender(0); }));
        panel.Children.Add(selRow1);

        var selRow2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _deleteButton = Ui.Button("删除选中区块", b => _ = DeleteSelectedAsync(), icon: Ui.Icon(Ico.Trash, 15));
        _keepButton = Ui.Button("仅保留选中", b => _ = KeepSelectedAsync(), icon: Ui.Icon(Ico.Check, 15));
        selRow2.Children.Add(_deleteButton);
        selRow2.Children.Add(_keepButton);
        panel.Children.Add(selRow2);

        _undoButton = Ui.Button("撤销上一步", b => _ = UndoAsync(), icon: Ui.Icon(Ico.Refresh, 15));
        panel.Children.Add(_undoButton);

        panel.Children.Add(Ui.Hairline());

        var toolRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        toolRow.Children.Add(Ui.Button("重新扫描", b => _ = ReloadMapAsync(), icon: Ui.Icon(Ico.Refresh, 15)));
        toolRow.Children.Add(Ui.Button("回到出生点", b => Recenter()));
        panel.Children.Add(toolRow);

        panel.Children.Add(_progress);
        panel.Children.Add(_status);

        return panel;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeight.Medium,
        Foreground = Ui.Res("TextMutedBrush"),
        Margin = new Thickness(0, 4, 0, 0),
    };

    private static CheckBox Check(string text, bool value, Action<bool> onChanged)
    {
        var box = new CheckBox
        {
            Content = new TextBlock { Text = text, FontSize = 12 },
            IsChecked = value,
            MinHeight = 26,
        };
        box.IsCheckedChanged += (_, _) => onChanged(box.IsChecked == true);
        return box;
    }

    private Border BuildMapHost()
    {
        var inner = new Grid();
        inner.Children.Add(new Border { Background = new SolidColorBrush(Color.Parse("#0E1116")) });
        inner.Children.Add(_image);

        var readout = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B3000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = _readout,
            IsHitTestVisible = false,
        };
        inner.Children.Add(readout);

        var scalePill = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#B3000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = _scaleReadout,
            IsHitTestVisible = false,
        };
        inner.Children.Add(scalePill);

        var hint = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#99000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "左键框选区块 · 右键拖动平移 · 滚轮缩放",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse("#B0FFFFFF")),
            },
        };
        inner.Children.Add(hint);

        var legend = new StackPanel { Spacing = 4 };
        legend.Children.Add(LegendRow("#6FA35A", "真实地表（存档里存在）"));
        legend.Children.Add(LegendRow("#FFB347", "玩家活动过的区块"));
        legend.Children.Add(LegendRow("#4A5A48", "只有种子，还没生成"));
        var legendBox = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#99000000")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = legend,
        };
        inner.Children.Add(legendBox);

        return new Border
        {
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#0E1116")),
            Child = inner,
        };
    }

    private static Control LegendRow(string color, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.Parse(color)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.Parse("#D8FFFFFF")),
        });
        return row;
    }

    private void WireEvents()
    {
        _instanceBox.SelectionChanged += (_, _) => LoadWorlds();
        _worldBox.SelectionChanged += (_, _) => _ = ApplyWorldAsync();
        _scaleBox.SelectionChanged += (_, _) =>
        {
            if (_scaleBox.SelectedIndex < 0 || _scaleBox.SelectedIndex == _scaleIndex) return;
            SetScale(_scaleBox.SelectedIndex, null);
        };

        _mapHost.PointerPressed += OnMapPressed;
        _mapHost.PointerMoved += OnMapMoved;
        _mapHost.PointerReleased += OnMapReleased;
        _mapHost.PointerWheelChanged += OnMapWheel;
    }

    // ------------------------------------------------------------------ 生命周期

    public override async Task LoadAsync()
    {
        // 开发验证：QC_CHUNK_DEMO=<存档目录> 跳过实例扫描直接打开它（截图 / 回归用）。
        // 线上不受影响：普通启动不会设这个环境变量。
        if (Environment.GetEnvironmentVariable("QC_CHUNK_DEMO") is { Length: > 0 } demo && Directory.Exists(demo))
        {
            var seed = long.TryParse(Environment.GetEnvironmentVariable("QC_CHUNK_SEED"), out var parsed) ? parsed : 1234567890L;
            _worlds = new List<WorldService.WorldInfo>
            {
                new()
                {
                    Name = "演示存档",
                    Folder = Path.GetFileName(demo.TrimEnd(Path.DirectorySeparatorChar)),
                    Path = demo,
                    HasLevelDat = true,
                    Seed = seed,
                },
            };
            _worldBox.ItemsSource = new List<string> { "演示存档" };
            _worldBox.SelectedIndex = 0;
            _status.Text = "演示存档：" + demo;
            return;
        }

        if (!SeedMapNative.Available)
            _status.Text = "cubiomes.dll 未加载：" + (SeedMapNative.Error ?? "文件缺失") +
                           "\n种子底图不可用，但存档图层的浏览与区块编辑仍然能用。";

        try
        {
            _instances = await App.Instances.ScanAsync();
            _instanceBox.ItemsSource = _instances.Select(i => i.DisplayName ?? i.Name).ToList();
            if (_instances.Count > 0) _instanceBox.SelectedIndex = 0;
            else _status.Text = "还没有实例。先在实例库里添加一个游戏，再回来编辑它的存档。";
        }
        catch (Exception ex)
        {
            _status.Text = "扫描实例失败：" + ex.Message;
        }

        UpdateControls();
    }

    public override void OnNavigatedAway()
    {
        _bitmap?.Dispose();
        _bitmap = null;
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

        if (_worlds.Count == 0)
        {
            _seed = 0;
            _map = null;
            _status.Text = "这个实例还没有存档。进一次游戏生成世界之后再来。";
            UpdateControls();
            ScheduleRender(0);
        }
    }

    private async Task ApplyWorldAsync()
    {
        if (_worldBox.SelectedIndex < 0 || _worldBox.SelectedIndex >= _worlds.Count) return;
        var world = _worlds[_worldBox.SelectedIndex];
        _seed = world.Seed;
        _mc = SeedMapNative.ResolveVersion(world.Version);
        _viewPlaced = false;
        Recenter();
        await ReloadMapAsync();
    }

    private async Task ReloadMapAsync()
    {
        if (_worldBox.SelectedIndex < 0 || _worldBox.SelectedIndex >= _worlds.Count)
        {
            _map = null;
            ScheduleRender(0);
            return;
        }

        var world = _worlds[_worldBox.SelectedIndex];
        var regionDir = ChunkMap.DimRegionDir(world.Path, _dim);

        if (!Directory.Exists(regionDir))
        {
            _map = null;
            _status.Text = $"这个维度还没有生成过：{regionDir} 不存在。";
            ScheduleRender(0);
            UpdateControls();
            return;
        }

        _busy = true;
        _progress.IsVisible = true;
        _status.Text = "正在读取区块…（首次会解析每个区块的 NBT，之后走缓存）";
        UpdateControls();

        try
        {
            var map = await Task.Run(() =>
            {
                var lastReport = 0;
                return ChunkMap.Load(regionDir, (done, total) =>
                {
                    // 只在区域数量变化时才回一次 UI 线程，避免几万次调度把界面拖死
                    if (done != total && done - lastReport < Math.Max(1, total / 20)) return;
                    lastReport = done;
                    Dispatcher.UIThread.Post(() =>
                        _status.Text = $"正在读取区块… {done}/{total} 个区域");
                });
            });

            _map = map;
            if (!_viewPlaced)
            {
                CenterOnChunks();
                _viewPlaced = true;
            }
            _status.Text = map.ChunkCount == 0
                ? "这个维度没有任何区块。"
                : $"已载入 {map.ChunkCount:N0} 个区块 · {map.RegionCount} 个区域文件" +
                  (map.SkippedChunks > 0 ? $" · {map.SkippedChunks} 个解析失败已跳过" : "");
        }
        catch (Exception ex)
        {
            _map = null;
            _status.Text = "读取区块失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
        }

        ScheduleRender(0);
    }

    private void SetDimension(int dim)
    {
        if (_dim == dim) return;
        _dim = dim;
        for (var i = 0; i < _dimButtons.Count; i++)
            _dimButtons[i].IsChecked = DimValues[i] == dim;
        _selA = null;
        _selB = null;
        _viewPlaced = false;
        Recenter();
        _ = ReloadMapAsync();
    }

    private void SetScale(int index, Point? anchor)
    {
        // 缩放时尽量让指针下的那块地方不动：换跨度后重新算左上角
        int? keepChunkX = null, keepChunkZ = null;
        if (anchor is { } point)
        {
            var (u, v) = ToCellFraction(point);
            if (u is >= 0 and < 1 && v is >= 0 and < 1)
            {
                keepChunkX = _leftChunkX + (int)(u * Cells) * _agg;
                keepChunkZ = _leftChunkZ + (int)(v * Cells) * _agg;
            }
        }

        _scaleIndex = Math.Clamp(index, 0, ScaleLevels.Length - 1);
        _scale = ScaleLevels[_scaleIndex];
        _agg = _scale / 16;
        _scaleBox.SelectedIndex = _scaleIndex;

        if (keepChunkX is { } cx && keepChunkZ is { } cz)
        {
            _leftChunkX = cx - _agg / 2;
            _leftChunkZ = cz - _agg / 2;
        }
        ScheduleRender(0);
    }

    private void Recenter()
    {
        var spawn = _seed != 0 && SeedMapNative.Available
            ? SeedMapNative.Spawn(_mc, _seed, false)
            : null;
        var chunkX = 0;
        var chunkZ = 0;
        if (spawn is { } sp)
        {
            chunkX = sp.X >> 4;
            chunkZ = sp.Z >> 4;
        }
        _leftChunkX = chunkX - Cells * _agg / 2;
        _leftChunkZ = chunkZ - Cells * _agg / 2;
        ScheduleRender(0);
    }

    /// <summary>
    /// 把视图对准「存档实际覆盖的范围」。
    /// 一开始对准出生点是不对的：玩了几十小时的世界，出生点往往只是地图角落的一小块，
    /// 打开就是一片空白，用户还得自己拖半天才找到自己家。
    /// </summary>
    private void CenterOnChunks()
    {
        if (_map is null || _map.ChunkCount == 0)
        {
            Recenter();
            return;
        }

        long sumX = 0, sumZ = 0;
        foreach (var key in _map.Chunks.Keys)
        {
            sumX += key.X;
            sumZ += key.Z;
        }
        var centerX = (int)(sumX / _map.ChunkCount);
        var centerZ = (int)(sumZ / _map.ChunkCount);
        _leftChunkX = centerX - Cells * _agg / 2;
        _leftChunkZ = centerZ - Cells * _agg / 2;
    }

    // ------------------------------------------------------------------ 交互

    private void OnMapPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_mapHost);
        if (point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed)
        {
            _panOrigin = e.GetPosition(_mapHost);
            _panLeftChunkX = _leftChunkX;
            _panLeftChunkZ = _leftChunkZ;
            _mapHost.Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(_mapHost);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        if (ToCell(e.GetPosition(_mapHost)) is not { } cell) return;

        _selecting = true;
        _selA = (cell.X, cell.Z);
        _selB = (cell.X, cell.Z);
        e.Pointer.Capture(_mapHost);
        ScheduleRender(0);
    }

    private void OnMapMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(_mapHost);

        if (_panOrigin is { } origin)
        {
            var (u0, v0) = ToCellFraction(origin);
            var (u1, v1) = ToCellFraction(pos);
            if (u0 is >= 0 and <= 1 && u1 is >= 0 and <= 1 && v0 is >= 0 and <= 1 && v1 is >= 0 and <= 1)
            {
                var dx = (int)((u1 - u0) * Cells) * _agg;
                var dz = (int)((v1 - v0) * Cells) * _agg;
                _leftChunkX = _panLeftChunkX - dx;
                _leftChunkZ = _panLeftChunkZ - dz;
                ScheduleRender(0);
            }
            return;
        }

        if (_selecting)
        {
            if (ToCell(pos) is not { } cell) return;
            if (_selB != (cell.X, cell.Z))
            {
                _selB = (cell.X, cell.Z);
                ScheduleRender(0);
            }
            UpdateReadout(cell.X, cell.Z);
            return;
        }

        if (ToCell(pos) is { } hover) UpdateReadout(hover.X, hover.Z);
    }

    private void OnMapReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_panOrigin is not null)
        {
            _panOrigin = null;
            _mapHost.Cursor = Cursor.Default;
            e.Pointer.Capture(null);
            return;
        }
        if (!_selecting) return;
        _selecting = false;
        e.Pointer.Capture(null);
        UpdateControls();
    }

    private void OnMapWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < 0.01) return;
        var next = _scaleIndex + (e.Delta.Y > 0 ? -1 : 1);
        next = Math.Clamp(next, 0, ScaleLevels.Length - 1);
        if (next == _scaleIndex) return;
        SetScale(next, e.GetPosition(_mapHost));
        e.Handled = true;
    }

    /// <summary>指针位置 → 格子坐标；不在图上返回 null。</summary>
    private (int X, int Z)? ToCell(Point pos)
    {
        var (u, v) = ToCellFraction(pos);
        if (u is < 0 or >= 1 || v is < 0 or >= 1) return null;
        return ((int)(u * Cells), (int)(v * Cells));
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

    private void UpdateReadout(int cx, int cz)
    {
        var chunkX = _leftChunkX + cx * _agg;
        var chunkZ = _leftChunkZ + cz * _agg;
        var detail = "";
        if (_map is not null && _map.Chunks.TryGetValue((chunkX, chunkZ), out var snapshot))
        {
            var block = string.IsNullOrEmpty(snapshot.SurfaceBlock) ? "未知" : StripNamespace(snapshot.SurfaceBlock);
            detail = $"\n{block} · {StateText(snapshot)}";
            if (snapshot.Inhabited)
                detail += $" · 玩家活动 {FormatTicks(snapshot.InhabitedTime)}";
        }
        else if (_map is not null)
        {
            detail = "\n这个区块还没生成";
        }

        if (_agg > 1)
            detail += $"\n一格覆盖 {_agg}×{_agg} 区块";

        _readout.Text = $"区块 {chunkX}, {chunkZ}   方块 {chunkX * 16}, {chunkZ * 16}{detail}";
    }

    private static string StateText(ChunkSnapshot snapshot)
    {
        if (!snapshot.IsFull) return "未完整生成";
        return snapshot.Inhabited ? "已探索" : "已生成";
    }

    private static string FormatTicks(long ticks)
    {
        var seconds = ticks / 20;
        if (seconds < 60) return $"{seconds} 秒";
        if (seconds < 3600) return $"{seconds / 60} 分钟";
        return $"{seconds / 3600} 小时 {(seconds % 3600) / 60} 分";
    }

    private static string StripNamespace(string block)
    {
        var index = block.IndexOf(':');
        return index >= 0 ? block[(index + 1)..] : block;
    }

    // ------------------------------------------------------------------ 选区与操作

    private (int X0, int Z0, int X1, int Z1)? Selection()
    {
        if (_selA is not { } a || _selB is not { } b) return null;
        return (Math.Min(a.X, b.X), Math.Min(a.Z, b.Z), Math.Max(a.X, b.X), Math.Max(a.Z, b.Z));
    }

    private (int X0, int Z0, int X1, int Z1) SelectionChunks()
    {
        var sel = Selection() ?? (0, 0, 0, 0);
        var x0 = _leftChunkX + sel.X0 * _agg;
        var z0 = _leftChunkZ + sel.Z0 * _agg;
        var x1 = _leftChunkX + (sel.X1 + 1) * _agg - 1;
        var z1 = _leftChunkZ + (sel.Z1 + 1) * _agg - 1;
        return (x0, z0, x1, z1);
    }

    private List<(int X, int Z)> ChunksInSelection()
    {
        if (_map is null || Selection() is null) return new List<(int X, int Z)>();
        var (x0, z0, x1, z1) = SelectionChunks();
        var result = new List<(int X, int Z)>();
        foreach (var key in _map.Chunks.Keys)
        {
            if (key.X < x0 || key.X > x1 || key.Z < z0 || key.Z > z1) continue;
            result.Add(key);
        }
        return result;
    }

    private void SelectVisible()
    {
        _selA = (0, 0);
        _selB = (Cells - 1, Cells - 1);
        ScheduleRender(0);
        UpdateControls();
    }

    private async Task DeleteSelectedAsync()
    {
        if (_map is null)
        {
            Toast.Show(Shell, "还没有载入存档", ToastKind.Warning);
            return;
        }
        if (App.Launch.IsRunning)
        {
            Toast.Show(Shell, "游戏正在运行，先退出游戏再改存档", ToastKind.Warning, 5000);
            return;
        }

        var chunks = ChunksInSelection();
        if (chunks.Count == 0)
        {
            Toast.Show(Shell, "选区里没有已生成的区块", ToastKind.Info);
            return;
        }

        var ok = await ConfirmDialog.ShowAsync(Shell, "删除区块",
            $"将从存档里删除 {chunks.Count:N0} 个区块。\n\n" +
            "删掉的区块下次进入游戏会按种子重新生成 —— 建筑、箱子、刷怪笼都会消失。" +
            "启动器会在写入前备份受影响的区域文件，可以用「撤销上一步」还原。",
            $"删除 {chunks.Count:N0} 个区块", danger: true);
        if (!ok) return;

        await ExecuteEditAsync(() => _map.DeleteChunks(chunks), $"已删除 {chunks.Count:N0} 个区块");
    }

    private async Task KeepSelectedAsync()
    {
        if (_map is null)
        {
            Toast.Show(Shell, "还没有载入存档", ToastKind.Warning);
            return;
        }
        if (Selection() is null)
        {
            Toast.Show(Shell, "先框选要保留的区域", ToastKind.Info);
            return;
        }
        if (App.Launch.IsRunning)
        {
            Toast.Show(Shell, "游戏正在运行，先退出游戏再改存档", ToastKind.Warning, 5000);
            return;
        }

        var keep = ChunksInSelection();
        var total = _map.ChunkCount;
        var remove = total - keep.Count;
        if (remove <= 0)
        {
            Toast.Show(Shell, "选区之外没有区块要删", ToastKind.Info);
            return;
        }

        var ok = await ConfirmDialog.ShowAsync(Shell, "仅保留选中",
            $"将删除选区之外的 {remove:N0} 个区块，只留下选中的 {keep.Count:N0} 个。\n\n" +
            $"这个操作影响整个维度（当前共 {total:N0} 个区块），删掉之后无法从存档里找回内容，只能靠「撤销上一步」。",
            $"删除 {remove:N0} 个区块", danger: true);
        if (!ok) return;

        await ExecuteEditAsync(() => _map.KeepOnly(keep), $"已删除 {remove:N0} 个区块");
    }

    private async Task UndoAsync()
    {
        if (_map is null || !_map.CanUndo)
        {
            Toast.Show(Shell, "没有可撤销的操作", ToastKind.Info);
            return;
        }

        _busy = true;
        _progress.IsVisible = true;
        UpdateControls();
        try
        {
            var error = await Task.Run(() => _map.Undo());
            if (error is null)
            {
                _selA = null;
                _selB = null;
                Toast.Show(Shell, "已撤销上一步", ToastKind.Success);
            }
            else
            {
                Toast.Show(Shell, error, ToastKind.Error, 6000);
            }
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
            ScheduleRender(0);
        }
    }

    private async Task ExecuteEditAsync(Func<EditResult> action, string successText)
    {
        _busy = true;
        _progress.IsVisible = true;
        _status.Text = "正在写入存档…";
        UpdateControls();

        try
        {
            var result = await Task.Run(action);
            if (!result.Ok)
            {
                _status.Text = result.Error ?? "操作失败";
                Toast.Show(Shell, result.Error ?? "操作失败", ToastKind.Error, 6000);
                return;
            }

            _status.Text = $"{successText}（{result.RegionsTouched} 个区域文件）";
            Toast.Show(Shell, successText, ToastKind.Success);
            _selA = null;
            _selB = null;
        }
        catch (Exception ex)
        {
            _status.Text = "写入失败：" + ex.Message;
            Toast.Show(Shell, "写入失败：" + ex.Message, ToastKind.Error, 6000);
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
            ScheduleRender(0);
        }
    }

    private void UpdateControls()
    {
        var hasSelection = Selection() is not null && _map is not null;
        var editable = _map is not null && !_busy;
        if (_deleteButton is not null) _deleteButton.IsEnabled = hasSelection && editable;
        if (_keepButton is not null) _keepButton.IsEnabled = hasSelection && editable;
        if (_undoButton is not null) _undoButton.IsEnabled = _map?.CanUndo == true && !_busy;

        if (_map is null)
        {
            _selTitle.Text = "选区";
            _selStats.Text = "先在左边选一个实例和存档。";
            return;
        }
        if (Selection() is not { } sel)
        {
            _selTitle.Text = "选区";
            _selStats.Text = $"在图上左键拖动框选区块。当前维度共 {_map.ChunkCount:N0} 个区块。";
            return;
        }

        var (x0, z0, x1, z1) = SelectionChunks();
        var width = x1 - x0 + 1;
        var height = z1 - z0 + 1;
        var exist = ChunksInSelection();
        var inhabited = exist.Count(k => _map.Chunks.TryGetValue(k, out var s) && s.Inhabited);

        _selTitle.Text = $"选区 {width}×{height} 区块";
        _selStats.Text =
            $"区块 X {x0}…{x1} · Z {z0}…{z1}\n" +
            $"里面有 {exist.Count:N0} 个已生成，其中 {inhabited:N0} 个玩家活动过\n" +
            "（删掉已生成的区块 = 让它们按种子重新长出来）";
    }

    // ------------------------------------------------------------------ 渲染

    private void ScheduleRender(int delayMs)
        => _ = RenderAsync(delayMs);

    private async Task RenderAsync(int delayMs)
    {
        if (delayMs > 0) await Task.Delay(delayMs);
        var epoch = ++_renderEpoch;

        var scale = _scale;
        var agg = _agg;
        var leftChunkX = _leftChunkX;
        var leftChunkZ = _leftChunkZ;
        var showSeed = _showSeed;
        var showWorld = _showWorld;
        var markInhabited = _markInhabited;
        var showGrid = _showGrid;
        var mc = _mc;
        var seed = _seed;
        var dim = _dim;
        var map = _map;
        var sel = Selection();

        var pixels = await Task.Run(() => Compose(scale, agg, leftChunkX, leftChunkZ,
            showSeed, showWorld, markInhabited, showGrid, mc, seed, dim, map, sel));

        if (epoch != _renderEpoch) return;   // 有更新的渲染请求，丢弃这张

        Array.Copy(pixels, _pixels, _pixels.Length);

        if (_bitmap is null)
        {
            _bitmap = new WriteableBitmap(new PixelSize(Img, Img), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            _image.Source = _bitmap;
            RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.None);
        }

        using (var fb = _bitmap.Lock())
        {
            for (var y = 0; y < Img; y++)
                Marshal.Copy(_pixels, y * Img, fb.Address + y * fb.RowBytes, Img);
        }

        _scaleReadout.Text = $"{_scale} 方块/格 · {Cells * agg} 区块跨度";

        // 鼠标还没移上来时读数是一块空的黑色胶囊，看着像坏了；默认指向视图中心
        if (string.IsNullOrEmpty(_readout.Text)) UpdateReadout(Cells / 2, Cells / 2);
    }

    private static int[] Compose(int scale, int agg, int leftChunkX, int leftChunkZ,
        bool showSeed, bool showWorld, bool markInhabited, bool showGrid,
        int mc, long seed, int dim, ChunkMap? map, (int X0, int Z0, int X1, int Z1)? sel)
    {
        var pixels = new int[Img * Img];
        var leftBlockX = leftChunkX * 16;
        var leftBlockZ = leftChunkZ * 16;

        // ---- 1) 种子群系底图
        var biomeGrid = showSeed && seed != 0 && SeedMapNative.Available
            ? SeedMapNative.GenerateBiomes(mc, seed, dim, scale, leftBlockX, leftBlockZ, Cells, Cells, false)
            : null;

        var colors = SeedMapNative.Colors;
        for (var cz = 0; cz < Cells; cz++)
        {
            for (var cx = 0; cx < Cells; cx++)
            {
                var color = 0xFF3A4038u;  // 没有种子时给一块中性深灰，至少能看清存档图层
                if (biomeGrid is not null)
                {
                    var id = biomeGrid[cz * Cells + cx];
                    var ci = Math.Clamp(id, 0, 255) * 3;
                    byte r = colors[ci], g = colors[ci + 1], b = colors[ci + 2];
                    if (r == 0 && g == 0 && b == 0) { r = g = b = 60; }
                    // 底图压暗一点：它只是「应该是什么样」的参考，真实数据要更醒目
                    color = 0xFF000000u | (uint)(r * 0.62) << 16 | (uint)(g * 0.62) << 8 | (uint)(b * 0.62);
                }
                FillCell(pixels, cx, cz, color);
            }
        }

        // ---- 2) 存档真实区块
        if (showWorld && map is not null)
        {
            var sumR = new int[Cells * Cells];
            var sumG = new int[Cells * Cells];
            var sumB = new int[Cells * Cells];
            var count = new int[Cells * Cells];
            var inhabited = new bool[Cells * Cells];

            foreach (var (key, snapshot) in map.Chunks)
            {
                var cx = (key.X - leftChunkX) / agg;
                var cz = (key.Z - leftChunkZ) / agg;
                if (cx < 0 || cz < 0 || cx >= Cells || cz >= Cells) continue;
                var index = cz * Cells + cx;
                var argb = snapshot.SurfaceArgb;
                sumR[index] += (int)((argb >> 16) & 0xFF);
                sumG[index] += (int)((argb >> 8) & 0xFF);
                sumB[index] += (int)(argb & 0xFF);
                count[index]++;
                if (snapshot.Inhabited) inhabited[index] = true;
            }

            for (var index = 0; index < count.Length; index++)
            {
                if (count[index] == 0) continue;
                var cx = index % Cells;
                var cz = index / Cells;
                var r = sumR[index] / count[index];
                var g = sumG[index] / count[index];
                var b = sumB[index] / count[index];
                // 提亮一点：真实地表比群系色饱和，压暗的底图会被完全盖住
                var color = 0xFF000000u | (uint)Math.Min(255, r + 18) << 16 | (uint)Math.Min(255, g + 18) << 8 | (uint)Math.Min(255, b + 18);
                FillCell(pixels, cx, cz, color);

                if (markInhabited && inhabited[index])
                    OutlineCell(pixels, cx, cz, 0xFFFFB347);
            }
        }

        // ---- 3) 网格
        if (showGrid)
        {
            // 每 8 格一条：区块级网格在这个尺度下已经密到看不清了
            for (var cell = 0; cell < Cells; cell += 8)
            {
                for (var k = 0; k < Img; k++)
                {
                    Blend(ref pixels[cell * Px * Img + k], 0.22);
                    Blend(ref pixels[k * Img + cell * Px], 0.22);
                }
            }
        }

        // ---- 4) 选区
        if (sel is { } s)
        {
            var x0 = s.X0 * Px;
            var x1 = (s.X1 + 1) * Px - 1;
            var z0 = s.Z0 * Px;
            var z1 = (s.Z1 + 1) * Px - 1;
            if (x0 < 0) x0 = 0;
            if (z0 < 0) z0 = 0;
            if (x1 >= Img) x1 = Img - 1;
            if (z1 >= Img) z1 = Img - 1;

            for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                    Blend(ref pixels[z * Img + x], 0.28);

            for (var x = x0; x <= x1; x++)
            {
                SetPixel(pixels, x, z0, 0xFFFFFFFF);
                SetPixel(pixels, x, z1, 0xFFFFFFFF);
                if (z0 + 1 < Img) SetPixel(pixels, x, z0 + 1, 0xFFFFFFFF);
                if (z1 - 1 >= 0) SetPixel(pixels, x, z1 - 1, 0xFFFFFFFF);
            }
            for (var z = z0; z <= z1; z++)
            {
                SetPixel(pixels, x0, z, 0xFFFFFFFF);
                SetPixel(pixels, x1, z, 0xFFFFFFFF);
                if (x0 + 1 < Img) SetPixel(pixels, x0 + 1, z, 0xFFFFFFFF);
                if (x1 - 1 >= 0) SetPixel(pixels, x1 - 1, z, 0xFFFFFFFF);
            }
        }

        return pixels;
    }

    private static void FillCell(int[] pixels, int cx, int cz, uint argb)
    {
        var x0 = cx * Px;
        var z0 = cz * Px;
        var packed = unchecked((int)argb);
        for (var z = 0; z < Px; z++)
        {
            var row = (z0 + z) * Img + x0;
            for (var x = 0; x < Px; x++)
                pixels[row + x] = packed;
        }
    }

    private static void OutlineCell(int[] pixels, int cx, int cz, uint argb)
    {
        var x0 = cx * Px;
        var z0 = cz * Px;
        for (var k = 0; k < Px; k++)
        {
            SetPixel(pixels, x0 + k, z0, argb);
            SetPixel(pixels, x0 + k, z0 + Px - 1, argb);
            SetPixel(pixels, x0, z0 + k, argb);
            SetPixel(pixels, x0 + Px - 1, z0 + k, argb);
        }
    }

    private static void SetPixel(int[] pixels, int x, int z, uint argb)
    {
        if (x < 0 || z < 0 || x >= Img || z >= Img) return;
        pixels[z * Img + x] = unchecked((int)argb);
    }

    /// <summary>把颜色往黑里压一点（画网格用），不动 alpha。</summary>
    private static void Blend(ref int pixel, double amount)
    {
        var r = (int)(((pixel >> 16) & 0xFF) * (1 - amount));
        var g = (int)(((pixel >> 8) & 0xFF) * (1 - amount));
        var b = (int)((pixel & 0xFF) * (1 - amount));
        pixel = unchecked((int)(0xFF000000 | (uint)r << 16 | (uint)g << 8 | (uint)b));
    }

    // ------------------------------------------------------------------ 开发验证

    /// <summary>供 --shots 使用：把当前视图渲染成 PNG。</summary>
    public async Task SnapAsync(string dir, string name)
    {
        await RenderAsync(0);
        await Task.Delay(60);
        if (_bitmap is null) return;
        Directory.CreateDirectory(dir);
        _bitmap.Save(Path.Combine(dir, name + ".png"));
    }

    /// <summary>供自检使用：直接把内部状态串起来验证一遍。</summary>
    public string DebugSummary()
    {
        var culture = CultureInfo.InvariantCulture;
        return string.Format(culture, "dim={0} scale={1} view=({2},{3}) chunks={4} sel={5}",
            _dim, _scale, _leftChunkX, _leftChunkZ, _map?.ChunkCount ?? 0, Selection() is not null);
    }
}
