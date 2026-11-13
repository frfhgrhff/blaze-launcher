using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Services;
using Quartzcraft.Services.Projection;
using Quartzcraft.Views.Controls;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 投影预览：把 .litematic / .schem / 结构文件读进来，用软件 3D 管线画出来。
/// 纹理直接取自当前实例的官方客户端 jar，不需要联网也不需要额外材质包。
/// </summary>
public sealed class ProjectionPage : PageBase
{
    private readonly ProjectionView3D _view = new();
    private readonly StackPanel _materials = new() { Spacing = 5 };
    private readonly TextBlock _name = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _meta = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") };
    private readonly Border _infoCard;
    private readonly TextBlock _matTitle;
    private readonly TextBlock _tip;
    private Border _editHost = new();

    // ---- 编辑工具栏
    private readonly Button _modeBtn;
    private readonly ComboBox _replaceCombo = new() { MinWidth = 148, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Button _replaceBtn;
    private readonly Button _deleteBtn;
    private readonly Button _sameBtn;
    private readonly Button _undoBtn;
    private readonly Button _saveBtn;
    private readonly TextBlock _selLabel = new()
    {
        FontSize = 11.5,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Ui.Res("TextMutedBrush"),
        MaxWidth = 170,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(4, 0, 0, 0),
    };

    private Projection? _current;
    private BlockTextures? _textures;

    public ProjectionPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = "投影预览", FontSize = 20, FontWeight = FontWeight.Bold });
        titles.Children.Add(new TextBlock
        {
            Text = "支持 .litematic / .schem / .nbt（结构）—— 纹理直接取官方客户端 jar。",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titles);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var open = Ui.Button("打开投影文件", async _ => await PickAsync(), icon: Ui.Icon(Ico.Folder, 14));
        open.Classes.Add("primary");
        var demo = Ui.Button("看示例", _ => { var task = OpenDemoAsync(); });
        var reset = Ui.Button("重置视角", _ => _view.ResetView(), icon: Ui.Icon(Ico.Refresh, 13));
        actions.Children.Add(open);
        actions.Children.Add(demo);
        actions.Children.Add(reset);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);

        var viewHost = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = _view,
        };

        // ---- 编辑工具栏：视角切换 / 点选 / 替换 / 批量
        _modeBtn = Ui.Button("自由视角", _ => ToggleFreeMode());
        _sameBtn = Ui.Button("全选同类型", _ =>
        {
            var n = _view.SelectAllOfType();
            if (n == 0) _selLabel.Text = _view.SelectedTypeName is null ? "先点一个方块" : "";
        });
        _replaceBtn = Ui.Button("替换", _ => DoReplace());
        _deleteBtn = Ui.Button("清除", _ => _view.ReplaceSelected("minecraft:air"));
        _undoBtn = Ui.Button("撤销", _ => { if (!_view.Undo()) _status.Text = "没有可撤销的操作"; });
        _saveBtn = Ui.Button("另存为…", async _ => await SaveCopyAsync(), icon: Ui.Icon(Ico.Copy, 13));

        foreach (var b in new[] { _replaceBtn, _deleteBtn, _sameBtn, _undoBtn, _saveBtn }) b.IsEnabled = false;

        var editBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        editBar.Children.Add(_modeBtn);
        editBar.Children.Add(new Border { Width = 1, Height = 18, Background = Ui.Res("BorderBrushSoft"), Margin = new Thickness(4, 0) });
        editBar.Children.Add(_sameBtn);
        editBar.Children.Add(_replaceCombo);
        editBar.Children.Add(_replaceBtn);
        editBar.Children.Add(_deleteBtn);
        editBar.Children.Add(new Border { Width = 1, Height = 18, Background = Ui.Res("BorderBrushSoft"), Margin = new Thickness(4, 0) });
        editBar.Children.Add(_undoBtn);
        editBar.Children.Add(_saveBtn);
        editBar.Children.Add(_selLabel);

        var editHost = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7),
            Margin = new Thickness(0, 10, 0, 0),
            Child = editBar,
            IsVisible = false,          // 打开投影后才有意义
        };
        _editHost = editHost;

        _view.SelectionChanged += UpdateSelectionUi;
        _view.ModelEdited += OnModelEdited;

        FillReplaceCombo();

        // ---- 右侧信息栏
        var side = new StackPanel { Spacing = 10 };
        var infoPanel = new StackPanel { Spacing = 6 };
        infoPanel.Children.Add(_name);
        infoPanel.Children.Add(_meta);
        _infoCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10),
            Child = infoPanel,
        };
        side.Children.Add(_infoCard);

        _matTitle = new TextBlock { Text = "主要材料", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Res("TextMutedBrush"), Margin = new Thickness(2, 4, 0, 0) };
        side.Children.Add(_matTitle);
        side.Children.Add(new ScrollViewer
        {
            Content = _materials,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        });

        _tip = new TextBlock
        {
            Text = "拖动旋转 · 滚轮缩放 · 点击方块可选中替换\n「自由视角」可以飞进结构内部\n把投影文件直接拖进窗口也能打开",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 6, 0, 0),
        };
        side.Children.Add(_tip);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,268"), Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(viewHost);
        var sideScroll = new ScrollViewer
        {
            Content = side,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Grid.SetColumn(sideScroll, 1);
        body.Children.Add(sideScroll);

        var root = new DockPanel { Margin = new Thickness(22, 8, 22, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        DockPanel.SetDock(_editHost, Dock.Top);
        root.Children.Add(_editHost);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(body);
        Content = root;

        ShowEmpty();
    }

    private void ShowEmpty()
    {
        _name.Text = "还没有打开投影";
        _meta.Text = "点右上角「打开投影文件」，或者直接把 .litematic 拖进启动器窗口。";
        _materials.Children.Clear();
        _matTitle.IsVisible = false;
        _tip.IsVisible = false;
        _editHost.IsVisible = false;
        _status.Text = "支持 Litematica（.litematic）、Sponge（.schem）、结构方块（.nbt）以及旧的 .schematic。";
    }

    public override Task LoadAsync()
    {
        if (_current is null)
        {
            // 截图 / 自检时用环境变量直接塞一个投影进来
            var demo = Environment.GetEnvironmentVariable("QC_DEMO_SCHEM");
            if (!string.IsNullOrWhiteSpace(demo) && File.Exists(demo)) return OpenAsync(demo);
            ShowEmpty();
        }
        return Task.CompletedTask;
    }

    private async Task PickAsync()
    {
        var path = await Core.FilePicker.PickFileAsync(Shell, "选择投影文件", "投影文件", "litematic", "schem", "schematic", "nbt");
        if (path is null) return;
        await OpenAsync(path);
    }

    /// <summary>没文件可看时给个小屋示例，能立刻看出这个页面是干什么的。</summary>
    private async Task OpenDemoAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "demo", "house.schem");
        if (!File.Exists(path))
        {
            _status.Text = "示例文件缺失（Assets/demo/house.schem）";
            return;
        }
        await OpenAsync(path);
    }

    /// <summary>加载并显示一个投影文件；拖入安装与页面按钮都走这里。</summary>
    public async Task OpenAsync(string path)
    {
        _status.Text = "正在解析 " + Path.GetFileName(path) + "…";
        try
        {
            var proj = await Task.Run(() => ProjectionLoader.Load(path));

            _status.Text = "正在准备方块纹理…";
            var instance = App.Instances.Instances.FirstOrDefault();
            // 先看用户绑定的目录，再退回常见安装位置（很多人把 .minecraft 放在 D 盘根目录）
            var jar = BlockTextures.FindClientJar(App.Settings.GameDirs, instance?.VersionId)
                      ?? BlockTextures.FindClientJar(Core.Paths.DefaultGameDirs(), instance?.VersionId);

            // 本地没有客户端 jar（或 jar 里没有 assets）时，按版本去官方资源镜像拉一份贴图，
            // 缓存下来下次直接读，不用重复下载。这就是「纹理材质拉取官方资源包」。
            var cacheDir = Path.Combine(Core.Paths.DataDir, "textures", "block");
            int fetched = 0;
            if (jar is null)
            {
                _status.Text = "本地没有客户端 jar，正在从官方资源镜像拉取方块材质…";
                try
                {
                    fetched = await BlockTextures.PrefetchAsync(
                        proj.Palette, instance?.VersionId, cacheDir,
                        msg => Core.Log.Info("Projection", msg), CancellationToken.None);
                }
                catch (Exception ex) { Core.Log.Warn("Projection", "拉取材质失败：" + ex.Message); }
            }

            _textures?.Dispose();
            _textures = await Task.Run(() => BlockTextures.Open(jar, cacheDir));

            _current = proj;
            _view.SetProjection(proj, _textures);
            FillReplaceCombo();
            _editHost.IsVisible = true;
            UpdateSelectionUi();

            _name.Text = proj.Name;
            var formatText = proj.Format switch
            {
                ProjectionFormat.Litematica => "Litematica",
                ProjectionFormat.Sponge => "Sponge",
                ProjectionFormat.Structure => "结构方块",
                ProjectionFormat.Mcedit => "MCEdit",
                _ => "未知",
            };
            _formatText = formatText;
            _meta.Text = $"{formatText} · {proj.SizeX}×{proj.SizeY}×{proj.SizeZ}\n" +
                        $"方块 {proj.NonAirCount:N0} 个 · {proj.Palette.Length} 种\n" +
                        (proj.Author is { Length: > 0 } a ? $"作者 {a}\n" : "");

            RenderMaterials(proj);

            var texText = _textures is null || _textures.IsEmpty
                ? "没找到客户端 jar，也没拉到在线材质，先用近似色显示"
                : _textures.SourceJar is not null
                    ? $"纹理来自 {Path.GetFileName(_textures.SourceJar)}"
                    : $"纹理来自官方资源镜像（本次拉取 {fetched} 张）";
            var missing = _view.MissingKinds;
            _status.Text = $"{proj.Name} 已加载 · 可见面 {_view.FaceCount:N0} · {texText}" +
                           (missing > 0 ? $" · {missing} 种方块没贴图，用近似色代替" : "") +
                           (_view.Simplified ? " · 模型较大，已抽样显示" : "");
            _view.InvalidateVisual();
        }
        catch (Exception ex)
        {
            _status.Text = "打不开这个投影：" + ex.Message;
            Core.Log.Warn("Projection", ex.ToString());
        }
    }

    private void RenderMaterials(Projection proj)
    {
        _matTitle.IsVisible = true;
        _tip.IsVisible = true;
        _materials.Children.Clear();
        var total = Math.Max(1, proj.NonAirCount);
        var top = proj.Counts.OrderByDescending(kv => kv.Value).Take(14).ToList();

        foreach (var (name, count) in top)
        {
            var tex = _textures?.Get(name, 2);
            var tint = BlockTextures.TintOf(name);
            var color = tex is not null
                ? Color.FromRgb(
                    (byte)(tex.R * ((tint >> 16) & 0xFF) / 255),
                    (byte)(tex.G * ((tint >> 8) & 0xFF) / 255),
                    (byte)(tex.B * (tint & 0xFF) / 255))
                : Color.FromUInt32(BlockTextures.FallbackColor(name) | 0xFF000000);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 1, 0, 1) };
            var swatch = MakeSwatch(tex, color, tint);
            row.Children.Add(swatch);

            var label = new TextBlock
            {
                Text = ShortName(name),
                FontSize = 11.5,
                Margin = new Thickness(7, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var num = new TextBlock
            {
                Text = count > 9999 ? $"{count / 1000.0:0.#}k" : count.ToString(),
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(num, 2);
            row.Children.Add(num);

            _materials.Children.Add(row);

            var bar = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = new SolidColorBrush(color, 0.55),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Max(4, 200 * count / (double)total),
                Margin = new Thickness(19, 0, 0, 5),
            };
            _materials.Children.Add(bar);
        }
    }

    /// <summary>16×16 的方块贴图直接当色块用，比平均色更能一眼认出是什么方块。</summary>
    private static Control MakeSwatch(BlockTex? tex, Color fallback, uint tint = 0xFFFFFF)
    {
        const int size = 14;
        if (tex is null || tex.W <= 0 || tex.H <= 0)
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(fallback),
                VerticalAlignment = VerticalAlignment.Center,
            };

        try
        {
            var bmp = new Avalonia.Media.Imaging.WriteableBitmap(
                new Avalonia.PixelSize(size, size), new Avalonia.Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);

            using (var fb = bmp.Lock())
            {
                var rowBytes = fb.RowBytes;
                var buf = new byte[rowBytes * size];
                for (var y = 0; y < size; y++)
                {
                    var ty = y * tex.H / size;
                    for (var x = 0; x < size; x++)
                    {
                        var tx = x * tex.W / size;
                        var si = (ty * tex.W + tx) * 4;
                        var a = tex.Rgba[si + 3];
                        var di = y * rowBytes + x * 4;
                        // 预乘：半透明的玻璃缩略图也不会变成白块
                        // 写入的是 BGRA 缓冲：di+0 = 蓝、di+1 = 绿、di+2 = 红
                        // tint 是 0xRRGGBB，各通道要对上，别把绿蓝乘反（水会被染成绿色）
                        buf[di + 0] = (byte)(tex.Rgba[si + 2] * a / 255 * (tint & 0xFF) / 255);
                        buf[di + 1] = (byte)(tex.Rgba[si + 1] * a / 255 * ((tint >> 8) & 0xFF) / 255);
                        buf[di + 2] = (byte)(tex.Rgba[si + 0] * a / 255 * ((tint >> 16) & 0xFF) / 255);
                        buf[di + 3] = a;
                    }
                }
                System.Runtime.InteropServices.Marshal.Copy(buf, 0, fb.Address, buf.Length);
            }

            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(3),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Image
                {
                    Source = bmp,
                    Stretch = Avalonia.Media.Stretch.Fill,
                    Width = size,
                    Height = size,
                },
            };
        }
        catch
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(fallback),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
    }

    // ---------------------------------------------------------------- 编辑

    private static readonly string[] CommonReplaceBlocks =
    {
        "minecraft:stone", "minecraft:cobblestone", "minecraft:stone_bricks", "minecraft:smooth_stone",
        "minecraft:dirt", "minecraft:grass_block", "minecraft:sand", "minecraft:gravel",
        "minecraft:oak_planks", "minecraft:spruce_planks", "minecraft:birch_planks", "minecraft:dark_oak_planks",
        "minecraft:glass", "minecraft:white_stained_glass", "minecraft:black_stained_glass",
        "minecraft:white_concrete", "minecraft:quartz_block", "minecraft:obsidian",
        "minecraft:iron_block", "minecraft:gold_block", "minecraft:diamond_block",
        "minecraft:sea_lantern", "minecraft:glowstone", "minecraft:bricks", "minecraft:air",
    };

    private void FillReplaceCombo()
    {
        _replaceCombo.Items.Clear();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var c in CommonReplaceBlocks) names.Add(c);
        if (_current is not null)
            foreach (var p in _current.Palette)
                names.Add(BlockShape.BaseName(p));
        foreach (var n in names) _replaceCombo.Items.Add(n);
        _replaceCombo.SelectedIndex = 0;
    }

    private void ToggleFreeMode()
    {
        if (_current is null) return;
        var free = !_view.IsFreeMode;
        _view.SetFreeMode(free);
        _modeBtn.Content = free ? "环绕视角" : "自由视角";
        _tip.Text = free
            ? "WASD 平移 · Q/E 升降 · 拖动转向 · 滚轮调速度\n贴近镜头的墙会自动隐藏，可以飞进建筑内部"
            : "拖动旋转 · 滚轮缩放\n点击方块选中（Shift/Ctrl 加选）";
        if (free) _view.Focus();
    }

    private void DoReplace()
    {
        if (_view.SelectedCount == 0)
        {
            _status.Text = "先点选方块（或「全选同类型」）再替换";
            return;
        }
        var name = _replaceCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!name.Contains(':')) name = "minecraft:" + name;
        var n = _view.SelectedCount;
        _view.ReplaceSelected(name);
        _status.Text = n == 1 ? "已替换 1 个方块" : $"已替换 {n:N0} 个方块（可撤销）";
    }

    private void UpdateSelectionUi()
    {
        var n = _view.SelectedCount;
        var type = _view.SelectedTypeName;
        _selLabel.Text = n switch
        {
            0 => "",
            1 => type is null ? "已选中 1 个" : $"已选中 1 个：{ShortName(type)}",
            _ => type is null ? $"已选中 {n:N0} 个" : $"已选中 {n:N0} 个 {ShortName(type)}",
        };
        var has = n > 0;
        _replaceBtn.IsEnabled = has;
        _deleteBtn.IsEnabled = has;
        _sameBtn.IsEnabled = _view.SelectedTypeName is not null;
        _undoBtn.IsEnabled = _view.CanUndo;
        _saveBtn.IsEnabled = _current is not null;
    }

    private void OnModelEdited()
    {
        if (_current is null) return;
        _current.RebuildCounts();
        if (_formatText is not null)
        {
            _meta.Text = $"{_formatText} · {_current.SizeX}×{_current.SizeY}×{_current.SizeZ}\n" +
                         $"方块 {_current.NonAirCount:N0} 个 · {_current.Palette.Length} 种\n" +
                         (_current.Author is { Length: > 0 } a ? $"作者 {a}\n" : "");
        }
        RenderMaterials(_current);
        UpdateSelectionUi();
    }

    private string? _formatText;

    private async Task SaveCopyAsync()
    {
        if (_current is null) return;
        var suggested = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(_current.SourcePath) ? "projection" : _current.SourcePath)
                        + "-编辑版.schem";
        var path = await Core.FilePicker.SaveFileAsync(Shell, "另存为 Sponge 结构文件", suggested, "Sponge 结构 (.schem)", "schem");
        if (path is null) return;
        try
        {
            SchemWriter.Write(_current, path);
            _status.Text = $"已保存 {Path.GetFileName(path)}（编辑结果已写为 .schem，litematica / 结构方块都能读）";
        }
        catch (Exception ex)
        {
            _status.Text = "保存失败：" + ex.Message;
            Core.Log.Warn("Projection", ex.ToString());
        }
    }

    private static string ShortName(string name)
    {
        var n = name.StartsWith("minecraft:") ? name[10..] : name;
        return n.Replace('_', ' ');
    }
}
