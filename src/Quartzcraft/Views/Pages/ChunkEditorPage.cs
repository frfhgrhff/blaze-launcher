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
/// 区块编辑器（交互参考 MCA Selector）。
///
/// 数据全部来自用户选中的真实存档：直接读 <c>region/*.mca</c>，
/// 编辑时也直接写回 .mca。写盘前一定先备份到 <c>&lt;存档&gt;/backups/时间戳/</c>。
///
/// 选择分两种单位：单区块，以及 512×512 区块（16×16 个 region）。
/// 框选只决定 X/Z 平面，Y 范围由左侧输入框决定；重新生成 / 复制 / 粘贴都按这个 Y 段执行。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "页面级位图在 OnNavigatedAway 里释放，页面生命周期由导航控制。")]
public sealed class ChunkEditorPage : PageBase
{
    /// <summary>视口格子数（每格覆盖 _agg 个区块）。</summary>
    private const int Cells = 256;
    /// <summary>每个格子画成 4×4 像素，留出网格和选区描边的空间。</summary>
    private const int Px = 4;
    private const int Img = Cells * Px;
    /// <summary>512×512 区块 = 16×16 个 region。</summary>
    private const int BigUnitChunks = 512;

    private static readonly int[] ZoomLevels = { 1, 2, 4 };
    private static readonly string[] ZoomLabels = { "1 格 = 1 区块", "1 格 = 2×2 区块", "1 格 = 4×4 区块" };
    private static readonly string[] DimLabels = { "主世界", "下界", "末地" };
    private static readonly int[] DimValues = { 0, -1, 1 };

    private enum SelectUnit
    {
        Chunk,
        Block512,
    }

    // ------------------------------------------------------------------ 状态

    private int _zoomIndex;
    private int _agg = 1;
    private int _dim;
    private int _mc;
    private long _seed;
    private bool _hasSeed;
    private int _leftChunkX = -128;
    private int _leftChunkZ = -128;
    private bool _viewPlaced;

    private ChunkMap? _map;
    private bool _busy;
    private int _renderEpoch;

    private List<McInstance> _instances = new();
    private List<WorldService.WorldInfo> _worlds = new();
    private string? _worldPath;
    private string _worldName = "";
    private bool _suppressWorldChange;

    // 图层
    private bool _showSeed = true;
    private bool _showWorld = true;
    private bool _markInhabited = true;
    private bool _showGrid = true;

    // 选区（存区块坐标；Block512 单位下存的是 512 对齐后的块起点）
    private SelectUnit _unit = SelectUnit.Chunk;
    private (int X, int Z)? _selA;
    private (int X, int Z)? _selB;
    private bool _selecting;
    private (int X, int Z)? _hoverChunk;

    // Y 深度
    private int _yMin = ChunkNbt.WorldMinY;
    private int _yMax = ChunkNbt.WorldMaxY;
    private bool _ySyncing;

    // 内存剪贴板（跨页面保留，切维度后仍能粘贴）
    private static ChunkClipboard? _clipboard;

    // 位图
    private WriteableBitmap? _bitmap;
    private readonly int[] _pixels = new int[Img * Img];

    // 拖拽
    private Point? _panOrigin;
    private int _panLeftChunkX, _panLeftChunkZ;

    private string _lastResult = "就绪";

    // ------------------------------------------------------------------ 控件

    private readonly ComboBox _instanceBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
        PlaceholderText = "选择实例（可选）",
    };

    private readonly ComboBox _worldBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
        PlaceholderText = "选择存档",
    };

    private readonly ComboBox _zoomBox = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        FontSize = 12,
    };

    private readonly List<ToggleButton> _dimButtons = new();

    private readonly ToggleButton _unitChunkButton = MakeUnitButton("单区块", true);
    private readonly ToggleButton _unitBigButton = MakeUnitButton("512×512 区块", false);

    private readonly NumericUpDown _yMinBox = new()
    {
        Minimum = ChunkNbt.WorldMinY,
        Maximum = ChunkNbt.WorldMaxY,
        Increment = 16,
        Value = ChunkNbt.WorldMinY,
        Width = 86,
        MinHeight = 34,
        FormatString = "0",
    };

    private readonly NumericUpDown _yMaxBox = new()
    {
        Minimum = ChunkNbt.WorldMinY,
        Maximum = ChunkNbt.WorldMaxY,
        Increment = 16,
        Value = ChunkNbt.WorldMaxY,
        Width = 86,
        MinHeight = 34,
        FormatString = "0",
    };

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
    private readonly TextBlock _clipboardText = new()
    {
        FontSize = 10.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 16,
    };
    private readonly TextBlock _statusBar = new()
    {
        FontSize = 11.5,
        Foreground = Ui.Res("TextSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18,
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

    private Grid _overlayLayer = null!;
    private Border _emptyState = null!;
    private TextBlock _emptyTitle = null!;
    private TextBlock _emptySubtitle = null!;

    private Button? _copyButton;
    private Button? _cutButton;
    private Button? _pasteButton;
    private Button? _regenButton;
    private Button? _undoButton;

    public ChunkEditorPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _mapHost = BuildMapHost();
        Content = BuildRoot();
        WireEvents();
        UpdateEmptyState();
        UpdateControls();
    }

    // ------------------------------------------------------------------ 布局

    private Control BuildRoot()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("352,*"),
            // 不写 RowDefinitions 时高度是「自动」，两列的 ScrollViewer 会撑破可视区
            RowDefinitions = new RowDefinitions("*"),
        };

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

        var mapColumn = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var mapWrap = new Border { Padding = new Thickness(14), Child = _mapHost };
        mapColumn.Children.Add(mapWrap);

        var statusBar = new Border
        {
            Background = Ui.Res("PanelBrush"),
            BorderBrush = Ui.Res("HairlineBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 8),
            Child = _statusBar,
        };
        Grid.SetRow(statusBar, 1);
        mapColumn.Children.Add(statusBar);

        Grid.SetColumn(mapColumn, 1);
        grid.Children.Add(mapColumn);
        return grid;
    }

    private Control BuildSidePanel()
    {
        var panel = new StackPanel { Spacing = 10 };

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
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
        panel.Children.Add(Ui.Wrap(
            "直接读写存档的 region/*.mca。拖动框选，复制 / 剪切 / 粘贴 / 重新生成都会真实落盘；每次写入前自动备份。",
            11.5));

        panel.Children.Add(Ui.Hairline());

        // 实例 / 存档
        panel.Children.Add(Label("实例"));
        panel.Children.Add(_instanceBox);
        panel.Children.Add(Label("存档"));
        panel.Children.Add(_worldBox);

        var choose = Ui.Button("选择存档文件夹…", b => { _ = ChooseWorldAsync(); }, accent: false,
            icon: Ui.Icon(Ico.Folder, 15));
        choose.HorizontalAlignment = HorizontalAlignment.Stretch;
        choose.HorizontalContentAlignment = HorizontalAlignment.Center;
        panel.Children.Add(choose);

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
        panel.Children.Add(Label("视图缩放"));
        _zoomBox.ItemsSource = ZoomLabels.ToList();
        _zoomBox.SelectedIndex = _zoomIndex;
        panel.Children.Add(_zoomBox);

        // 选择单位
        panel.Children.Add(Label("选择单位"));
        var unitRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6 };
        unitRow.Children.Add(_unitChunkButton);
        Grid.SetColumn(_unitBigButton, 1);
        unitRow.Children.Add(_unitBigButton);
        panel.Children.Add(unitRow);
        panel.Children.Add(Ui.Wrap("512×512 区块 = 16×16 个 region；切换时按当前单位吸附。", 10.5, "TextMutedBrush"));

        // Y 范围
        panel.Children.Add(Label("Y 范围（方块高度）"));
        var yRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        yRow.Children.Add(_yMinBox);
        yRow.Children.Add(new TextBlock
        {
            Text = "到",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        yRow.Children.Add(_yMaxBox);
        var fullY = Ui.Button("全高", _ => SetFullHeight());
        fullY.Padding = new Thickness(9, 5);
        yRow.Children.Add(fullY);
        panel.Children.Add(yRow);
        panel.Children.Add(Ui.Wrap("按 16 格 section 对齐；重新生成 / 复制 / 粘贴只作用于这个 Y 段。",
            10.5, "TextMutedBrush"));

        panel.Children.Add(Ui.Hairline());

        // 图层
        panel.Children.Add(Label("图层"));
        panel.Children.Add(Check("存档地表（真实区块）", _showWorld, v => { _showWorld = v; ScheduleRender(0); }));
        panel.Children.Add(Check("种子群系（底图，可选）", _showSeed, v => { _showSeed = v; ScheduleRender(0); }));
        panel.Children.Add(Check("标出玩家活动过的区块", _markInhabited, v => { _markInhabited = v; ScheduleRender(0); }));
        panel.Children.Add(Check("区块网格", _showGrid, v => { _showGrid = v; ScheduleRender(0); }));

        panel.Children.Add(Ui.Hairline());

        // 选区
        panel.Children.Add(_selTitle);
        panel.Children.Add(_selStats);

        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _copyButton = Ui.Button("复制", b => { _ = CopySelectedAsync(); }, icon: Ui.Icon(Ico.Copy, 15));
        _cutButton = Ui.Button("剪切", b => { _ = CutSelectedAsync(); }, icon: Ui.Icon(Ico.Eraser, 15));
        row1.Children.Add(_copyButton);
        row1.Children.Add(_cutButton);
        panel.Children.Add(row1);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _pasteButton = Ui.Button("粘贴（鼠标处）", b => { _ = PasteAsync(); }, icon: Ui.Icon(Ico.Plus, 15));
        _regenButton = Ui.Button("重新生成", b => { _ = RegenerateSelectedAsync(); }, icon: Ui.Icon(Ico.Refresh, 15));
        row2.Children.Add(_pasteButton);
        row2.Children.Add(_regenButton);
        panel.Children.Add(row2);

        _undoButton = Ui.Button("撤销上一步", b => { _ = UndoAsync(); }, icon: Ui.Icon(Ico.Refresh, 15));
        panel.Children.Add(_undoButton);

        var row3 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row3.Children.Add(Ui.Button("全选可见", _ => SelectVisible()));
        row3.Children.Add(Ui.Button("清空选择", _ =>
        {
            _selA = null;
            _selB = null;
            UpdateControls();
            ScheduleRender(0);
        }));
        panel.Children.Add(row3);

        panel.Children.Add(_clipboardText);
        panel.Children.Add(Ui.Hairline());

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tools.Children.Add(Ui.Button("重新扫描", b => { _ = ReloadMapAsync(); }, icon: Ui.Icon(Ico.Refresh, 15)));
        tools.Children.Add(Ui.Button("回到出生点", _ => Recenter()));
        panel.Children.Add(tools);

        panel.Children.Add(_progress);
        panel.Children.Add(_status);

        return panel;
    }

    private static ToggleButton MakeUnitButton(string text, bool isChecked) => new()
    {
        Content = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Padding = new Thickness(0, 6),
        CornerRadius = new CornerRadius(7),
        BorderThickness = new Thickness(1),
        IsChecked = isChecked,
    };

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

        _overlayLayer = new Grid();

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
        _overlayLayer.Children.Add(readout);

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
        _overlayLayer.Children.Add(scalePill);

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
                Text = "左键拖动框选 · 右键拖动平移 · 滚轮缩放",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse("#B0FFFFFF")),
            },
        };
        _overlayLayer.Children.Add(hint);

        var legend = new StackPanel { Spacing = 4 };
        legend.Children.Add(LegendRow("#6FA35A", "真实地表（存档里存在）"));
        legend.Children.Add(LegendRow("#FFB347", "玩家活动过的区块"));
        legend.Children.Add(LegendRow("#FF8C1A", "当前选区"));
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
        _overlayLayer.Children.Add(legendBox);
        inner.Children.Add(_overlayLayer);

        _emptyState = BuildEmptyState();
        inner.Children.Add(_emptyState);

        return new Border
        {
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#0E1116")),
            Child = inner,
        };
    }

    private Border BuildEmptyState()
    {
        var panel = new StackPanel
        {
            Spacing = 10,
            MaxWidth = 430,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        panel.Children.Add(new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = Ui.Icon(Ico.Folder, 24, "AccentBrush"),
        });

        _emptyTitle = new TextBlock
        {
            Text = "还没有选择存档",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 24.8,   // 中文长句需要更宽松的行高
            TextAlignment = TextAlignment.Center,
        };
        panel.Children.Add(_emptyTitle);

        _emptySubtitle = new TextBlock
        {
            Text = "选择一个包含 level.dat 的存档目录，编辑器会直接读取 region/*.mca 渲染真实区块。",
            FontSize = 12,
            Foreground = Ui.Res("TextSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18.6,   // 中文长句需要更宽松的行高
            TextAlignment = TextAlignment.Center,
        };
        panel.Children.Add(_emptySubtitle);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        };
        actions.Children.Add(Ui.Button("选择存档文件夹…", b => { _ = ChooseWorldAsync(); }, accent: true,
            icon: Ui.Icon(Ico.Folder, 15, "TextPrimaryBrush")));
        actions.Children.Add(Ui.Button("重新扫描", b => { _ = ReloadMapAsync(); },
            icon: Ui.Icon(Ico.Refresh, 15)));
        panel.Children.Add(actions);

        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F20E1116")),
            Child = panel,
        };
    }

    private static Control LegendRow(string color, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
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
        _zoomBox.SelectionChanged += (_, _) =>
        {
            if (_zoomBox.SelectedIndex < 0 || _zoomBox.SelectedIndex == _zoomIndex) return;
            SetZoom(_zoomBox.SelectedIndex, null);
        };

        _unitChunkButton.Click += (_, _) => SetUnit(SelectUnit.Chunk);
        _unitBigButton.Click += (_, _) => SetUnit(SelectUnit.Block512);

        _yMinBox.ValueChanged += (_, _) => OnYChanged(_yMinBox);
        _yMaxBox.ValueChanged += (_, _) => OnYChanged(_yMaxBox);

        _mapHost.PointerPressed += OnMapPressed;
        _mapHost.PointerMoved += OnMapMoved;
        _mapHost.PointerReleased += OnMapReleased;
        _mapHost.PointerWheelChanged += OnMapWheel;
    }

    // ------------------------------------------------------------------ 生命周期

    public override async Task LoadAsync()
    {
        if (!SeedMapNative.Available)
            _status.Text = "cubiomes.dll 未加载：" + (SeedMapNative.Error ?? "文件缺失") +
                           "\n种子底图不可用，但存档图层与区块编辑不受影响。";

        try
        {
            _instances = await App.Instances.ScanAsync();
            _instanceBox.ItemsSource = _instances.Select(i => i.DisplayName ?? i.Name).ToList();
            if (_instances.Count > 0)
            {
                _instanceBox.SelectedIndex = 0;
            }
            else
            {
                _status.Text = "还没有实例。也可以直接点「选择存档文件夹…」打开任意存档。";
            }
        }
        catch (Exception ex)
        {
            _status.Text = "扫描实例失败：" + ex.Message;
        }

        UpdateEmptyState();
        UpdateControls();
    }

    public override void OnNavigatedAway()
    {
        // 必须先摘掉 Image.Source 再 Dispose：页面切换有交叉淡变，旧页面还会留在
        // PagePrev 里被布局系统测量一次，此时 Source 指向已释放的位图会直接
        // NullReferenceException（Bitmap.get_Size），整个启动器闪退。
        if (_image is not null) _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    // ------------------------------------------------------------------ 存档选择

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

        _suppressWorldChange = true;
        _worldBox.ItemsSource = _worlds.Count == 0
            ? new List<string> { "（这个实例没有存档）" }
            : _worlds.Select(w => w.Name).ToList();

        // 不自动打开第一个存档：存档是用户选的，没选之前保持空状态。
        _worldBox.SelectedIndex = -1;
        _suppressWorldChange = false;

        ClearWorld(_worlds.Count == 0
            ? "这个实例还没有存档。也可以直接选择任意存档文件夹。"
            : "选择这个实例里的一个存档，或直接选择任意存档文件夹。");
    }

    private async Task ChooseWorldAsync()
    {
        var path = await FilePicker.PickFolderAsync(Shell, "选择存档（包含 level.dat 的目录）");
        if (string.IsNullOrEmpty(path)) return;

        var info = InspectWorld(path);
        if (info is null)
        {
            Toast.Show(Shell, "这个目录里没有 level.dat，不是有效的存档目录。", ToastKind.Error, 6000);
            return;
        }

        _worlds.RemoveAll(w => string.Equals(Normalize(w.Path), Normalize(path), StringComparison.OrdinalIgnoreCase));
        _worlds.Insert(0, info);

        _suppressWorldChange = true;
        _worldBox.ItemsSource = _worlds.Select(w => w.Name).ToList();
        _worldBox.SelectedIndex = 0;
        _suppressWorldChange = false;

        await ApplyWorldAsync();
    }

    private WorldService.WorldInfo? InspectWorld(string path)
    {
        var levelDat = Path.Combine(path, "level.dat");
        if (!File.Exists(levelDat)) return null;

        var folder = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var info = new WorldService.WorldInfo
        {
            Path = path,
            Folder = folder,
            Name = folder,
            HasLevelDat = true,
            IconPath = Path.Combine(path, "icon.png"),
        };

        try
        {
            var settings = App.Worlds.ReadSettings(path);
            if (!string.IsNullOrWhiteSpace(settings.Name)) info.Name = settings.Name;
            info.Seed = settings.Seed;
            info.HasLevelDat = true;
        }
        catch (Exception ex)
        {
            Log.Warn("Chunk", $"读取 level.dat 失败：{ex.Message}");
        }

        try
        {
            var root = NbtIO.ReadFile(levelDat);
            var data = root["Data"] as NbtCompound ?? root;
            if (data["Version"] is NbtCompound version && version.TryGetString("Name", out var name))
                info.Version = name;
            else if (data.TryGetString("Version", out var text)) info.Version = text;
        }
        catch
        {
            // 版本只影响种子底图；读不出来仍然可以编辑真实区块
        }

        return info;
    }

    private async Task ApplyWorldAsync()
    {
        if (_suppressWorldChange) return;
        if (_worlds.Count == 0)
        {
            ClearWorld("这个实例还没有存档。也可以直接选择任意存档文件夹。");
            return;
        }
        if (_worldBox.SelectedIndex < 0 || _worldBox.SelectedIndex >= _worlds.Count)
        {
            ClearWorld("先选择一个存档。");
            return;
        }

        var world = _worlds[_worldBox.SelectedIndex];
        _worldPath = world.Path;
        _worldName = world.Name;
        _seed = world.Seed;
        _hasSeed = true;
        _mc = SeedMapNative.ResolveVersion(world.Version);
        _viewPlaced = false;
        _selA = null;
        _selB = null;
        Recenter();
        await ReloadMapAsync();
    }

    private void ClearWorld(string message)
    {
        _map = null;
        _worldPath = null;
        _worldName = "";
        _seed = 0;
        _hasSeed = false;
        _selA = null;
        _selB = null;
        _status.Text = message;
        _lastResult = "就绪";
        UpdateEmptyState();
        UpdateControls();
        ScheduleRender(0);
    }

    private async Task ReloadMapAsync()
    {
        if (_worldPath is null || _worldBox.SelectedIndex < 0 || _worldBox.SelectedIndex >= _worlds.Count)
        {
            _map = null;
            UpdateEmptyState();
            UpdateControls();
            ScheduleRender(0);
            return;
        }

        var regionDir = ChunkMap.DimRegionDir(_worldPath, _dim);
        _worldName = _worldBox.SelectedIndex < _worlds.Count ? _worlds[_worldBox.SelectedIndex].Name : _worldName;

        if (!Directory.Exists(regionDir))
        {
            _map = null;
            _status.Text = $"这个维度还没有生成过：{regionDir} 不存在。";
            UpdateEmptyState();
            UpdateControls();
            ScheduleRender(0);
            return;
        }

        _busy = true;
        _progress.IsVisible = true;
        _status.Text = "正在读取真实区块…（首次会解析每个区块的 NBT，之后走缓存）";
        UpdateControls();

        try
        {
            var worldPath = _worldPath;
            var map = await Task.Run(() =>
            {
                var lastReport = 0;
                return ChunkMap.Load(regionDir, worldPath, (done, total) =>
                {
                    // 只在进度有明显变化时回 UI 线程，几万次调度会把界面拖死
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

            _lastResult = map.ChunkCount == 0 ? "这个维度没有区块" :
                $"已载入 {map.ChunkCount:N0} 个区块 · {map.RegionCount} 个区域文件";
            _status.Text = _lastResult;
        }
        catch (Exception ex)
        {
            _map = null;
            _status.Text = "读取区块失败：" + ex.Message;
            _lastResult = "读取失败";
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
        }

        UpdateEmptyState();
        UpdateControls();
        ScheduleRender(0);
    }

    private void SetDimension(int dim)
    {
        if (_dim == dim)
        {
            SyncDimButtons();
            return;
        }
        _dim = dim;
        SyncDimButtons();
        _selA = null;
        _selB = null;
        _hoverChunk = null;
        _viewPlaced = false;
        Recenter();
        _ = ReloadMapAsync();
    }

    private void SyncDimButtons()
    {
        for (var i = 0; i < _dimButtons.Count; i++)
            _dimButtons[i].IsChecked = DimValues[i] == _dim;
    }

    private void SetZoom(int index, Point? anchor)
    {
        // 缩放时尽量让指针下的那块地方不动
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

        _zoomIndex = Math.Clamp(index, 0, ZoomLevels.Length - 1);
        _agg = ZoomLevels[_zoomIndex];
        _zoomBox.SelectedIndex = _zoomIndex;

        if (keepChunkX is { } cx && keepChunkZ is { } cz)
        {
            _leftChunkX = cx - Cells * _agg / 2;
            _leftChunkZ = cz - Cells * _agg / 2;
        }
        ScheduleRender(0);
    }

    private void Recenter()
    {
        var spawn = _hasSeed && SeedMapNative.Available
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
    /// 对准「存档实际覆盖的范围」。出生点往往是地图角落，打开就是一片空白，
    /// 用户还得自己拖半天才找到家。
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

    // ------------------------------------------------------------------ 选择单位 / Y 范围

    private int UnitSize => _unit == SelectUnit.Block512 ? BigUnitChunks : 1;

    private string UnitText => _unit == SelectUnit.Block512 ? "512×512 区块" : "单区块";

    private void SetUnit(SelectUnit unit)
    {
        if (_unit == unit)
        {
            SyncUnitButtons();
            return;
        }

        _unit = unit;
        if (Selection() is { } old)
        {
            _selA = Snap(old.X0, old.Z0);
            _selB = Snap(old.X1, old.Z1);
        }
        SyncUnitButtons();

        // 512 单位需要更大的视野，自动放到最大跨度，省得用户自己滚半天
        if (unit == SelectUnit.Block512 && _zoomIndex < ZoomLevels.Length - 1)
            SetZoom(ZoomLevels.Length - 1, null);

        UpdateControls();
        ScheduleRender(0);
    }

    private void SyncUnitButtons()
    {
        _unitChunkButton.IsChecked = _unit == SelectUnit.Chunk;
        _unitBigButton.IsChecked = _unit == SelectUnit.Block512;
    }

    private void OnYChanged(NumericUpDown source)
    {
        if (_ySyncing) return;
        _ySyncing = true;
        try
        {
            var min = (int)(_yMinBox.Value ?? ChunkNbt.WorldMinY);
            var max = (int)(_yMaxBox.Value ?? ChunkNbt.WorldMaxY);

            if (source == _yMinBox && min > max) max = min;
            else if (source == _yMaxBox && max < min) min = max;

            min = Math.Clamp(min, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY);
            max = Math.Clamp(max, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY);

            _yMin = min;
            _yMax = max;
            _yMinBox.Value = min;
            _yMaxBox.Value = max;
        }
        finally
        {
            _ySyncing = false;
        }

        UpdateControls();
    }

    private void SetFullHeight()
    {
        _yMin = ChunkNbt.WorldMinY;
        _yMax = ChunkNbt.WorldMaxY;
        _ySyncing = true;
        try
        {
            _yMinBox.Value = _yMin;
            _yMaxBox.Value = _yMax;
        }
        finally
        {
            _ySyncing = false;
        }
        UpdateControls();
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
        if (_map is null) return;
        if (ToCell(e.GetPosition(_mapHost), clamp: false) is not { } cell) return;

        var chunk = ToChunk(cell.X, cell.Z);
        var snapped = Snap(chunk.X, chunk.Z);
        _selecting = true;
        _selA = snapped;
        _selB = snapped;
        _hoverChunk = chunk;
        e.Pointer.Capture(_mapHost);
        UpdateStatusBar(detailed: false);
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
            var chunk = ToChunkClamped(pos);
            var snapped = Snap(chunk.X, chunk.Z);
            _hoverChunk = chunk;
            if (_selB != snapped)
            {
                _selB = snapped;
                ScheduleRender(0);
            }
            UpdateStatusBar(detailed: false);
            UpdateReadout(chunk.X, chunk.Z);
            return;
        }

        if (ToCell(pos, clamp: false) is { } hover)
        {
            var chunk = ToChunk(hover.X, hover.Z);
            _hoverChunk = chunk;
            UpdateReadout(chunk.X, chunk.Z);
        }
        else
        {
            _hoverChunk = null;
        }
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
        ScheduleRender(0);
    }

    private void OnMapWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < 0.01) return;
        var next = _zoomIndex + (e.Delta.Y > 0 ? -1 : 1);
        next = Math.Clamp(next, 0, ZoomLevels.Length - 1);
        if (next == _zoomIndex) return;
        SetZoom(next, e.GetPosition(_mapHost));
        e.Handled = true;
    }

    private (int X, int Z) Snap(int chunkX, int chunkZ)
    {
        var size = UnitSize;
        return (ChunkNbt.FloorDiv(chunkX, size) * size, ChunkNbt.FloorDiv(chunkZ, size) * size);
    }

    private (int X0, int Z0, int X1, int Z1)? Selection()
    {
        if (_selA is not { } a || _selB is not { } b) return null;
        var size = UnitSize;
        return (Math.Min(a.X, b.X), Math.Min(a.Z, b.Z),
                Math.Max(a.X, b.X) + size - 1, Math.Max(a.Z, b.Z) + size - 1);
    }

    private List<(int X, int Z)> ChunksInSelection()
    {
        if (_map is null || Selection() is not { } sel) return new List<(int X, int Z)>();
        var result = new List<(int X, int Z)>();
        foreach (var key in _map.Chunks.Keys)
        {
            if (key.X < sel.X0 || key.X > sel.X1 || key.Z < sel.Z0 || key.Z > sel.Z1) continue;
            result.Add(key);
        }
        return result;
    }

    private void SelectVisible()
    {
        if (_map is null) return;
        var x0 = _leftChunkX;
        var z0 = _leftChunkZ;
        var x1 = _leftChunkX + Cells * _agg - 1;
        var z1 = _leftChunkZ + Cells * _agg - 1;
        _selA = Snap(x0, z0);
        _selB = Snap(x1, z1);
        UpdateControls();
        ScheduleRender(0);
    }

    private (int X, int Z)? ToCell(Point pos, bool clamp)
    {
        var (u, v) = ToCellFraction(pos);
        if (!clamp && (u is < 0 or >= 1 || v is < 0 or >= 1)) return null;

        var cx = (int)Math.Floor(u * Cells);
        var cz = (int)Math.Floor(v * Cells);
        if (clamp)
        {
            cx = Math.Clamp(cx, 0, Cells - 1);
            cz = Math.Clamp(cz, 0, Cells - 1);
        }
        else if (cx < 0 || cz < 0 || cx >= Cells || cz >= Cells)
        {
            return null;
        }
        return (cx, cz);
    }

    private (int X, int Z) ToChunk(int cellX, int cellZ) =>
        (_leftChunkX + cellX * _agg, _leftChunkZ + cellZ * _agg);

    private (int X, int Z) ToChunkClamped(Point pos) =>
        ToCell(pos, clamp: true) is { } cell ? ToChunk(cell.X, cell.Z) : (_leftChunkX, _leftChunkZ);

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
        var detail = "";
        if (_map is not null && _map.Chunks.TryGetValue((cx, cz), out var snapshot))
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

        if (_agg > 1) detail += $"\n一格覆盖 {_agg}×{_agg} 区块";

        _readout.Text = $"区块 {cx}, {cz}   方块 {cx * 16}, {cz * 16}\nY {_yMin}…{_yMax}{detail}";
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

    // ------------------------------------------------------------------ 操作

    private async Task CopySelectedAsync()
    {
        if (_map is null || Selection() is null)
        {
            Toast.Show(Shell, "先在图上框选区块", ToastKind.Info);
            return;
        }
        var chunks = ChunksInSelection();
        if (chunks.Count == 0)
        {
            Toast.Show(Shell, "选区里没有已生成的区块", ToastKind.Info);
            return;
        }

        var map = _map;
        var yMin = _yMin;
        var yMax = _yMax;
        var label = _worldName;
        _busy = true;
        _progress.IsVisible = true;
        UpdateControls();
        try
        {
            var clip = await Task.Run(() => map.CopyChunks(chunks, yMin, yMax, label));
            if (!clip.Ok)
            {
                ReportError(clip.Error ?? "复制失败");
                return;
            }
            _clipboard = clip;
            Report($"已复制 {clip.Count:N0} 个区块 · {clip.SizeX}×{clip.SizeZ} · Y {clip.YMin}…{clip.YMax}",
                success: true);
        }
        catch (Exception ex)
        {
            ReportError("复制失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
        }
    }

    private async Task CutSelectedAsync()
    {
        if (_map is null || Selection() is null)
        {
            Toast.Show(Shell, "先在图上框选区块", ToastKind.Info);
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

        var full = ChunkNbt.CoversFullHeight(_yMin, _yMax);
        var effect = full
            ? "整列区块会从 region 文件中删除，下次进游戏按种子重新生成。"
            : $"只清空 Y {_yMin}…{_yMax} 范围内的方块，范围外原样保留。";
        var ok = await ConfirmDialog.ShowAsync(Shell, "剪切区块",
            $"先复制 {chunks.Count:N0} 个区块到剪贴板，再把它们从存档中删除。\n\n{effect}\n\n" +
            "写入前会把受影响的 .mca 备份到 backups/时间戳/。",
            $"剪切 {chunks.Count:N0} 个区块", danger: true);
        if (!ok) return;

        var map = _map;
        var yMin = _yMin;
        var yMax = _yMax;
        var label = _worldName;

        _busy = true;
        _progress.IsVisible = true;
        UpdateControls();
        try
        {
            var clip = await Task.Run(() => map.CopyChunks(chunks, yMin, yMax, label));
            if (!clip.Ok)
            {
                ReportError(clip.Error ?? "复制失败，未删除任何区块");
                return;
            }
            _clipboard = clip;

            var result = await Task.Run(() => map.Regenerate(chunks, yMin, yMax));
            if (!result.Ok)
            {
                ReportError(result.Error ?? "剪切失败");
                return;
            }
            Report($"已剪切 {clip.Count:N0} 个区块 · {DescribeResult(result)}", success: true);
            _selA = null;
            _selB = null;
        }
        catch (Exception ex)
        {
            ReportError("剪切失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
            ScheduleRender(0);
        }
    }

    private async Task PasteAsync()
    {
        if (_clipboard is null || !_clipboard.Ok)
        {
            Toast.Show(Shell, "剪贴板是空的，先复制或剪切区块", ToastKind.Info);
            return;
        }
        if (_map is null)
        {
            Toast.Show(Shell, "先打开一个存档", ToastKind.Warning);
            return;
        }
        if (_hoverChunk is not { } anchor)
        {
            Toast.Show(Shell, "把鼠标移到地图上，再点粘贴", ToastKind.Info);
            return;
        }
        if (App.Launch.IsRunning)
        {
            Toast.Show(Shell, "游戏正在运行，先退出游戏再改存档", ToastKind.Warning, 5000);
            return;
        }

        var clip = _clipboard;
        var x1 = anchor.X + clip.SizeX - 1;
        var z1 = anchor.Z + clip.SizeZ - 1;
        var ok = await ConfirmDialog.ShowAsync(Shell, "粘贴区块",
            $"把剪贴板里的 {clip.Count:N0} 个区块粘贴到 X {anchor.X}…{x1} · Z {anchor.Z}…{z1}。\n\n" +
            $"Y 范围 {clip.YMin}…{clip.YMax}（{(clip.FullHeight ? "整列覆盖" : "只替换该 Y 段的 section")}）。\n" +
            "目标位置已有区块会被覆盖。写入前会自动备份受影响的 .mca。",
            "粘贴", danger: true);
        if (!ok) return;

        var map = _map;
        var targetX = anchor.X;
        var targetZ = anchor.Z;
        await ExecuteEditAsync(
            () => map.Paste(clip, targetX, targetZ),
            $"已粘贴 {clip.Count:N0} 个区块到 X {targetX}…{x1} · Z {targetZ}…{z1}");
    }

    private async Task RegenerateSelectedAsync()
    {
        if (_map is null || Selection() is null)
        {
            Toast.Show(Shell, "先在图上框选区块", ToastKind.Info);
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

        var full = ChunkNbt.CoversFullHeight(_yMin, _yMax);
        var effect = full
            ? "这些区块会从 region 文件中删除，下次进游戏按种子重新生成 —— 建筑、箱子、刷怪笼都会消失。"
            : $"只清空 Y {_yMin}…{_yMax} 范围内的方块；范围外保留。";
        var ok = await ConfirmDialog.ShowAsync(Shell, "重新生成区块",
            $"将重新生成 {chunks.Count:N0} 个区块。\n\n{effect}\n\n" +
            "写入前会把受影响的 .mca 备份到 backups/时间戳/，失败会报错并回滚。",
            $"重新生成 {chunks.Count:N0} 个区块", danger: true);
        if (!ok) return;

        var map = _map;
        var yMin = _yMin;
        var yMax = _yMax;
        var count = chunks.Count;
        await ExecuteEditAsync(
            () => map.Regenerate(chunks, yMin, yMax),
            $"已重新生成 {count:N0} 个区块（Y {yMin}…{yMax}）");
    }

    private async Task UndoAsync()
    {
        if (_map is null || !_map.CanUndo)
        {
            Toast.Show(Shell, "没有可撤销的操作", ToastKind.Info);
            return;
        }

        var map = _map;
        _busy = true;
        _progress.IsVisible = true;
        UpdateControls();
        try
        {
            var error = await Task.Run(() => map.Undo());
            if (error is null)
            {
                Report("已撤销上一步", success: true);
                _selA = null;
                _selB = null;
            }
            else
            {
                ReportError(error);
            }
        }
        catch (Exception ex)
        {
            ReportError("撤销失败：" + ex.Message);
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
        UpdateControls();

        try
        {
            var result = await Task.Run(action);
            if (!result.Ok)
            {
                ReportError(result.Error ?? "操作失败");
                return;
            }

            var message = successText;
            if (!string.IsNullOrEmpty(result.BackupPath))
                message += " · 备份：" + ShortenPath(result.BackupPath);

            Report(message, success: true);
            _selA = null;
            _selB = null;
        }
        catch (Exception ex)
        {
            ReportError("写入失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            _progress.IsVisible = false;
            UpdateControls();
            ScheduleRender(0);
        }
    }

    private static string DescribeResult(EditResult result)
    {
        var text = $"{result.RegionsTouched} 个区域文件";
        if (!string.IsNullOrEmpty(result.BackupPath))
            text += " · 备份：" + ShortenPath(result.BackupPath);
        return text;
    }

    private static string ShortenPath(string path)
    {
        if (path.Length <= 64) return path;
        return "…" + path[^61..];
    }

    private void Report(string message, bool success = false)
    {
        _lastResult = message;
        _status.Text = message;
        UpdateStatusBar();
        Toast.Show(Shell, message, success ? ToastKind.Success : ToastKind.Info, 6000);
    }

    private void ReportError(string message)
    {
        _lastResult = "失败：" + message;
        _status.Text = message;
        UpdateStatusBar();
        Toast.Show(Shell, message, ToastKind.Error, 8000);
    }

    // ------------------------------------------------------------------ 状态 / 启用

    private void UpdateControls()
    {
        var hasMap = _map is not null;
        var hasSelection = hasMap && Selection() is not null;
        var editable = hasMap && !_busy;

        if (_copyButton is not null) _copyButton.IsEnabled = hasSelection && editable;
        if (_cutButton is not null) _cutButton.IsEnabled = hasSelection && editable;
        if (_pasteButton is not null) _pasteButton.IsEnabled = _clipboard?.Ok == true && editable;
        if (_regenButton is not null) _regenButton.IsEnabled = hasSelection && editable;
        if (_undoButton is not null) _undoButton.IsEnabled = _map?.CanUndo == true && !_busy;

        _clipboardText.Text = _clipboard is null
            ? "剪贴板：空"
            : $"剪贴板：{_clipboard.SizeX}×{_clipboard.SizeZ} 区块 · Y {_clipboard.YMin}…{_clipboard.YMax} · " +
              $"{_clipboard.Count:N0} 个 · {_clipboard.Created:HH:mm:ss}";

        if (hasMap)
        {
            _scaleReadout.Text = $"{ZoomLevels[_zoomIndex]} 区块/格 · 视图 {Cells * _agg} 区块";
            _overlayLayer.IsVisible = true;
        }
        else
        {
            _overlayLayer.IsVisible = false;
        }

        if (!hasMap)
        {
            _selTitle.Text = "选区";
            _selStats.Text = "先在左边选一个存档，或直接拖动框选真实区块。";
        }
        else if (Selection() is not { } sel)
        {
            _selTitle.Text = "选区";
            _selStats.Text =
                $"当前维度共 {_map!.ChunkCount:N0} 个区块。\n" +
                "在图上左键拖动框选；Y 范围决定操作作用的深度。";
        }
        else
        {
            var width = sel.X1 - sel.X0 + 1;
            var height = sel.Z1 - sel.Z0 + 1;
            var exist = ChunksInSelection();
            var inhabited = exist.Count(k => _map!.Chunks.TryGetValue(k, out var s) && s.Inhabited);

            _selTitle.Text = $"选区 {width}×{height} 区块 · {UnitText}";
            _selStats.Text =
                $"区块 X {sel.X0}…{sel.X1} · Z {sel.Z0}…{sel.Z1}\n" +
                $"Y {_yMin}…{_yMax}（按 section 对齐）\n" +
                $"已生成 {exist.Count:N0} 个，其中 {inhabited:N0} 个玩家活动过";
        }

        UpdateStatusBar();
        UpdateEmptyState();
    }

    private void UpdateStatusBar(bool detailed = true)
    {
        if (_map is null)
        {
            _statusBar.Text = "未载入存档 · 选择一个包含 level.dat 的存档目录";
            return;
        }

        if (Selection() is not { } sel)
        {
            _statusBar.Text =
                $"当前维度 {_map.ChunkCount:N0} 个区块 · Y {_yMin}…{_yMax} · " +
                $"单位 {UnitText} · {_lastResult}";
            return;
        }

        var width = sel.X1 - sel.X0 + 1;
        var height = sel.Z1 - sel.Z0 + 1;
        var prefix = _selecting
            ? $"框选中 {width}×{height} 区块 · X {sel.X0}…{sel.X1} · Z {sel.Z0}…{sel.Z1} · Y {_yMin}…{_yMax}"
            : $"选中 {width}×{height} 区块 · X {sel.X0}…{sel.X1} · Z {sel.Z0}…{sel.Z1} · Y {_yMin}…{_yMax}";

        if (detailed)
        {
            var exist = ChunksInSelection();
            var inhabited = exist.Count(k => _map.Chunks.TryGetValue(k, out var s) && s.Inhabited);
            prefix += $" · 已生成 {exist.Count:N0} 个（玩家活动 {inhabited:N0} 个）";
        }

        prefix += $" · 单位 {UnitText} · {_lastResult}";
        _statusBar.Text = prefix;
    }

    private void UpdateEmptyState()
    {
        if (_emptyState is null) return;
        var visible = _map is null || _map.ChunkCount == 0;
        _emptyState.IsVisible = visible;
        if (!visible) return;

        if (_worldPath is null)
        {
            _emptyTitle.Text = "还没有选择存档";
            _emptySubtitle.Text = "选择一个包含 level.dat 的存档目录，编辑器会直接读取 region/*.mca 渲染真实区块。" +
                                  "\n没有存档时不会显示任何示例世界。";
        }
        else
        {
            _emptyTitle.Text = "这个维度没有可编辑的区块";
            _emptySubtitle.Text = $"已选择存档「{_worldName}」，但 {ChunkMap.DimRegionDir(_worldPath, _dim)} 里还没有区块。" +
                                  "\n进游戏生成地形，或切换到其他维度。";
        }
    }

    // ------------------------------------------------------------------ 渲染

    private void ScheduleRender(int delayMs)
        => _ = RenderAsync(delayMs);

    private async Task RenderAsync(int delayMs)
    {
        if (delayMs > 0) await Task.Delay(delayMs);
        var epoch = ++_renderEpoch;

        var zoom = ZoomLevels[_zoomIndex];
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

        var pixels = await Task.Run(() => Compose(zoom, agg, leftChunkX, leftChunkZ,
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

        _scaleReadout.Text = $"{ZoomLevels[_zoomIndex]} 区块/格 · 视图 {Cells * agg} 区块";

        // 鼠标还没移上来时读数是一块空的黑色胶囊，默认指向视图中心
        if (string.IsNullOrEmpty(_readout.Text))
        {
            var cx = leftChunkX + Cells * agg / 2;
            var cz = leftChunkZ + Cells * agg / 2;
            UpdateReadout(cx, cz);
        }
    }

    private static int[] Compose(int zoom, int agg, int leftChunkX, int leftChunkZ,
        bool showSeed, bool showWorld, bool markInhabited, bool showGrid,
        int mc, long seed, int dim, ChunkMap? map, (int X0, int Z0, int X1, int Z1)? sel)
    {
        var pixels = new int[Img * Img];
        var leftBlockX = leftChunkX * 16;
        var leftBlockZ = leftChunkZ * 16;

        // ---- 1) 种子群系底图（没有存档也能当参考，但空状态会盖住）
        var biomeGrid = showSeed && seed != 0 && SeedMapNative.Available
            ? SeedMapNative.GenerateBiomes(mc, seed, dim, zoom * 16, leftBlockX, leftBlockZ, Cells, Cells, false)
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
                    // 底图压暗一点：它只是参考，真实数据要更醒目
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
                var cx = ChunkNbt.FloorDiv(key.X - leftChunkX, agg);
                var cz = ChunkNbt.FloorDiv(key.Z - leftChunkZ, agg);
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
                var color = 0xFF000000u | (uint)Math.Min(255, r + 18) << 16 |
                            (uint)Math.Min(255, g + 18) << 8 | (uint)Math.Min(255, b + 18);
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

        // ---- 4) 选区：橙色半透明填充 + 橙色描边
        if (sel is { } s)
        {
            var pixelsPerChunk = (double)Px / agg;
            var x0 = (int)Math.Floor((s.X0 - leftChunkX) * pixelsPerChunk);
            var z0 = (int)Math.Floor((s.Z0 - leftChunkZ) * pixelsPerChunk);
            var x1 = (int)Math.Ceiling((s.X1 + 1 - leftChunkX) * pixelsPerChunk) - 1;
            var z1 = (int)Math.Ceiling((s.Z1 + 1 - leftChunkZ) * pixelsPerChunk) - 1;

            if (x0 < 0) x0 = 0;
            if (z0 < 0) z0 = 0;
            if (x1 >= Img) x1 = Img - 1;
            if (z1 >= Img) z1 = Img - 1;

            if (x1 >= x0 && z1 >= z0)
            {
                for (var z = z0; z <= z1; z++)
                    for (var x = x0; x <= x1; x++)
                        BlendOver(ref pixels[z * Img + x], 0x33FF8C1A);

                DrawOutline(pixels, x0, z0, x1, z1, 2, 0xFFFF8C1A);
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

    private static void DrawOutline(int[] pixels, int x0, int z0, int x1, int z1, int thickness, uint argb)
    {
        for (var t = 0; t < thickness; t++)
        {
            var left = x0 + t;
            var right = x1 - t;
            var top = z0 + t;
            var bottom = z1 - t;
            if (left > right || top > bottom) break;

            for (var x = left; x <= right; x++)
            {
                SetPixel(pixels, x, top, argb);
                SetPixel(pixels, x, bottom, argb);
            }
            for (var z = top; z <= bottom; z++)
            {
                SetPixel(pixels, left, z, argb);
                SetPixel(pixels, right, z, argb);
            }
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

    /// <summary>按 alpha 把颜色叠上去（选区填充用，#33FF8C1A 就是 20% 橙）。</summary>
    private static void BlendOver(ref int pixel, uint argb)
    {
        var sa = (int)((argb >> 24) & 0xFF);
        if (sa <= 0) return;
        var sr = (int)((argb >> 16) & 0xFF);
        var sg = (int)((argb >> 8) & 0xFF);
        var sb = (int)(argb & 0xFF);

        var dr = (pixel >> 16) & 0xFF;
        var dg = (pixel >> 8) & 0xFF;
        var db = pixel & 0xFF;

        var r = (sr * sa + dr * (255 - sa) + 127) / 255;
        var g = (sg * sa + dg * (255 - sa) + 127) / 255;
        var b = (sb * sa + db * (255 - sa) + 127) / 255;
        pixel = unchecked((int)(0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b));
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
        return string.Format(culture,
            "world={0} dim={1} zoom={2} unit={3} y={4}..{5} view=({6},{7}) chunks={8} sel={9}",
            _worldPath ?? "-", _dim, ZoomLevels[_zoomIndex], UnitText, _yMin, _yMax,
            _leftChunkX, _leftChunkZ, _map?.ChunkCount ?? 0, Selection() is not null);
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
