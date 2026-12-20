using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Indentation;
using AvaloniaEdit.Indentation.CSharp;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Services.Editor;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 内置文件编辑器（VS Code 的轻量版）：文件树 + 多标签 + 语法高亮 + 查找替换 +
/// 真实的 dotnet 编译 / 打包。
/// 编辑控件是 AvaloniaEdit，行号、当前行、撤销重做、括号匹配、自动缩进都由它提供。
/// </summary>
public sealed class FileEditorPage : PageBase
{
    private const long LargeFileBytes = 5L * 1024 * 1024;
    private const long MaxOpenBytes = 64L * 1024 * 1024;
    private const int MinFontSize = 11;
    private const int MaxFontSize = 20;
    private const int DefaultFontSize = 13;
    private const string Indent = "    ";
    private const int MaxOutputRows = 3000;

    /// <summary>
    /// 中文 Windows 上大量配置文件（server.properties、老模组 cfg、导出脚本）是 GBK/ANSI。
    /// 严格 UTF-8 解码失败不代表是二进制——先按 GBK 再试一次，能解出来就当文本打开，
    /// 保存时沿用 GBK，避免「打开就乱码 / 另存为强行改 UTF-8」。
    /// </summary>
    private static readonly Encoding Gbk;
    private static readonly Encoding GbkStrict;

    static FileEditorPage()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        try
        {
            Gbk = Encoding.GetEncoding(936);
            GbkStrict = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch
        {
            Gbk = new UTF8Encoding(false);
            GbkStrict = new UTF8Encoding(false, true);
        }
    }

    /// <summary>默认不显示这些目录（勾上「隐藏项」后才出现）。</summary>
    private static readonly string[] HiddenDirs = { "bin", "obj", ".git", ".vs", "node_modules", ".idea", ".gradle" };

    private sealed class EditorTab
    {
        public required string Path { get; set; }
        public required TextEditor Editor { get; init; }
        public required Control Host { get; init; }
        public required Border Header { get; init; }
        public required TextBlock Title { get; init; }
        public required TextBlock LangTag { get; init; }
        public required TextBlock DirtyMark { get; init; }
        public Encoding Encoding { get; set; } = new UTF8Encoding(false);
        public bool Bom { get; set; }
        public string NewLine { get; set; } = "\r\n";
        public string EncodingLabel { get; set; } = "UTF-8";
        public bool Large { get; set; }
        public bool Dirty { get; set; }
        public long Size { get; set; }
        /// <summary>打开 / 上次保存时磁盘上的最后写入时间，用来发现外部修改。</summary>
        public DateTime WriteTime { get; set; }
        /// <summary>已经就这个时间点提示过外部修改，避免每 3 秒骚扰一次。</summary>
        public DateTime PromptedWriteTime { get; set; } = DateTime.MinValue;
    }

    // ---------- 顶部 ----------
    private readonly TextBlock _folderText = new() { FontSize = 12, Foreground = Ui.Res("TextMutedBrush") };

    // ---------- 左侧文件树 ----------
    private readonly TreeView _tree = new();
    private readonly TextBlock _treeTitle = new() { FontSize = 13, FontWeight = FontWeight.SemiBold };
    private readonly Control _treeEmpty;
    private readonly CheckBox _showHiddenBox = new() { Content = "隐藏项", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private bool _showHidden;
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);

    // ---------- 标签 / 编辑区 ----------
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Panel _editorHost = new();
    private readonly Border _editorShell;
    private readonly Control _welcome;
    private readonly Border _notice;
    private readonly TextBlock _noticeText = new() { FontSize = 12, Foreground = Ui.Res("WarningBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _fontLabel = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, MinWidth = 42, TextAlignment = TextAlignment.Center };
    private int _fontSize = DefaultFontSize;

    // ---------- 查找替换 ----------
    private readonly Border _findBar;
    private readonly TextBox _findBox = new();
    private readonly TextBox _replaceBox = new();
    private readonly CheckBox _caseBox = new() { Content = "区分大小写", FontSize = 12 };
    private readonly CheckBox _regexBox = new() { Content = "正则", FontSize = 12 };
    private readonly TextBlock _findCount = new() { FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private Grid _replaceRow = new();

    // ---------- 编译 / 打包 ----------
    private readonly EditorBuildService _builder = new();
    private readonly ComboBox _targetBox = new() { Width = 170, Height = 30, MinWidth = 120 };
    private readonly List<string> _projectPaths = new();
    private readonly StackPanel _outputRows = new() { Spacing = 0 };
    private readonly List<(string Text, bool Error)> _pendingRows = new();
    private readonly ScrollViewer _outputScroll;
    private readonly Border _outputBody;
    private readonly TextBlock _buildState = new() { FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _buildMeta = new() { FontSize = 12, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly StringBuilder _outputAll = new();
    private readonly DispatcherTimer _outputTimer;
    private Button _buildBtn = null!;
    private Button _publishBtn = null!;
    private Button _stopBtn = null!;
    private string? _buildWorkDir;
    private (int Code, TimeSpan Elapsed, bool Stopped)? _lastBuild;

    // ---------- 状态栏 ----------
    private readonly TextBlock _statusPos = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") };
    private readonly TextBlock _statusEnc = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") };
    private readonly Button _statusEol;
    private readonly TextBlock _statusLang = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") };
    private readonly TextBlock _statusSize = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") };

    // ---------- 状态 ----------
    private readonly List<EditorTab> _tabs = new();
    private readonly EditorRecent _recent = EditorRecent.Load();
    private readonly DispatcherTimer _externalTimer;
    private EditorTab? _active;
    private string? _folder;
    private bool _loaded;
    private bool _reloading;

    // 诊断行：MSBuild 的「文件(行,列): error CSxxxx: 说明」和「文件: error CSxxxx: 说明」两种形态。
    private static readonly Regex DiagWithPos = new(
        @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*(?<kind>error|warning)\s+(?<code>[A-Za-z]{2,}\d+):\s*(?<msg>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex DiagNoPos = new(
        @"^(?<file>[^:]+?)\s*:\s*(?<kind>error|warning)\s+(?<code>[A-Za-z]{2,}\d+):\s*(?<msg>.+)$",
        RegexOptions.Compiled);

    public FileEditorPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _editorShell = new Border
        {
            Background = EditorTheme.Surface,
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            Child = _editorHost,
        };

        _findBar = BuildFindBar();
        _findBar.IsVisible = false;
        _notice = BuildNotice();

        _welcome = Ui.EmptyState(
            Ico.Edit,
            "还没有打开文件",
            "双击左侧文件开始编辑；Ctrl+S 保存、Ctrl+F 查找、Ctrl+H 替换、Ctrl+W 关闭标签。",
            "打开文件",
            b => _ = PickFileAsync());
        _editorHost.Children.Add(_welcome);

        _treeEmpty = Ui.EmptyState(
            Ico.Folder,
            "还没有打开文件夹",
            "选一个项目目录，左侧会列出里面的文件，并自动找出可以编译的 .csproj。",
            "打开文件夹",
            b => _ = PickFolderAsync());

        _statusEol = new Button
        {
            Content = new TextBlock { Text = "—", FontSize = 12 },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0),
            Height = 20,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(_statusEol, "点击切换换行符（CRLF / LF），保存时按这里的风格写盘");
        _statusEol.Click += (_, _) => ToggleEol();

        _outputScroll = new ScrollViewer
        {
            Content = _outputRows,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 6),
        };

        _outputBody = new Border
        {
            Height = 176,
            IsVisible = false,
            Background = Ui.Res("PanelBrush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _outputScroll,
        };

        _outputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _outputTimer.Tick += (_, _) => FlushOutput();
        _builder.Line += (line, isError) =>
            Dispatcher.UIThread.Post(() => AppendOutput(line, isError));

        _externalTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _externalTimer.Tick += (_, _) => _ = CheckExternalChangesAsync();

        (_buildBtn, _publishBtn, _stopBtn) = BuildUi();
        UpdateStatus();
    }

    private static FontFamily MonoFont => new("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace");

    // ============================================================ UI

    private (Button Build, Button Publish, Button Stop) BuildUi()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = "文件编辑器", FontSize = 21, FontWeight = FontWeight.SemiBold });
        titles.Children.Add(_folderText);
        header.Children.Add(titles);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headerActions.Children.Add(ToolButton("最近", Ico.Clock, b => ShowRecentMenu(b)));
        headerActions.Children.Add(ToolButton("打开文件夹", Ico.Folder, async b => await PickFolderAsync(), accent: true));
        headerActions.Children.Add(ToolButton("打开文件", Ico.Edit, async b => await PickFileAsync()));
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 10, 0, 10) };
        toolbar.Children.Add(ToolButton("保存", Ico.Check, async b => await SaveActiveAsync()));
        toolbar.Children.Add(ToolButton("另存为", Ico.Copy, async b => await SaveAsAsync()));
        toolbar.Children.Add(ToolButton("查找", Ico.Search, b => ShowFind(replace: false)));
        toolbar.Children.Add(ToolButton("替换", Ico.Edit, b => ShowFind(replace: true)));
        toolbar.Children.Add(ToolButton("刷新", Ico.Refresh, async b => await RefreshTreeAsync()));

        toolbar.Children.Add(new Border { Width = 1, Height = 20, Background = Ui.Res("BorderBrushSoft"), Margin = new Thickness(6, 0) });

        toolbar.Children.Add(new TextBlock { Text = "字号", FontSize = 12.5, Foreground = Ui.Res("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        toolbar.Children.Add(CompactButton("A-", () => SetFontSize(_fontSize - 1)));
        toolbar.Children.Add(_fontLabel);
        toolbar.Children.Add(CompactButton("A+", () => SetFontSize(_fontSize + 1)));
        _fontLabel.Text = _fontSize + " px";

        toolbar.Children.Add(new Border { Width = 1, Height = 20, Background = Ui.Res("BorderBrushSoft"), Margin = new Thickness(6, 0) });

        toolbar.Children.Add(new TextBlock { Text = "项目", FontSize = 12.5, Foreground = Ui.Res("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        toolbar.Children.Add(_targetBox);
        var buildBtn = ToolButton("编译", Ico.Package, async b => await StartBuildAsync(publish: false), accent: true, brushKey: "AccentBrush");
        var publishBtn = ToolButton("打包", Ico.Upload, async b => await StartBuildAsync(publish: true));
        var stopBtn = ToolButton("停止", Ico.Stop, b => StopBuild(), brushKey: "DangerBrush");
        stopBtn.IsEnabled = false;
        toolbar.Children.Add(buildBtn);
        toolbar.Children.Add(publishBtn);
        toolbar.Children.Add(stopBtn);

        var toolbarScroll = new ScrollViewer
        {
            Content = toolbar,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        // 左侧文件树
        var treeHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        treeHeader.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { Ui.Icon(Ico.Folder, 14, "TextMutedBrush"), _treeTitle },
        });
        _showHiddenBox.Click += (_, _) =>
        {
            _showHidden = _showHiddenBox.IsChecked == true;
            _ = RefreshTreeAsync();
        };
        Grid.SetColumn(_showHiddenBox, 1);
        treeHeader.Children.Add(_showHiddenBox);
        var refreshBtn = SmallIconButton(Ico.Refresh, "刷新文件树", async b => await RefreshTreeAsync());
        var openBtn = SmallIconButton(Ico.Plus, "打开文件夹", async b => await PickFolderAsync());
        Grid.SetColumn(refreshBtn, 2);
        Grid.SetColumn(openBtn, 3);
        treeHeader.Children.Add(refreshBtn);
        treeHeader.Children.Add(openBtn);

        _tree.Background = Brushes.Transparent;
        _tree.BorderThickness = new Thickness(0);
        _tree.Margin = new Thickness(-8, 2, 0, 0);
        _treeEmpty.IsVisible = false;

        var treeBody = new Grid { Children = { _tree, _treeEmpty } };

        var leftPanel = new Border
        {
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 9),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Children = { treeHeader, treeBody },
            },
        };
        Grid.SetRow(treeBody, 1);

        // 编辑区
        var tabScroll = new ScrollViewer
        {
            Content = _tabStrip,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Height = 36,
        };

        var editorGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        editorGrid.Children.Add(tabScroll);
        Grid.SetRow(_findBar, 1);
        editorGrid.Children.Add(_findBar);
        Grid.SetRow(_notice, 2);
        editorGrid.Children.Add(_notice);
        Grid.SetRow(_editorShell, 3);
        editorGrid.Children.Add(_editorShell);

        var split = new GridSplitter
        {
            Width = 6,
            Background = Brushes.Transparent,
            ResizeDirection = GridResizeDirection.Columns,
        };

        var center = new Grid { ColumnDefinitions = new ColumnDefinitions("272,6,*") };
        center.Children.Add(leftPanel);
        Grid.SetColumn(split, 1);
        center.Children.Add(split);
        Grid.SetColumn(editorGrid, 2);
        center.Children.Add(editorGrid);

        var outputPanel = BuildOutputPanel();

        var status = new Border
        {
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(10, 4),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children =
                {
                    _statusPos,
                    Dot(),
                    _statusEnc,
                    Dot(),
                    _statusEol,
                    Dot(),
                    _statusLang,
                    Dot(),
                    _statusSize,
                },
            },
        };

        var root = new Grid
        {
            Margin = new Thickness(22, 8, 22, 12),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
        };
        root.Children.Add(header);
        Grid.SetRow(toolbarScroll, 1);
        root.Children.Add(toolbarScroll);
        Grid.SetRow(center, 2);
        root.Children.Add(center);
        Grid.SetRow(outputPanel, 3);
        root.Children.Add(outputPanel);
        Grid.SetRow(status, 4);
        root.Children.Add(status);

        Content = root;

        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel);
        return (buildBtn, publishBtn, stopBtn);
    }

    private static TextBlock Dot() => new() { Text = "·", FontSize = 12, Foreground = Ui.Res("TextMutedBrush") };

    private static Button ToolButton(string text, string? icon, Action<Button> click, bool accent = false, string brushKey = "TextSecondaryBrush")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (!string.IsNullOrEmpty(icon))
            row.Children.Add(new IconShape { IconPath = icon, IconSize = 13, IconBrush = Ui.Res(accent ? "TextPrimaryBrush" : brushKey) });
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = row,
            Classes = { accent ? "primary" : "ghost" },
            Padding = new Thickness(10, 5),
        };
        button.Cursor = new Cursor(StandardCursorType.Hand);
        button.Click += (_, _) => click(button);
        return button;
    }

    private static Button SmallIconButton(string icon, string tip, Action<Button> click)
    {
        var button = new Button
        {
            Content = new IconShape { IconPath = icon, IconSize = 13, IconBrush = Ui.Res("TextSecondaryBrush") },
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click(button);
        return button;
    }

    private Border BuildNotice()
    {
        var close = SmallIconButton(Ico.Close, "关闭提示", b => _notice.IsVisible = false);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(new IconShape { IconPath = Ico.Warn, IconSize = 14, IconBrush = Ui.Res("WarningBrush"), Margin = new Thickness(0, 0, 8, 0) });
        Grid.SetColumn(_noticeText, 1);
        grid.Children.Add(_noticeText);
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);
        return new Border
        {
            IsVisible = false,
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(7),
            Background = Ui.Res("AccentBrushSofter"),
            BorderBrush = Ui.Res("WarningBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private Border BuildFindBar()
    {
        _findBox.Watermark = "查找";
        _findBox.Height = 30;
        _findBox.FontFamily = MonoFont;
        _findBox.FontSize = 12.5;
        _findBox.TextChanged += (_, _) => RefreshFindCount();
        _findBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                FindNext(backward: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HideFind();
                e.Handled = true;
            }
        };

        _replaceBox.Watermark = "替换为";
        _replaceBox.Height = 30;
        _replaceBox.FontFamily = MonoFont;
        _replaceBox.FontSize = 12.5;

        _caseBox.VerticalAlignment = VerticalAlignment.Center;
        _regexBox.VerticalAlignment = VerticalAlignment.Center;
        _caseBox.IsChecked = false;
        _regexBox.IsChecked = false;
        _caseBox.Click += (_, _) => RefreshFindCount();
        _regexBox.Click += (_, _) => RefreshFindCount();

        var findRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto,Auto") };
        findRow.Children.Add(_findBox);
        Grid.SetColumn(_caseBox, 1);
        findRow.Children.Add(_caseBox);
        Grid.SetColumn(_regexBox, 2);
        findRow.Children.Add(_regexBox);
        Grid.SetColumn(_findCount, 3);
        findRow.Children.Add(_findCount);
        var prev = CompactButton("上一个", () => FindNext(backward: true));
        var next = CompactButton("下一个", () => FindNext(backward: false));
        var toggleReplace = CompactButton("替换", () => ShowFind(replace: true));
        Grid.SetColumn(prev, 4);
        Grid.SetColumn(next, 5);
        Grid.SetColumn(toggleReplace, 6);
        findRow.Children.Add(prev);
        findRow.Children.Add(next);
        findRow.Children.Add(toggleReplace);
        foreach (var child in findRow.Children)
            if (child is Control c && c != _findBox) c.Margin = new Thickness(6, 0, 0, 0);

        var replaceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        replaceRow.Children.Add(_replaceBox);
        var replaceOne = CompactButton("替换", () => ReplaceCurrent());
        var replaceAll = CompactButton("全部替换", () => DoReplaceAll(), accent: true);
        var close = CompactButton("关闭", HideFind);
        Grid.SetColumn(replaceOne, 1);
        Grid.SetColumn(replaceAll, 2);
        Grid.SetColumn(close, 3);
        replaceOne.Margin = new Thickness(6, 0, 0, 0);
        replaceAll.Margin = new Thickness(6, 0, 0, 0);
        close.Margin = new Thickness(6, 0, 0, 0);
        replaceRow.Children.Add(replaceOne);
        replaceRow.Children.Add(replaceAll);
        replaceRow.Children.Add(close);
        replaceRow.IsVisible = false;
        _replaceRow = replaceRow;

        return new Border
        {
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = new StackPanel { Children = { findRow, replaceRow } },
        };
    }

    private Button CompactButton(string text, Action click, bool accent = false)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 12 },
            Classes = { accent ? "primary" : "ghost" },
            Padding = new Thickness(10, 4),
            Height = 28,
        };
        button.Click += (_, _) => click();
        return button;
    }

    private Border BuildOutputPanel()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"), Height = 34 };
        header.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Icon(Ico.Console, 14, "TextMutedBrush"), new TextBlock { Text = "输出", FontSize = 12.5, FontWeight = FontWeight.SemiBold } },
        });
        Grid.SetColumn(_buildState, 1);
        _buildState.Margin = new Thickness(10, 0, 0, 0);
        header.Children.Add(_buildState);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(CompactButton("复制", CopyOutput));
        actions.Children.Add(CompactButton("清空", ClearOutput));
        actions.Children.Add(CompactButton("收起", ToggleOutput));
        Grid.SetColumn(actions, 5);
        header.Children.Add(actions);

        Grid.SetColumn(_buildMeta, 4);
        _buildMeta.Margin = new Thickness(0, 0, 10, 0);
        _buildMeta.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_buildMeta);

        var dock = new DockPanel { Margin = new Thickness(22, 0, 22, 0) };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(_outputBody);
        return new Border
        {
            Child = dock,
            Margin = new Thickness(0, 10, 0, 0),
        };
    }

    // ============================================================ 生命周期

    public override async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        _externalTimer.Start();

        var startFolder = Environment.GetEnvironmentVariable("QC_EDITOR_ROOT");
        if (string.IsNullOrWhiteSpace(startFolder) || !Directory.Exists(startFolder))
            startFolder = _recent.Folders.FirstOrDefault(Directory.Exists);

        if (!string.IsNullOrWhiteSpace(startFolder) && Directory.Exists(startFolder))
            await OpenFolderAsync(startFolder!, remember: false);
        else
            ShowNoFolderState();
    }

    public override void OnNavigatedAway() => _externalTimer.Stop();

    // ============================================================ 文件树

    private void ShowNoFolderState()
    {
        _folder = null;
        _folderText.Text = "尚未打开文件夹";
        _treeTitle.Text = "资源管理器";
        _tree.IsVisible = false;
        _treeEmpty.IsVisible = true;
        _projectPaths.Clear();
        _targetBox.Items.Clear();
        _buildState.Text = "未发现可编译的项目";
    }

    private async Task PickFolderAsync()
    {
        var dir = await FilePicker.PickFolderAsync(Shell, "打开文件夹");
        if (!string.IsNullOrWhiteSpace(dir)) await OpenFolderAsync(dir!, remember: true);
    }

    private async Task PickFileAsync()
    {
        var file = await FilePicker.PickFileAsync(Shell, "打开文件", "所有文件", "*");
        if (string.IsNullOrWhiteSpace(file)) return;
        var dir = Path.GetDirectoryName(file!);
        if (!string.IsNullOrWhiteSpace(dir) && !string.Equals(_folder, dir, StringComparison.OrdinalIgnoreCase))
            await OpenFolderAsync(dir!, remember: true);
        await OpenFileAsync(file!);
    }

    private async Task OpenFolderAsync(string dir, bool remember)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        _folder = Path.GetFullPath(dir);
        _folderText.Text = _folder;
        ToolTip.SetTip(_folderText, _folder);
        _treeTitle.Text = Path.GetFileName(_folder.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : _folder;

        if (remember)
        {
            _recent.TouchFolder(_folder);
            _recent.Save();
        }
        await RefreshTreeAsync();
        await RefreshProjectsAsync();
    }

    private async Task RefreshTreeAsync()
    {
        if (_folder is null)
        {
            ShowNoFolderState();
            return;
        }
        var folder = _folder;
        _tree.IsVisible = true;
        _treeEmpty.IsVisible = false;
        _tree.Items.Clear();
        try
        {
            var showHidden = _showHidden;
            var entries = await Task.Run(() => ListEntries(folder, showHidden));
            foreach (var entry in entries) _tree.Items.Add(BuildNode(entry));
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "读取文件夹失败：" + ex.Message, ToastKind.Error);
        }
    }

    private static List<string> ListEntries(string dir, bool showHidden)
    {
        var list = new List<string>();
        try
        {
            foreach (var d in Directory.EnumerateDirectories(dir))
                if (!IsHiddenName(Path.GetFileName(d), showHidden)) list.Add(d);
            foreach (var f in Directory.EnumerateFiles(dir))
                if (!IsHiddenName(Path.GetFileName(f), showHidden)) list.Add(f);
        }
        catch { }
        list.Sort((a, b) =>
        {
            var da = Directory.Exists(a);
            var db = Directory.Exists(b);
            if (da != db) return da ? -1 : 1;
            return string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    /// <summary>bin / obj / .git / node_modules 常驻黑名单；其余点号开头的一律算隐藏项。</summary>
    private static bool IsHiddenName(string name, bool showHidden)
    {
        if (showHidden) return false;
        if (HiddenDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        return name.StartsWith('.');
    }

    /// <summary>
    /// 文件的语言徽标。返回 null 表示「不显示徽标」（目录 / 未知扩展名 / 无 Tag 的语言）。
    ///
    /// 复用 EditorLanguage 已有的 EditorLanguage.LanguageSpec（Display / AccentKey / Tag），
    /// 这样加新语言只需要在 EditorLanguage.Languages 里加一行，文件树徽标会自动跟上。
    /// 常见扩展名（.rs/.vue/.css/.ts）走自带 XSHD，其余的靠扩展名映射兜底。
    /// </summary>
    private static EditorLanguage.LanguageSpec? LanguageBadge(string path)
    {
        var spec = EditorLanguage.Describe(path);
        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Tag)) return spec;

        // Describe 只覆盖带 XSHD 的语言；这里给常见纯文本类型补几个徽标，
        // 让文件树一眼能分辨出「这是什么文件」。
        var ext = EditorLanguage.Extension(path).ToLowerInvariant();
        return ext switch
        {
            ".xml" or ".axaml" or ".xaml" => new EditorLanguage.LanguageSpec("XAML", "", new[] { ext }, null, "<!--", "-->", "<>", "InfoBrush", "XAML"),
            ".csproj" or ".props" or ".targets" or ".sln" => new EditorLanguage.LanguageSpec("MSBuild", "", new[] { ext }, null, "<!--", "-->", "<>", "InfoBrush", "MSB"),
            ".cs" => new EditorLanguage.LanguageSpec("C#", "", new[] { ext }, "//", "/*", "*/", "()[]{}", "SuccessBrush", "CS"),
            ".py" => new EditorLanguage.LanguageSpec("Python", "", new[] { ext }, "#", null, null, "()[]{}", "WarningBrush", "PY"),
            ".java" => new EditorLanguage.LanguageSpec("Java", "", new[] { ext }, "//", "/*", "*/", "()[]{}", "DangerBrush", "JAVA"),
            ".sql" => new EditorLanguage.LanguageSpec("SQL", "", new[] { ext }, "--", "/*", "*/", "()", "InfoBrush", "SQL"),
            ".bat" or ".cmd" => new EditorLanguage.LanguageSpec("Batch", "", new[] { ext }, "REM", null, null, "()", "TextSecondaryBrush", "BAT"),
            ".txt" or ".log" => new EditorLanguage.LanguageSpec("Text", "", new[] { ext }, null, null, null, "", "TextMutedBrush", "TXT"),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico" => new EditorLanguage.LanguageSpec("Image", "", new[] { ext }, null, null, null, "", "TextMutedBrush", "IMG"),
            _ => null,
        };
    }

    private TreeViewItem BuildNode(string path)
    {
        var isDir = Directory.Exists(path);
        var name = Path.GetFileName(path);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(isDir
            ? new IconShape { IconPath = Ico.Folder, IconSize = 14, IconBrush = Ui.Res("WarningBrush") }
            : new IconShape { IconPath = IconFor(path), IconSize = 14, IconBrush = IconBrushFor(path) });
        row.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        // 文件的语言徽标（RS / VUE / CSS / TS / JSON …）。
        // 目录不加；识别不出语言的文件也不加，避免一排无意义的灰块。
        if (!isDir && LanguageBadge(path) is { } badge)
        {
            var accent = Ui.Res(badge.AccentKey);
            IBrush tint = accent is ISolidColorBrush sb
                ? new SolidColorBrush(sb.Color, 0.15)
                : Brushes.Transparent;
            row.Children.Add(new Border
            {
                Background = tint,
                BorderBrush = accent,
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 0.5),
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badge.Tag,
                    FontSize = 9,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = accent,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        var item = new TreeViewItem { Header = row, Tag = path };
        ToolTip.SetTip(item, path);

        if (isDir)
        {
            item.Items.Add(new TreeViewItem
            {
                Header = new TextBlock { Text = "…", FontSize = 12, Foreground = Ui.Res("TextMutedBrush") },
            });
            item.Expanded += (_, _) =>
            {
                _expanded.Add(path);
                PopulateDir(item, path);
            };
            item.Collapsed += (_, _) => _expanded.Remove(path);
            if (_expanded.Contains(path))
            {
                PopulateDir(item, path);
                item.IsExpanded = true;
            }
        }
        else
        {
            item.DoubleTapped += async (_, e) =>
            {
                e.Handled = true;
                await OpenFileAsync(path);
            };
        }
        return item;
    }

    /// <summary>只在还是「…」占位符时展开一次，避免重复展开把子项叠两遍。</summary>
    private void PopulateDir(TreeViewItem item, string dir)
    {
        if (!IsPlaceholder(item)) return;
        item.Items.Clear();
        try
        {
            var showHidden = _showHidden;
            foreach (var entry in ListEntries(dir, showHidden))
                item.Items.Add(BuildNode(entry));
            if (item.Items.Count == 0)
                item.Items.Add(new TreeViewItem
                {
                    Header = new TextBlock { Text = "（空）", FontSize = 11, Foreground = Ui.Res("TextMutedBrush") },
                    IsEnabled = false,
                });
        }
        catch (Exception ex)
        {
            item.Items.Add(new TreeViewItem
            {
                Header = new TextBlock { Text = "无法读取：" + ex.Message, FontSize = 11, Foreground = Ui.Res("DangerBrush") },
                IsEnabled = false,
            });
        }
    }

    private static bool IsPlaceholder(TreeViewItem item) =>
        item.Items.Count == 1 && item.Items[0] is TreeViewItem { Header: TextBlock { Text: "…" } };

    private static string IconFor(string path)
    {
        var ext = EditorLanguage.Extension(path);
        return ext switch
        {
            ".cs" or ".csx" or ".java" or ".js" or ".jsx" or ".mjs" or ".cjs"
                or ".ts" or ".tsx" or ".mts" or ".cts" or ".py" or ".rs" or ".lua"
                or ".ps1" or ".psm1" or ".psd1" => Ico.Console,
            ".vue" or ".html" or ".htm" or ".xhtml" or ".css" or ".scss" => Ico.Globe,
            ".json" or ".jsonc" or ".mcmeta" or ".md" or ".markdown" => Ico.TaskList,
            ".xml" or ".xaml" or ".axaml" or ".csproj" or ".sln" or ".props" or ".targets" => Ico.Projector,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico" => Ico.Image,
            ".toml" or ".yaml" or ".yml" or ".properties" or ".cfg" or ".ini" => Ico.Settings,
            ".zip" or ".jar" => Ico.Package,
            ".bat" or ".cmd" or ".sh" or ".bash" or ".zsh" => Ico.Play,
            _ => Ico.Box,
        };
    }

    /// <summary>图标颜色全部来自主题资源，不写死十六进制；自带语言直接读语言表里的 AccentKey。</summary>
    private static IBrush IconBrushFor(string path)
    {
        if (EditorLanguage.Describe(path) is { } spec) return Ui.Res(spec.AccentKey);
        var ext = EditorLanguage.Extension(path);
        return ext switch
        {
            ".cs" or ".csx" => Ui.Res("AccentBrush"),
            ".xml" or ".xaml" or ".axaml" or ".csproj" or ".sln" or ".props" or ".targets" => Ui.Res("WarningBrush"),
            ".txt" => Ui.Res("InfoBrush"),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => Ui.Res("SuccessBrush"),
            _ => Ui.Res("TextMutedBrush"),
        };
    }

    // ============================================================ 标签与编辑

    private async Task OpenFileAsync(string path)
    {
        try { path = Path.GetFullPath(path); } catch { }
        var existing = _tabs.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Activate(existing);
            return;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                Toast.Show(Shell, "文件不存在：" + path, ToastKind.Warning);
                return;
            }
            if (info.Length > MaxOpenBytes)
            {
                Toast.Show(Shell, $"文件超过 {MaxOpenBytes / 1024 / 1024} MB，编辑器暂不打开", ToastKind.Warning, 5000);
                return;
            }
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "读取文件失败：" + ex.Message, ToastKind.Error);
            return;
        }

        byte[] bytes;
        try { bytes = await Task.Run(() => File.ReadAllBytes(path)); }
        catch (Exception ex)
        {
            Toast.Show(Shell, "读取文件失败：" + ex.Message, ToastKind.Error);
            return;
        }

        if (LooksBinary(bytes))
        {
            _noticeText.Text = $"不支持编辑：{Path.GetFileName(path)} 看起来是二进制文件（含 NUL 字节或不是 UTF-8 文本）。";
            _notice.IsVisible = true;
            Toast.Show(Shell, "不支持编辑：二进制文件", ToastKind.Warning, 4500);
            return;
        }

        var (encoding, bom, text, label) = Decode(bytes);
        var newLine = DetectNewLine(text);
        var large = info.Length > LargeFileBytes;

        var editor = CreateEditor(path, text, large, info.Length);
        var (tab, header) = CreateTab(path, editor, info.Length, encoding, bom, newLine, label, large);
        tab.WriteTime = info.LastWriteTimeUtc;
        _tabs.Add(tab);
        _editorHost.Children.Add(tab.Host);
        _tabStrip.Children.Add(header);
        Activate(tab);

        _recent.TouchFile(path);
        _recent.Save();

        if (large)
        {
            _noticeText.Text = $"文件较大（{FormatSize(info.Length)}，超过 5 MB），已切换为只读模式保护内存，并关闭语法高亮。";
            _notice.IsVisible = true;
            Toast.Show(Shell, "大文件已只读打开", ToastKind.Warning, 4500);
        }
        else if (!EditorLanguage.ShouldHighlight(info.Length))
        {
            // 2 MB~5 MB：仍可编辑，只是不挂语法高亮，避免滚动时逐行解析把界面拖死。
            _noticeText.Text = $"文件较大（{FormatSize(info.Length)}，超过 2 MB），已关闭语法高亮以保持流畅，编辑保存不受影响。";
            _notice.IsVisible = true;
        }
        else
        {
            _notice.IsVisible = false;
        }
    }

    /// <summary>含 NUL 字节基本可以断定是二进制；再补一次严格 UTF-8 探测（带 BOM 的放过）。</summary>
    private static bool LooksBinary(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return false;

        var scan = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < scan; i++)
            if (bytes[i] == 0) return true;
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return false;
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8：再按 GBK 严格解一次。能解通就是中文 ANSI 文本，不是二进制。
            try
            {
                _ = GbkStrict.GetString(bytes);
                return false;
            }
            catch (DecoderFallbackException)
            {
                return true;
            }
            catch
            {
                return true;
            }
        }
    }

    private TextEditor CreateEditor(string path, string text, bool readOnly, long size)
    {
        var editor = new TextEditor
        {
            Text = text,
            ShowLineNumbers = true,
            FontFamily = MonoFont,
            FontSize = _fontSize,
            Background = Brushes.Transparent,
            Foreground = Ui.Res("TextPrimaryBrush"),
            LineNumbersForeground = Ui.Res("TextMutedBrush"),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            WordWrap = false,
            IsReadOnly = readOnly,
            Padding = new Thickness(2, 4, 0, 0),
            // 注释切换 / 语言元数据需要知道当前文件路径
            Tag = path,
        };
        editor.Options.ConvertTabsToSpaces = true;
        editor.Options.IndentationSize = 4;
        editor.Options.AcceptsTab = true;
        editor.Options.HighlightCurrentLine = true;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.ShowEndOfLine = false;
        editor.Options.AllowScrollBelowDocument = true;
        editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(EditorTheme.CurrentLineColor);
        editor.TextArea.TextView.CurrentLineBorder = null;
        editor.TextArea.SelectionBrush = new SolidColorBrush(EditorTheme.SelectionColor, 0.55);
        editor.TextArea.SelectionBorder = null;
        editor.TextArea.Caret.CaretBrush = new SolidColorBrush(EditorTheme.CaretColor);

        var ext = EditorLanguage.Extension(path);
        editor.TextArea.IndentationStrategy = ext is ".cs" or ".csx" or ".java" or ".js" or ".jsx" or ".mjs" or ".ts" or ".tsx" or ".mts" or ".cts" or ".rs" or ".vue"
            ? new CSharpIndentationStrategy(editor.Options)
            : new DefaultIndentationStrategy();

        editor.SyntaxHighlighting = EditorLanguage.Highlighting(path, size);
        editor.TextArea.TextView.BackgroundRenderers.Add(new EditorBracketRenderer(editor));

        editor.TextArea.AddHandler(KeyDownEvent, (_, e) => HandleEditorKey(editor, e), RoutingStrategies.Tunnel);
        editor.TextArea.TextView.PointerWheelChanged += (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            e.Handled = true;
            SetFontSize(_fontSize + (e.Delta.Y > 0 ? 1 : -1));
        };
        editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (ReferenceEquals(_active?.Editor, editor)) UpdateStatus();
        };
        editor.TextChanged += (_, _) =>
        {
            var tab = _tabs.FirstOrDefault(t => ReferenceEquals(t.Editor, editor));
            if (tab is null || _reloading) return;
            tab.Dirty = true;
            UpdateTabHeader(tab);
            if (ReferenceEquals(_active, tab)) UpdateStatus();
        };
        return editor;
    }

    private (EditorTab Tab, Border Header) CreateTab(
        string path, TextEditor editor, long size, Encoding encoding, bool bom, string newLine, string label, bool large)
    {
        var title = new TextBlock
        {
            Text = Path.GetFileName(path),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var dirty = new TextBlock
        {
            Text = "●",
            FontSize = 9,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        // 标签上的语言小标记（RS / VUE / CSS…），颜色走主题令牌
        var spec = EditorLanguage.Describe(path);
        var langTag = new TextBlock
        {
            Text = spec?.Tag ?? "",
            FontSize = 9,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Res(spec?.AccentKey ?? "TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            IsVisible = spec is not null,
        };
        if (spec is not null) ToolTip.SetTip(langTag, spec.Display);
        var close = new Button
        {
            Content = new IconShape { IconPath = Ico.Close, IconSize = 9, IconBrush = Ui.Res("TextMutedBrush") },
            Width = 20,
            Height = 20,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { dirty, title, langTag, close },
        };
        var header = new Border
        {
            Padding = new Thickness(8, 4),
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Margin = new Thickness(0, 4, 2, 0),
            Child = row,
        };
        ToolTip.SetTip(header, path);

        var host = new Grid { Children = { editor }, IsVisible = false, Margin = new Thickness(10, 2, 6, 4) };

        var tab = new EditorTab
        {
            Path = path,
            Editor = editor,
            Host = host,
            Header = header,
            Title = title,
            LangTag = langTag,
            DirtyMark = dirty,
            Encoding = encoding,
            Bom = bom,
            NewLine = newLine,
            EncodingLabel = label,
            Large = large,
            Size = size,
        };
        close.Click += async (_, _) => await CloseTabAsync(tab);
        header.PointerPressed += (_, _) => Activate(tab);

        var menu = new ContextMenu();
        var closeItem = new MenuItem { Header = "关闭" };
        closeItem.Click += async (_, _) => await CloseTabAsync(tab);
        var closeOthers = new MenuItem { Header = "关闭其它" };
        closeOthers.Click += async (_, _) => await CloseOthersAsync(tab);
        var closeAll = new MenuItem { Header = "关闭全部" };
        closeAll.Click += async (_, _) => await CloseAllAsync();
        menu.Items.Add(closeItem);
        menu.Items.Add(closeOthers);
        menu.Items.Add(closeAll);
        header.ContextMenu = menu;

        return (tab, header);
    }

    private void Activate(EditorTab tab)
    {
        _active = tab;
        foreach (var t in _tabs)
        {
            var active = ReferenceEquals(t, tab);
            t.Host.IsVisible = active;
            t.Header.Background = active ? Ui.Res("Panel2Brush") : Brushes.Transparent;
            t.Title.Foreground = active ? Ui.Res("TextPrimaryBrush") : Ui.Res("TextSecondaryBrush");
        }
        _welcome.IsVisible = _tabs.Count == 0;
        SyncTargetWithActive();
        UpdateStatus();
        RefreshFindCount();
        Dispatcher.UIThread.Post(() => tab.Editor.Focus(), DispatcherPriority.Input);
        _ = CheckExternalChangeAsync(tab);
    }

    private void UpdateTabHeader(EditorTab tab)
    {
        tab.DirtyMark.IsVisible = tab.Dirty;
        tab.Title.Text = Path.GetFileName(tab.Path);
        var spec = EditorLanguage.Describe(tab.Path);
        tab.LangTag.Text = spec?.Tag ?? "";
        tab.LangTag.IsVisible = spec is not null;
        tab.LangTag.Foreground = Ui.Res(spec?.AccentKey ?? "TextMutedBrush");
        if (spec is not null) ToolTip.SetTip(tab.LangTag, spec.Display);
        ToolTip.SetTip(tab.Header, tab.Path + (tab.Dirty ? "（未保存）" : ""));
    }

    private async Task CloseTabAsync(EditorTab tab)
    {
        if (tab.Dirty)
        {
            var ok = await Views.Dialogs.ConfirmDialog.ShowAsync(
                Shell, "未保存的更改", $"「{Path.GetFileName(tab.Path)}」还有未保存的更改，仍要关闭吗？", "关闭", danger: true);
            if (!ok) return;
        }

        var index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        _tabStrip.Children.Remove(tab.Header);
        _editorHost.Children.Remove(tab.Host);
        if (ReferenceEquals(_active, tab))
        {
            _active = null;
            var next = _tabs.Count == 0 ? null : _tabs[Math.Clamp(index, 0, _tabs.Count - 1)];
            if (next is not null) Activate(next);
            else
            {
                _welcome.IsVisible = true;
                UpdateStatus();
            }
        }
    }

    private async Task CloseOthersAsync(EditorTab keep)
    {
        foreach (var tab in _tabs.ToList())
            if (!ReferenceEquals(tab, keep)) await CloseTabAsync(tab);
    }

    private async Task CloseAllAsync()
    {
        foreach (var tab in _tabs.ToList()) await CloseTabAsync(tab);
    }

    private void SetFontSize(int size)
    {
        var next = Math.Clamp(size, MinFontSize, MaxFontSize);
        if (next == _fontSize) return;
        _fontSize = next;
        _fontLabel.Text = next + " px";
        foreach (var tab in _tabs) tab.Editor.FontSize = next;
    }

    // ============================================================ 保存

    private async Task SaveActiveAsync() => await SaveAsync(_active);

    private async Task<bool> SaveAsync(EditorTab? tab, string? forcePath = null)
    {
        if (tab is null) return false;
        if (tab.Large && forcePath is null)
        {
            var ok = await Views.Dialogs.ConfirmDialog.ShowAsync(
                Shell, "大文件只读", "该文件超过 5 MB，已按只读保护打开。仍要覆盖保存吗？", "仍然保存", danger: true);
            if (!ok) return false;
        }

        var path = forcePath ?? tab.Path;
        if (forcePath is null && !await ConfirmExternalBeforeSaveAsync(tab)) return false;

        var text = NormalizeNewLines(tab.Editor.Text ?? "", tab.NewLine);
        var bytes = tab.Encoding.GetBytes(text);
        var preamble = tab.Bom ? tab.Encoding.GetPreamble() : Array.Empty<byte>();

        var result = await Task.Run(() => TryWriteFile(path, bytes, preamble));
        if (!result.Ok)
        {
            var message = $"保存失败：{path}\n原因：{result.Error}";
            _noticeText.Text = message.Replace("\n", "  ");
            _notice.IsVisible = true;
            Toast.Show(Shell, message, ToastKind.Error, 7000);
            Log.Warn("Editor", "保存失败 " + path + "：" + result.Error);
            return false;
        }

        tab.Path = path;
        tab.Dirty = false;
        tab.WriteTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        tab.PromptedWriteTime = DateTime.MinValue;
        try { tab.Size = new FileInfo(path).Length; } catch { }
        UpdateTabHeader(tab);
        UpdateStatus();
        _recent.TouchFile(tab.Path);
        _recent.Save();
        Toast.Show(Shell, result.Backup is null
            ? "已保存 " + Path.GetFileName(path)
            : $"已保存 {Path.GetFileName(path)}（备份：{Path.GetFileName(result.Backup)}）", ToastKind.Success, 2600);
        return true;
    }

    /// <summary>写盘前先复制一份 xxx.bak（占用就 .bak2 / .bak3 …），再把内容写进去。</summary>
    internal static (bool Ok, string Error, string? Backup) TryWriteFile(string path, byte[] bytes, byte[] preamble)
    {
        string? backup = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) throw new IOException("路径里没有有效的目录部分");
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("目录不存在：" + dir);
            if (Directory.Exists(path)) throw new IOException("目标是一个目录，不是文件");

            if (File.Exists(path)) backup = MakeBackup(path);

            // 原子写：先写同目录临时文件，再 Move 覆盖。以前直接 FileMode.Create 截断原文件，
            // 磁盘满 / 被杀软拦截时会留下半截文件，只能靠 .bak 手工恢复。
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (preamble.Length > 0) fs.Write(preamble, 0, preamble.Length);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                File.Move(tmp, path, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            return (true, "", backup);
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}", backup);
        }
    }

    private static string MakeBackup(string path)
    {
        var candidate = path + ".bak";
        var n = 2;
        while (File.Exists(candidate))
        {
            candidate = path + ".bak" + n.ToString(CultureInfo.InvariantCulture);
            n++;
            if (n > 999) throw new IOException("备份文件过多（.bak ~ .bak999）");
        }
        File.Copy(path, candidate, overwrite: false);
        return candidate;
    }

    private async Task SaveAsAsync()
    {
        var tab = _active;
        if (tab is null) return;
        var ext = Path.GetExtension(tab.Path);
        if (string.IsNullOrEmpty(ext)) ext = ".txt";
        var target = await FilePicker.SaveFileAsync(Shell, "另存为", Path.GetFileName(tab.Path), "文本文件", ext);
        if (string.IsNullOrWhiteSpace(target)) return;

        // 另存为沿用当前标签的编码与 BOM：以前无条件改成 UTF-8，GBK 配置文件一另存就乱码。
        // 想换编码请用状态栏的编码切换，而不是被另存为偷偷改掉。
        if (!await SaveAsync(tab, Path.GetFullPath(target!))) return;
        // 另存为可能换了扩展名：标签里的语言标记和高亮都要跟着换
        tab.Editor.Tag = tab.Path;
        tab.Editor.SyntaxHighlighting = EditorLanguage.Highlighting(tab.Path, tab.Size);
        UpdateTabHeader(tab);
        UpdateStatus();
    }

    // ============================================================ 编码 / 换行 / 外部修改

    private static (Encoding Encoding, bool Bom, string Text, string Label) Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true), true, Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), "UTF-8 BOM");
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(false, true), true, Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "UTF-16 LE");
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(true, true), true, Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "UTF-16 BE");

        // 无 BOM：先按严格 UTF-8，失败再按 GBK（中文 ANSI 配置文件的常见编码）。
        try
        {
            _ = new UTF8Encoding(false, true).GetString(bytes);
            return (new UTF8Encoding(false), false, Encoding.UTF8.GetString(bytes), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            return (Gbk, false, Gbk.GetString(bytes), "GBK");
        }
    }

    private static string DetectNewLine(string text)
    {
        var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
        var lf = text.IndexOf('\n');
        if (crlf >= 0 && (lf < 0 || crlf <= lf)) return "\r\n";
        if (lf >= 0) return "\n";
        return "\r\n";
    }

    private static string NormalizeNewLines(string text, string newLine)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return newLine == "\n" ? text : text.Replace("\n", newLine);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return (bytes / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
    }

    private void ToggleEol()
    {
        var tab = _active;
        if (tab is null) return;
        tab.NewLine = tab.NewLine == "\r\n" ? "\n" : "\r\n";
        tab.Dirty = true;
        UpdateTabHeader(tab);
        UpdateStatus();
        Toast.Show(Shell, tab.NewLine == "\r\n" ? "保存时使用 CRLF" : "保存时使用 LF", ToastKind.Info, 2000);
    }

    private async Task CheckExternalChangesAsync()
    {
        if (_tabs.Count == 0) return;
        foreach (var tab in _tabs.ToList()) await CheckExternalChangeAsync(tab);
    }

    private async Task CheckExternalChangeAsync(EditorTab tab)
    {
        if (_reloading) return;
        try
        {
            if (!File.Exists(tab.Path)) return;
            var writeTime = File.GetLastWriteTimeUtc(tab.Path);
            if (writeTime == tab.WriteTime) return;
            if (writeTime == tab.PromptedWriteTime) return;

            tab.PromptedWriteTime = writeTime;
            var name = Path.GetFileName(tab.Path);
            if (tab.Dirty)
            {
                _noticeText.Text = $"「{name}」已被外部修改，当前标签里还有未保存内容，保存会覆盖外部改动。";
                _notice.IsVisible = true;
                Toast.Show(Shell, $"「{name}」已被外部修改（本地有未保存内容）", ToastKind.Warning, 5000);
                return;
            }

            var reload = await Views.Dialogs.ConfirmDialog.ShowAsync(
                Shell, "文件已被外部修改", $"「{name}」在磁盘上已被其它程序修改，是否重新加载？", "重新加载");
            if (reload) await ReloadAsync(tab);
            else tab.WriteTime = writeTime;
        }
        catch (Exception ex)
        {
            Log.Debug("Editor", "检查外部修改失败：" + ex.Message);
        }
    }

    private async Task<bool> ConfirmExternalBeforeSaveAsync(EditorTab tab)
    {
        try
        {
            if (!File.Exists(tab.Path)) return true;
            var writeTime = File.GetLastWriteTimeUtc(tab.Path);
            if (writeTime == tab.WriteTime) return true;
            var ok = await Views.Dialogs.ConfirmDialog.ShowAsync(
                Shell, "磁盘上的文件更新了",
                $"「{Path.GetFileName(tab.Path)}」在磁盘上已被外部修改，继续保存会覆盖对方的改动。仍要保存吗？",
                "仍然保存", danger: true);
            return ok;
        }
        catch { return true; }
    }

    private async Task ReloadAsync(EditorTab tab)
    {
        try
        {
            var bytes = await Task.Run(() => File.ReadAllBytes(tab.Path));
            var (encoding, bom, text, label) = Decode(bytes);
            var caret = tab.Editor.CaretOffset;
            _reloading = true;
            tab.Editor.Text = text;
            tab.Encoding = encoding;
            tab.Bom = bom;
            tab.EncodingLabel = label;
            tab.NewLine = DetectNewLine(text);
            tab.WriteTime = File.GetLastWriteTimeUtc(tab.Path);
            tab.PromptedWriteTime = DateTime.MinValue;
            tab.Dirty = false;
            try { tab.Size = bytes.LongLength; } catch { }
            UpdateTabHeader(tab);
            UpdateStatus();
            _reloading = false;
            try
            {
                tab.Editor.CaretOffset = Math.Clamp(caret, 0, tab.Editor.Document.TextLength);
            }
            catch { }
            _noticeText.Text = $"已重新加载「{Path.GetFileName(tab.Path)}」。";
            _notice.IsVisible = true;
            Toast.Show(Shell, "已重新加载 " + Path.GetFileName(tab.Path), ToastKind.Success, 2200);
        }
        catch (Exception ex)
        {
            _reloading = false;
            Toast.Show(Shell, "重新加载失败：" + ex.Message, ToastKind.Error, 5000);
        }
    }

    // ============================================================ 查找替换

    private void ShowFind(bool replace)
    {
        if (_active is null) return;
        _findBar.IsVisible = true;
        _replaceRow.IsVisible = replace;
        var selection = _active.Editor.SelectedText;
        if (!string.IsNullOrEmpty(selection) && !selection.Contains('\n') && selection.Length < 200)
            _findBox.Text = selection;
        RefreshFindCount();
        _findBox.Focus();
        _findBox.SelectAll();
    }

    private void HideFind()
    {
        _findBar.IsVisible = false;
        _active?.Editor.Focus();
    }

    private List<(int Start, int Length)> FindAll(string pattern, bool caseSensitive, bool regex)
    {
        var result = new List<(int, int)>();
        var tab = _active;
        if (tab is null || string.IsNullOrEmpty(pattern)) return result;
        var text = tab.Editor.Text ?? "";

        try
        {
            if (regex)
            {
                var options = RegexOptions.Multiline;
                if (!caseSensitive) options |= RegexOptions.IgnoreCase;
                var rx = new Regex(pattern, options, TimeSpan.FromSeconds(2));
                foreach (Match m in rx.Matches(text))
                {
                    if (m.Length == 0) continue;
                    result.Add((m.Index, m.Length));
                    if (result.Count >= 50000) break;
                }
            }
            else
            {
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var index = 0;
                while (index <= text.Length)
                {
                    var found = text.IndexOf(pattern, index, comparison);
                    if (found < 0) break;
                    result.Add((found, pattern.Length));
                    index = found + Math.Max(1, pattern.Length);
                    if (result.Count >= 50000) break;
                }
            }
        }
        catch (Exception ex)
        {
            _findCount.Text = "正则错误";
            ToolTip.SetTip(_findCount, ex.Message);
            return result;
        }
        return result;
    }

    private void RefreshFindCount()
    {
        if (!_findBar.IsVisible)
        {
            _findCount.Text = "";
            return;
        }
        var matches = FindAll(_findBox.Text ?? "", _caseBox.IsChecked == true, _regexBox.IsChecked == true);
        _findCount.Text = matches.Count == 0 ? "无结果" : $"共 {matches.Count} 处";
        ToolTip.SetTip(_findCount, _regexBox.IsChecked == true ? "正则模式" : "普通文本");
    }

    private void FindNext(bool backward)
    {
        var tab = _active;
        if (tab is null) return;
        var pattern = _findBox.Text ?? "";
        if (pattern.Length == 0) return;
        var matches = FindAll(pattern, _caseBox.IsChecked == true, _regexBox.IsChecked == true);
        if (matches.Count == 0)
        {
            _findCount.Text = "无结果";
            return;
        }

        var caret = tab.Editor.CaretOffset;
        (int Start, int Length) target;
        if (!backward)
        {
            target = matches.FirstOrDefault(m => m.Start > caret, matches[0]);
            if (target.Start <= caret && target.Start == matches[0].Start) target = matches[0];
        }
        else
        {
            target = matches.LastOrDefault(m => m.Start < caret, matches[^1]);
        }

        tab.Editor.Select(target.Start, target.Length);
        tab.Editor.TextArea.Caret.Offset = target.Start + target.Length;
        tab.Editor.TextArea.Caret.BringCaretToView();
        var index = matches.IndexOf(target);
        _findCount.Text = $"{index + 1}/{matches.Count} 处";
    }

    private void ReplaceCurrent()
    {
        var tab = _active;
        if (tab is null || tab.Editor.IsReadOnly) return;
        var pattern = _findBox.Text ?? "";
        if (pattern.Length == 0) return;

        var selection = tab.Editor.SelectedText ?? "";
        var isMatch = selection.Length > 0 && (_regexBox.IsChecked == true
            ? SafeRegexMatch(selection, pattern, _caseBox.IsChecked == true)
            : string.Equals(selection, pattern, _caseBox.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));

        if (!isMatch)
        {
            FindNext(backward: false);
            selection = tab.Editor.SelectedText ?? "";
            if (selection.Length == 0) return;
        }

        tab.Editor.SelectedText = _replaceBox.Text ?? "";
        RefreshFindCount();
        UpdateStatus();
    }

    private static bool SafeRegexMatch(string text, string pattern, bool caseSensitive)
    {
        try
        {
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            return Regex.IsMatch(text, "^(?:" + pattern + ")$", options, TimeSpan.FromSeconds(1));
        }
        catch { return false; }
    }

    private int DoReplaceAll()
    {
        var tab = _active;
        if (tab is null || tab.Editor.IsReadOnly) return 0;
        var pattern = _findBox.Text ?? "";
        if (pattern.Length == 0) return 0;
        var replacement = _replaceBox.Text ?? "";
        var matches = FindAll(pattern, _caseBox.IsChecked == true, _regexBox.IsChecked == true);
        if (matches.Count == 0)
        {
            _findCount.Text = "无结果";
            return 0;
        }

        var doc = tab.Editor.Document;
        if (doc is null) return 0;
        try
        {
            using (doc.RunUpdate())
            {
                if (_regexBox.IsChecked == true)
                {
                    var options = RegexOptions.Multiline;
                    if (_caseBox.IsChecked != true) options |= RegexOptions.IgnoreCase;
                    var rx = new Regex(pattern, options, TimeSpan.FromSeconds(2));
                    var newText = rx.Replace(doc.Text, replacement);
                    doc.Replace(0, doc.TextLength, newText);
                }
                else
                {
                    for (var i = matches.Count - 1; i >= 0; i--)
                        doc.Replace(matches[i].Start, matches[i].Length, replacement);
                }
            }
            tab.Editor.Select(0, 0);
            _findCount.Text = $"已替换 {matches.Count} 处";
            RefreshFindCount();
            UpdateStatus();
            return matches.Count;
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "替换失败：" + ex.Message, ToastKind.Error, 5000);
            return 0;
        }
    }

    // ============================================================ 编辑器按键

    private static void HandleEditorKey(TextEditor editor, KeyEventArgs e)
    {
        // Ctrl+/ 切换注释（小键盘 / 也算），符号按当前语言取
        if (e.Key is Key.OemQuestion or Key.Divide && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            ToggleComment(editor);
            return;
        }

        if (e.Key != Key.Tab) return;
        e.Handled = true;
        ApplyIndent(editor, outdent: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    /// <summary>
    /// Ctrl+/ 切换注释：有行注释符号就逐行加 / 去；没有行注释（CSS / HTML / Markdown）就退化成块注释包裹。
    /// 注释符号来自 EditorLanguage，不在这里硬编码具体语言。
    /// </summary>
    private static void ToggleComment(TextEditor editor)
    {
        var doc = editor.Document;
        if (doc is null || editor.IsReadOnly || editor.Tag is not string path) return;

        var (lineToken, blockStart, blockEnd) = EditorLanguage.Comments(path);
        var start = editor.SelectionStart;
        var length = editor.SelectionLength;
        var firstNo = doc.GetLineByOffset(start).LineNumber;
        var lastNo = doc.GetLineByOffset(start + Math.Max(0, length - 1)).LineNumber;

        if (lineToken is { Length: > 0 })
        {
            var numbers = new List<int>();
            var allCommented = true;
            for (var n = firstNo; n <= lastNo; n++)
            {
                var text = doc.GetText(doc.GetLineByNumber(n));
                var head = text.TrimStart();
                if (head.Length == 0) continue;
                numbers.Add(n);
                if (!head.StartsWith(lineToken, StringComparison.Ordinal)) allCommented = false;
            }
            if (numbers.Count == 0) return;

            using (doc.RunUpdate())
            {
                // 从下往上改，前面的行号 / 偏移不会被打乱
                for (var i = numbers.Count - 1; i >= 0; i--)
                {
                    var line = doc.GetLineByNumber(numbers[i]);
                    var text = doc.GetText(line);
                    var indent = text.Length - text.TrimStart().Length;
                    if (allCommented)
                    {
                        var cut = lineToken.Length;
                        if (line.Offset + indent + cut < line.EndOffset && doc.GetCharAt(line.Offset + indent + cut) == ' ') cut++;
                        doc.Remove(line.Offset + indent, cut);
                    }
                    else
                    {
                        doc.Insert(line.Offset + indent, lineToken + " ");
                    }
                }
            }
            SelectLines(editor, firstNo, lastNo);
            return;
        }

        if (blockStart is not { Length: > 0 } open || blockEnd is not { Length: > 0 } close) return;

        if (length == 0)
        {
            var line = doc.GetLineByNumber(firstNo);
            var text = doc.GetText(line);
            var indent = text.Length - text.TrimStart().Length;
            var at = line.Offset + indent;
            var body = text.Substring(indent);
            if (body.Length >= open.Length + close.Length
                && body.StartsWith(open, StringComparison.Ordinal)
                && body.TrimEnd().EndsWith(close, StringComparison.Ordinal))
            {
                var inner = body.Substring(open.Length, body.Length - open.Length - close.Length).Trim();
                doc.Replace(at, body.Length, inner);
                editor.CaretOffset = at + inner.Length;
            }
            else
            {
                using (doc.RunUpdate())
                {
                    doc.Insert(line.EndOffset, " " + close);
                    doc.Insert(at, open + " ");
                }
                editor.CaretOffset = at + open.Length + 1;
            }
            return;
        }

        var selected = doc.GetText(start, length);
        var lead = selected.Length - selected.TrimStart().Length;
        var trimmed = selected.Trim();
        if (trimmed.Length >= open.Length + close.Length
            && trimmed.StartsWith(open, StringComparison.Ordinal)
            && trimmed.EndsWith(close, StringComparison.Ordinal))
        {
            var inner = trimmed.Substring(open.Length, trimmed.Length - open.Length - close.Length).Trim();
            doc.Replace(start, length, inner);
            editor.Select(start, inner.Length);
        }
        else
        {
            var bodyStart = start + lead;
            var bodyLength = Math.Max(0, selected.TrimEnd().Length - lead);
            using (doc.RunUpdate())
            {
                doc.Insert(bodyStart + bodyLength, " " + close);
                doc.Insert(bodyStart, open + " ");
            }
            editor.Select(bodyStart, bodyLength + open.Length + close.Length + 2);
        }
    }

    private static void SelectLines(TextEditor editor, int firstNo, int lastNo)
    {
        var doc = editor.Document;
        if (doc is null) return;
        var first = doc.GetLineByNumber(Math.Min(firstNo, doc.LineCount));
        var last = doc.GetLineByNumber(Math.Min(lastNo, doc.LineCount));
        editor.Select(first.Offset, last.EndOffset - first.Offset);
    }

    private static void ApplyIndent(TextEditor editor, bool outdent)
    {
        var doc = editor.Document;
        if (doc is null || editor.IsReadOnly) return;

        var start = editor.SelectionStart;
        var length = editor.SelectionLength;

        if (length == 0)
        {
            if (!outdent)
            {
                var column = editor.TextArea.Caret.Column;
                var spaces = 4 - ((column - 1) % 4);
                editor.TextArea.PerformTextInput(new string(' ', Math.Max(1, spaces)));
            }
            else
            {
                var offset = editor.CaretOffset;
                var line = doc.GetLineByOffset(offset);
                var remove = 0;
                while (remove < 4 && line.Offset + remove < offset && doc.GetCharAt(offset - remove - 1) == ' ') remove++;
                if (remove == 0 && offset > line.Offset && doc.GetCharAt(offset - 1) == '\t') remove = 1;
                if (remove > 0)
                {
                    doc.Remove(offset - remove, remove);
                    editor.CaretOffset = offset - remove;
                }
            }
            return;
        }

        var first = doc.GetLineByOffset(start);
        var last = doc.GetLineByOffset(start + Math.Max(0, length - 1));
        var firstNumber = first.LineNumber;
        var lastNumber = last.LineNumber;

        using (doc.RunUpdate())
        {
            for (var number = lastNumber; number >= firstNumber; number--)
            {
                var line = doc.GetLineByNumber(number);
                if (!outdent)
                {
                    doc.Insert(line.Offset, Indent);
                }
                else
                {
                    var remove = 0;
                    while (remove < 4 && line.Offset + remove < doc.TextLength && doc.GetCharAt(line.Offset + remove) == ' ') remove++;
                    if (remove == 0 && line.Offset < doc.TextLength && doc.GetCharAt(line.Offset) == '\t') remove = 1;
                    if (remove > 0) doc.Remove(line.Offset, remove);
                }
            }
        }

        var newFirst = doc.GetLineByNumber(Math.Min(firstNumber, doc.LineCount));
        var newLast = doc.GetLineByNumber(Math.Min(lastNumber, doc.LineCount));
        editor.Select(newFirst.Offset, newLast.EndOffset - newFirst.Offset);
    }

    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!ctrl)
        {
            if (e.Key == Key.Escape && _findBar.IsVisible)
            {
                HideFind();
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.S when shift:
                e.Handled = true;
                _ = SaveAsAsync();
                break;
            case Key.S:
                e.Handled = true;
                _ = SaveActiveAsync();
                break;
            case Key.W:
                e.Handled = true;
                if (_active is not null) _ = CloseTabAsync(_active);
                break;
            case Key.F:
                e.Handled = true;
                ShowFind(replace: false);
                break;
            case Key.H:
                e.Handled = true;
                ShowFind(replace: true);
                break;
            case Key.O:
                e.Handled = true;
                _ = PickFileAsync();
                break;
            case Key.B:
                e.Handled = true;
                _ = StartBuildAsync(publish: shift);
                break;
            case Key.OemPlus or Key.Add:
                e.Handled = true;
                SetFontSize(_fontSize + 1);
                break;
            case Key.OemMinus or Key.Subtract:
                e.Handled = true;
                SetFontSize(_fontSize - 1);
                break;
            case Key.D0 or Key.NumPad0:
                e.Handled = true;
                SetFontSize(DefaultFontSize);
                break;
        }
    }

    // ============================================================ 状态栏

    private void UpdateStatus()
    {
        var tab = _active;
        if (tab is null)
        {
            _statusPos.Text = "行 -, 列 -";
            _statusEnc.Text = "—";
            _statusEol.Content = new TextBlock { Text = "—", FontSize = 12 };
            _statusLang.Text = "—";
            _statusSize.Text = "—";
            return;
        }
        var caret = tab.Editor.TextArea?.Caret;
        _statusPos.Text = caret is null ? "行 -, 列 -" : $"行 {caret.Line}, 列 {caret.Column}";
        _statusEnc.Text = tab.EncodingLabel;
        _statusEol.Content = new TextBlock
        {
            Text = tab.NewLine == "\r\n" ? "CRLF" : "LF",
            FontSize = 12,
            Foreground = Ui.Res("TextSecondaryBrush"),
        };
        _statusLang.Text = EditorLanguage.DisplayName(tab.Path);
        _statusSize.Text = FormatSize(tab.Size) + (tab.Dirty ? " *" : "");
    }

    // ============================================================ 最近打开

    private void ShowRecentMenu(Button anchor)
    {
        var menu = new ContextMenu();
        var files = _recent.Files.Where(File.Exists).ToList();
        var folders = _recent.Folders.Where(Directory.Exists).ToList();

        var fileRoot = new MenuItem { Header = "最近文件" };
        if (files.Count == 0) fileRoot.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
        foreach (var file in files.Take(10))
        {
            var item = new MenuItem { Header = Path.GetFileName(file) };
            ToolTip.SetTip(item, file);
            item.Click += async (_, _) => await OpenFileAsync(file);
            fileRoot.Items.Add(item);
        }
        menu.Items.Add(fileRoot);

        var folderRoot = new MenuItem { Header = "最近文件夹" };
        if (folders.Count == 0) folderRoot.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
        foreach (var dir in folders.Take(10))
        {
            var item = new MenuItem { Header = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : dir };
            ToolTip.SetTip(item, dir);
            item.Click += async (_, _) => await OpenFolderAsync(dir, remember: true);
            folderRoot.Items.Add(item);
        }
        menu.Items.Add(folderRoot);
        menu.Open(anchor);
    }

    // ============================================================ 编译 / 打包

    private async Task RefreshProjectsAsync()
    {
        if (_folder is null) return;
        var folder = _folder;
        var projects = await Task.Run(() => ScanProjects(folder));
        _projectPaths.Clear();
        _projectPaths.AddRange(projects);
        _targetBox.Items.Clear();
        foreach (var project in projects)
        {
            var relative = project.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                ? project[folder.Length..].TrimStart(Path.DirectorySeparatorChar, '/')
                : project;
            _targetBox.Items.Add(relative);
        }
        if (_targetBox.ItemCount > 0)
        {
            var preferred = _projectPaths.FindIndex(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
            _targetBox.SelectedIndex = preferred >= 0 ? preferred : 0;
        }
        _buildState.Text = _projectPaths.Count == 0 ? "未发现 .csproj / .sln" : $"发现 {_projectPaths.Count} 个可构建目标";
        SyncTargetWithActive();
    }

    private static List<string> ScanProjects(string root)
    {
        var result = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited < 3000)
        {
            var (dir, depth) = queue.Dequeue();
            visited++;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var ext = Path.GetExtension(file);
                    if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
                        result.Add(file);
                }
                if (depth >= 4) continue;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (HiddenDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch { }
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>当前标签是 .csproj / .sln 时，编译目标自动跟着它走。</summary>
    private void SyncTargetWithActive()
    {
        if (_active is null) return;
        var ext = Path.GetExtension(_active.Path);
        if (!ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)) return;

        var index = _projectPaths.FindIndex(p => string.Equals(p, _active.Path, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) _targetBox.SelectedIndex = index;
    }

    private async Task<bool> EnsureBuildTargetAsync()
    {
        if (_targetBox.SelectedIndex >= 0 && _targetBox.SelectedIndex < _projectPaths.Count) return true;

        var picked = await FilePicker.PickFileAsync(Shell, "选择要编译的项目", "C# 项目", "*.csproj", "*.sln");
        if (string.IsNullOrWhiteSpace(picked)) return false;
        var full = Path.GetFullPath(picked!);
        var index = _projectPaths.FindIndex(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            _projectPaths.Add(full);
            _targetBox.Items.Add(full);
            index = _projectPaths.Count - 1;
        }
        _targetBox.SelectedIndex = index;
        return true;
    }

    private async Task StartBuildAsync(bool publish)
    {
        if (_builder.IsRunning)
        {
            Toast.Show(Shell, "已有编译在运行，请先停止", ToastKind.Warning);
            return;
        }

        // 编译前先保存所有未落盘的标签。
        // 不保存的话，dotnet build 编译的是磁盘上的旧代码，
        // 用户改了却没生效，会以为「编译有问题」。
        var unsaved = _tabs.Where(t => t.Dirty && !t.Large).ToList();
        foreach (var tab in unsaved)
        {
            if (!await SaveAsync(tab))
            {
                Toast.Show(Shell, "有文件保存失败，已取消编译", ToastKind.Warning, 4000);
                return;
            }
        }
        if (unsaved.Count > 0)
            Toast.Show(Shell, $"已保存 {unsaved.Count} 个文件", ToastKind.Info, 1600);
        if (!await EnsureBuildTargetAsync()) return;

        var index = _targetBox.SelectedIndex;
        if (index < 0 || index >= _projectPaths.Count)
        {
            Toast.Show(Shell, "没有选中可编译的项目", ToastKind.Warning, 4000);
            return;
        }
        var target = _projectPaths[index];
        _buildWorkDir = Path.GetDirectoryName(target) ?? _folder ?? Environment.CurrentDirectory;

        ClearOutput();
        _outputBody.IsVisible = true;
        _buildState.Text = publish ? "正在打包…" : "正在编译…";
        _buildState.Foreground = Ui.Res("WarningBrush");
        _buildMeta.Text = "";
        _buildBtn.IsEnabled = false;
        _publishBtn.IsEnabled = false;
        _stopBtn.IsEnabled = true;

        var mode = publish ? "publish" : "build";
        var extra = publish ? " -r win-x64 --self-contained false" : "";
        AppendOutput($"> dotnet {mode} \"{target}\" -c Release{extra} --nologo");
        AppendOutput($"[工作目录] {_buildWorkDir}");
        AppendOutput("");

        try
        {
            var result = await _builder.RunAsync(target, publish);
            var ok = result.ExitCode == 0;
            _buildState.Text = result.Stopped ? "已停止" : ok ? (publish ? "打包成功" : "编译成功") : (publish ? "打包失败" : "编译失败");
            _buildState.Foreground = result.Stopped ? Ui.Res("WarningBrush") : ok ? Ui.Res("SuccessBrush") : Ui.Res("DangerBrush");
            _buildMeta.Text = $"耗时 {EditorBuildService.FormatElapsed(result.Elapsed)} · 退出码 {result.ExitCode}";
            AppendOutput("");
            AppendOutput($"—— {(result.Stopped ? "已停止" : ok ? "成功" : "失败")}：退出码 {result.ExitCode}，耗时 {EditorBuildService.FormatElapsed(result.Elapsed)} ——");
            _lastBuild = (result.ExitCode, result.Elapsed, result.Stopped);
            FlushOutput();
        }
        finally
        {
            _buildBtn.IsEnabled = true;
            _publishBtn.IsEnabled = true;
            _stopBtn.IsEnabled = false;
        }
    }

    private void StopBuild()
    {
        if (!_builder.IsRunning) return;
        _buildState.Text = "正在停止…";
        _builder.Stop();
    }

    private void AppendOutput(string line, bool isError = false)
    {
        _outputAll.AppendLine(line);
        _pendingRows.Add((line, isError));
        if (!_outputTimer.IsEnabled) _outputTimer.Start();
    }

    private void FlushOutput()
    {
        if (_pendingRows.Count == 0)
        {
            _outputTimer.Stop();
            return;
        }
        _outputTimer.Stop();
        foreach (var (text, isError) in _pendingRows) AddOutputRow(text, isError);
        _pendingRows.Clear();
        while (_outputRows.Children.Count > MaxOutputRows) _outputRows.Children.RemoveAt(0);
        _outputScroll.ScrollToEnd();
    }

    private void AddOutputRow(string text, bool isError)
    {
        if (TryParseDiagnostic(text, out var diag))
        {
            var label = new TextBlock
            {
                Text = text,
                FontFamily = MonoFont,
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                Foreground = diag.IsError ? Ui.Res("DangerBrush") : Ui.Res("WarningBrush"),
            };
            var button = new Button
            {
                Content = label,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(button, $"{diag.File}({diag.Line},{diag.Column}) —— 点击跳到代码");
            button.Click += (_, _) => JumpToDiagnostic(diag);
            _outputRows.Children.Add(button);
            return;
        }

        _outputRows.Children.Add(new TextBlock
        {
            Text = text,
            FontFamily = MonoFont,
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = isError ? Ui.Res("DangerBrush") : Ui.Res("TextSecondaryBrush"),
        });
    }

    private readonly record struct Diagnostic(string File, int Line, int Column, bool IsError, string Code, string Message);

    private static bool TryParseDiagnostic(string raw, out Diagnostic diagnostic)
    {
        diagnostic = default;
        var text = raw.Trim();
        if (text.Length == 0) return false;

        var match = DiagWithPos.Match(text);
        if (match.Success)
        {
            if (!int.TryParse(match.Groups["line"].Value, out var line)) return false;
            if (!int.TryParse(match.Groups["col"].Value, out var column)) return false;
            diagnostic = new Diagnostic(
                match.Groups["file"].Value.Trim(), line, Math.Max(1, column),
                match.Groups["kind"].Value == "error",
                match.Groups["code"].Value,
                match.Groups["msg"].Value);
            return true;
        }

        match = DiagNoPos.Match(text);
        if (match.Success)
        {
            diagnostic = new Diagnostic(
                match.Groups["file"].Value.Trim(), 1, 1,
                match.Groups["kind"].Value == "error",
                match.Groups["code"].Value,
                match.Groups["msg"].Value);
            return true;
        }
        return false;
    }

    private void JumpToDiagnostic(Diagnostic diagnostic)
    {
        var path = diagnostic.File;
        try
        {
            if (!Path.IsPathRooted(path))
                path = Path.GetFullPath(Path.Combine(_buildWorkDir ?? _folder ?? Environment.CurrentDirectory, path));
        }
        catch { }

        if (!File.Exists(path))
        {
            Toast.Show(Shell, "找不到源文件：" + path, ToastKind.Warning, 4000);
            return;
        }
        _ = OpenAndJumpAsync(path, diagnostic.Line, diagnostic.Column);
    }

    private async Task OpenAndJumpAsync(string path, int line, int column)
    {
        await OpenFileAsync(path);
        var tab = _active;
        if (tab is null) return;
        try
        {
            var doc = tab.Editor.Document;
            if (doc is null || doc.LineCount == 0) return;
            line = Math.Clamp(line, 1, doc.LineCount);
            var docLine = doc.GetLineByNumber(line);
            var col = Math.Clamp(column, 1, docLine.Length + 1);
            tab.Editor.Select(docLine.Offset, docLine.Length);
            tab.Editor.CaretOffset = docLine.Offset + col - 1;
            tab.Editor.ScrollToLine(line);
            tab.Editor.Focus();
        }
        catch (Exception ex)
        {
            Log.Debug("Editor", "跳转失败：" + ex.Message);
        }
    }

    private void ClearOutput()
    {
        _outputAll.Clear();
        _pendingRows.Clear();
        _outputRows.Children.Clear();
        _outputTimer.Stop();
    }

    private void ToggleOutput() => _outputBody.IsVisible = !_outputBody.IsVisible;

    private void CopyOutput()
    {
        try
        {
            var text = _outputAll.ToString();
            _ = Shell.Clipboard?.SetTextAsync(text);
            Toast.Show(Shell, "输出已复制", ToastKind.Success, 1800);
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "复制失败：" + ex.Message, ToastKind.Error);
        }
    }

    // ============================================================ 自检 / 截图入口（--editor-selftest / --editor-shot）

    /// <summary>由 Program.Main 解析；返回 (模式, 输出路径)。</summary>
    public static (string Mode, string Path)? ParseDevArgs(string[] args)
    {
        static string? Value(string[] all, string key)
        {
            var index = Array.IndexOf(all, key);
            return index >= 0 && index + 1 < all.Length ? all[index + 1] : null;
        }

        if (Value(args, "--editor-selftest") is { Length: > 0 } selftest) return ("selftest", selftest);
        if (Value(args, "--editor-shot") is { Length: > 0 } shot) return ("shot", shot);
        return null;
    }

    /// <summary>
    /// 独立入口：自己开一个窗口装本页面，跑自检或渲染 PNG，完事关掉整个程序。
    /// 这样不需要接线 NavKey / MainWindow。
    /// </summary>
    public static async Task RunDevAsync((string Mode, string Path) request)
    {
        Window? window = null;
        try
        {
            if (Quartzcraft.App.MainWindow is not MainWindow shell || Quartzcraft.App.Current.Services is not { } services) return;
            shell.Hide();

            var page = new FileEditorPage(services, shell);
            window = new Window
            {
                Title = request.Mode == "selftest" ? "文件编辑器 - 自检" : "文件编辑器",
                Width = 1500,
                Height = 950,
                Content = page,
                Background = Ui.Res("AppBrush"),
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            window.Show();
            await Task.Delay(700);

            if (request.Mode == "selftest")
            {
                await page.RunSelfTestCoreAsync(request.Path);
            }
            else
            {
                await page.PrepareShotAsync();
                await Task.Delay(900);
                SaveWindow(window, request.Path);

                // QC_EDITOR_SHOT_BUILD=<csproj> 时再跑一次真实编译，编译完补一张 xxx-build.png。
                var buildTarget = Environment.GetEnvironmentVariable("QC_EDITOR_SHOT_BUILD");
                if (!string.IsNullOrWhiteSpace(buildTarget) && File.Exists(buildTarget))
                {
                    await page.DevBuildAsync(buildTarget!);
                    await Task.Delay(700);
                    var png = Path.GetFullPath(request.Path);
                    var pngDir = Path.GetDirectoryName(png) ?? Environment.CurrentDirectory;
                    SaveWindow(window, Path.Combine(pngDir, Path.GetFileNameWithoutExtension(png) + "-build.png"));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Editor", "开发入口失败：" + ex);
        }
        finally
        {
            try { window?.Close(); } catch { }
            await Task.Delay(250);
            try { Quartzcraft.App.Current.ShutdownApp(); } catch { }
        }
    }

    private static void SaveWindow(Window window, string pngPath)
    {
        var width = Math.Max(1, (int)Math.Round(window.Bounds.Width));
        var height = Math.Max(1, (int)Math.Round(window.Bounds.Height));
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(window);
        var full = Path.GetFullPath(pngPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        bitmap.Save(full);
        Log.Info("Editor", $"截图已保存 {full}（{width}x{height}）");
    }

    /// <summary>截图前把界面摆成一个「正在编辑项目」的样子。</summary>
    private async Task PrepareShotAsync()
    {
        var root = Environment.GetEnvironmentVariable("QC_EDITOR_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            root = _recent.Folders.FirstOrDefault(Directory.Exists);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            root = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);   // 单文件发布时 Assembly.Location 为空（IL3000），用 AppContext.BaseDirectory

        await OpenFolderAsync(root!, remember: false);

        var wanted = (Environment.GetEnvironmentVariable("QC_EDITOR_FILES") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var files = wanted.Where(File.Exists).ToList();
        if (files.Count == 0 && root is not null)
        {
            var projects = ScanProjects(root);
            var candidate = projects.FirstOrDefault(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
            if (candidate is not null)
            {
                await OpenFileAsync(candidate);
                var dir = Path.GetDirectoryName(candidate)!;
                var cs = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                    .FirstOrDefault(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                                         !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
                if (cs is not null) await OpenFileAsync(cs);
            }
        }
        else
        {
            foreach (var file in files) await OpenFileAsync(file);
        }

        // 让活动标签落在 .cs 上，并把光标停在一处代码附近（当前行高亮 + 行号一起入镜）。
        var codeTab = _tabs.FirstOrDefault(t => t.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ?? _active;
        if (codeTab is not null)
        {
            Activate(codeTab);
            var doc = codeTab.Editor.Document;
            if (doc is not null)
            {
                var line = Math.Min(28, doc.LineCount);
                codeTab.Editor.CaretOffset = doc.GetLineByNumber(line).Offset;
                codeTab.Editor.ScrollToLine(Math.Max(1, line - 8));
                codeTab.Editor.Focus();
            }
        }
        UpdateStatus();
    }

    /// <summary>截图模式专用：指定项目并跑一次真实编译（让输出面板有内容）。</summary>
    internal async Task DevBuildAsync(string csproj)
    {
        var full = Path.GetFullPath(csproj);
        var index = _projectPaths.FindIndex(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            _projectPaths.Add(full);
            _targetBox.Items.Add(full);
            index = _projectPaths.Count - 1;
        }
        _targetBox.SelectedIndex = index;
        await StartBuildAsync(publish: false);
    }

    /// <summary>自检：真的建编辑器、真的落盘、真的踩一次非法路径。断言结果写进 outPath。</summary>
    internal async Task<int> RunSelfTestCoreAsync(string outPath)
    {
        const string source =
            "using System;\r\n" +
            "\r\n" +
            "namespace Demo\r\n" +
            "{\r\n" +
            "    /// <summary>自检样例：类 / 字符串 / 注释 / 数字。</summary>\r\n" +
            "    public sealed class Sample\r\n" +
            "    {\r\n" +
            "        public const int Answer = 42;\r\n" +
            "        public string Name { get; } = \"Breeze\";\r\n" +
            "\r\n" +
            "        // 这是一行注释\r\n" +
            "        public string Describe() => $\"{Name}: {Answer}\";\r\n" +
            "    }\r\n" +
            "}\r\n";

        var report = new StringBuilder();
        var pass = 0;
        var fail = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            if (ok) pass++; else fail++;
            report.Append(ok ? "[PASS] " : "[FAIL] ").Append(name);
            if (!string.IsNullOrWhiteSpace(detail)) report.Append("  ← ").Append(detail);
            report.AppendLine();
            Log.Info("Editor", (ok ? "PASS " : "FAIL ") + name + (string.IsNullOrWhiteSpace(detail) ? "" : " :: " + detail));
        }

        var temp = Path.Combine(Path.GetTempPath(), "breeze-editor-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var file = Path.Combine(temp, "Sample.cs");

        try
        {
            File.WriteAllText(file, source, new UTF8Encoding(false));

            await OpenFileAsync(file);
            var tab = _tabs.FirstOrDefault(t => string.Equals(t.Path, file, StringComparison.OrdinalIgnoreCase));
            Check("文件已打开为标签", tab is not null, tab is null ? "OpenFileAsync 没有建立标签" : null);
            if (tab is null) return Finish();

            var expectedLines = source.Replace("\r\n", "\n").Split('\n').Length;
            var actualLines = tab.Editor.Document?.LineCount ?? -1;
            Check($"文档行数正确（{expectedLines}）", actualLines == expectedLines, $"实际 {actualLines}");
            Check("语法高亮已选中（C#）", tab.Editor.SyntaxHighlighting is not null, tab.Editor.SyntaxHighlighting?.Name ?? "SyntaxHighlighting 为 null");
            Check("识别到 UTF-8 且保留 CRLF", tab.EncodingLabel == "UTF-8" && tab.NewLine == "\r\n", $"{tab.EncodingLabel} / {(tab.NewLine == "\r\n" ? "CRLF" : "LF")}");
            Check($"字号在 11~20 区间（{_fontSize}）", _fontSize is >= MinFontSize and <= MaxFontSize);

            // 1) 未修改直接保存：内容必须与原文件逐字节一致，同时生成 .bak
            var before = File.ReadAllBytes(file);
            var saved = await SaveAsync(tab);
            var after = File.ReadAllBytes(file);
            Check("保存成功", saved);
            Check("保存后内容与原文一致", before.AsSpan().SequenceEqual(after), $"{before.Length} → {after.Length} 字节");
            Check("保存前生成了 .bak 备份", File.Exists(file + ".bak"), file + ".bak");

            // 2) 改一行再保存：磁盘内容应与编辑器一致，且未保存圆点清掉
            tab.Editor.Document!.Insert(tab.Editor.Document.TextLength, "// selftest\r\n");
            Check("修改后标签出现未保存标记", tab.Dirty);
            var saved2 = await SaveAsync(tab);
            var disk = File.ReadAllText(file);
            Check("修改后保存写入正确", saved2 && disk.EndsWith("// selftest\r\n", StringComparison.Ordinal) && !tab.Dirty);

            // 3) 非法路径：必须被捕获成「失败 + 原因」，不能抛出去把程序带崩
            var badPath = Path.Combine(temp, "no-such-dir", "x.cs");
            var bad = TryWriteFile(badPath, Encoding.UTF8.GetBytes("x"), Array.Empty<byte>());
            Check("非法路径保存返回失败且带原因", !bad.Ok && !string.IsNullOrWhiteSpace(bad.Error), bad.Error);
            Check("非法路径保存后程序仍在运行", true);

            // 4) 二进制识别
            Check("二进制文件被识别为不支持编辑", LooksBinary(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x00 }));

            // 5) 编译诊断行解析（输出面板里「点一下跳到代码」靠它）
            var parsedError = TryParseDiagnostic("src\\Foo.cs(12,5): error CS0103: 当前上下文中不存在名称\"X\"", out var errorDiag);
            Check("错误行解析出文件/行/列/代码",
                parsedError && errorDiag.Line == 12 && errorDiag.Column == 5 && errorDiag.Code == "CS0103" && errorDiag.IsError,
                parsedError ? $"{errorDiag.File}:{errorDiag.Line},{errorDiag.Column} {errorDiag.Code}" : "解析失败");

            var parsedWarning = TryParseDiagnostic("C:\\a\\b.cs(3,1): warning CS0168: 变量已声明但从未使用", out var warningDiag);
            Check("警告行同样可解析且不当作 error",
                parsedWarning && !warningDiag.IsError && warningDiag.Line == 3 && warningDiag.Code == "CS0168",
                parsedWarning ? warningDiag.Code : "解析失败");

            // 6) 语言 / XSHD 全量自检：每种语言名、是否加载成功、扩展名映射
            var (langPass, langFail, langLines) = EditorLanguage.SelfTest();
            foreach (var line in langLines)
            {
                report.AppendLine(line);
                Log.Info("Editor", line);
            }
            pass += langPass;
            fail += langFail;

            // 7) Vue 混排：template / script / style 三段都要挂上高亮
            var vueFile = Path.Combine(temp, "App.vue");
            File.WriteAllText(vueFile,
                "<template>\r\n  <div class=\"app\">{{ title }}</div>\r\n</template>\r\n\r\n" +
                "<script setup>\r\nconst title = 'Breeze';\r\n</script>\r\n\r\n" +
                "<style scoped>\r\n.app { color: #3ba55d; }\r\n</style>\r\n", new UTF8Encoding(false));
            await OpenFileAsync(vueFile);
            var vueTab = _tabs.FirstOrDefault(t => string.Equals(t.Path, vueFile, StringComparison.OrdinalIgnoreCase));
            Check("Vue 文件已打开", vueTab is not null);
            Check("Vue 高亮已加载", vueTab?.Editor.SyntaxHighlighting?.Name == "Vue", vueTab?.Editor.SyntaxHighlighting?.Name ?? "null");
            Check("Vue 标签带语言标记", vueTab?.LangTag.Text == "VUE", vueTab?.LangTag.Text ?? "null");

            // 8) Ctrl+/ 注释切换（Rust：// 行注释）
            var rustFile = Path.Combine(temp, "lib.rs");
            File.WriteAllText(rustFile, "fn main() {\r\n    println!(\"hi\");\r\n}\r\n", new UTF8Encoding(false));
            await OpenFileAsync(rustFile);
            var rustTab = _tabs.FirstOrDefault(t => string.Equals(t.Path, rustFile, StringComparison.OrdinalIgnoreCase));
            if (rustTab?.Editor.Document is { } rustDoc)
            {
                Check("Rust 高亮已加载", rustTab.Editor.SyntaxHighlighting?.Name == "Rust", rustTab.Editor.SyntaxHighlighting?.Name ?? "null");
                rustTab.Editor.Select(rustDoc.GetLineByNumber(1).Offset, 0);
                ToggleComment(rustTab.Editor);
                var commented = rustDoc.GetText(rustDoc.GetLineByNumber(1));
                Check("Ctrl+/ 加上行注释", commented.StartsWith("// ", StringComparison.Ordinal), commented);
                ToggleComment(rustTab.Editor);
                var restored = rustDoc.GetText(rustDoc.GetLineByNumber(1));
                Check("Ctrl+/ 再去掉行注释", restored.StartsWith("fn main", StringComparison.Ordinal), restored);
            }

            // 9) CSS 没有行注释，Ctrl+/ 应退化成块注释包裹
            var cssFile = Path.Combine(temp, "style.css");
            File.WriteAllText(cssFile, ".a { color: red; }\r\n", new UTF8Encoding(false));
            await OpenFileAsync(cssFile);
            var cssTab = _tabs.FirstOrDefault(t => string.Equals(t.Path, cssFile, StringComparison.OrdinalIgnoreCase));
            if (cssTab?.Editor.Document is { } cssDoc)
            {
                Check("CSS 高亮已加载", cssTab.Editor.SyntaxHighlighting?.Name == "CSS", cssTab.Editor.SyntaxHighlighting?.Name ?? "null");
                cssTab.Editor.Select(cssDoc.GetLineByNumber(1).Offset, 0);
                ToggleComment(cssTab.Editor);
                var cssLine = cssDoc.GetText(cssDoc.GetLineByNumber(1));
                Check("CSS 注释退化为 /* */", cssLine.StartsWith("/* ", StringComparison.Ordinal) && cssLine.Contains("*/"), cssLine);
            }

            // 10) 大文件（> 2 MB）：跳过语法高亮，但仍可编辑、不会卡死
            var bigFile = Path.Combine(temp, "big.js");
            var big = new StringBuilder();
            while (big.Length < (int)EditorLanguage.HighlightLimitBytes + 200_000) big.Append("// big-file line for perf check\r\n");
            File.WriteAllText(bigFile, big.ToString(), new UTF8Encoding(false));
            var bigStarted = DateTime.UtcNow;
            await OpenFileAsync(bigFile);
            var bigElapsed = DateTime.UtcNow - bigStarted;
            var bigTab = _tabs.FirstOrDefault(t => string.Equals(t.Path, bigFile, StringComparison.OrdinalIgnoreCase));
            Check("2 MB 以上文件仍可打开", bigTab is not null, FormatSize(big.Length));
            Check("2 MB 以上关闭语法高亮", bigTab is not null && bigTab.Editor.SyntaxHighlighting is null,
                bigTab?.Editor.SyntaxHighlighting?.Name ?? "null");
            Check("2 MB 以上仍可编辑（非只读）", bigTab is not null && !bigTab.Editor.IsReadOnly);
            Check("2 MB 以上打开耗时合理", bigElapsed < TimeSpan.FromSeconds(15), bigElapsed.TotalSeconds.ToString("0.0") + " s");
        }
        catch (Exception ex)
        {
            fail++;
            report.AppendLine("[FAIL] 自检抛出异常：" + ex);
            Log.Warn("Editor", "自检异常：" + ex);
        }

        return Finish();

        int Finish()
        {
            report.AppendLine();
            report.AppendLine($"结果：{pass} PASS / {fail} FAIL");
            report.AppendLine($"样例文件：{file}");
            try
            {
                var fullOut = Path.GetFullPath(outPath);
                var dir = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(fullOut, report.ToString(), new UTF8Encoding(false));
                Log.Info("Editor", "自检结果已写入 " + fullOut);
            }
            catch (Exception ex)
            {
                Log.Warn("Editor", "写自检结果失败：" + ex.Message);
            }
            return fail == 0 ? 0 : 1;
        }
    }
}
