using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 种子地图：从本地存档的 level.dat 里读出种子，给出近似地形预览、
/// 一键复制种子，以及跳转到 Chunkbase / MCSeedMap 查精确地图。
/// </summary>
public sealed class SeedMapPage : PageBase
{
    private readonly ComboBox _instanceBox = new() { Width = 220 };
    private readonly StackPanel _worldList = new() { Spacing = 6 };
    private readonly TextBox _seedBox = new() { IsReadOnly = true, MinHeight = 34, FontFamily = new FontFamily("Consolas") };
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, Width = 280, Height = 280 };
    private readonly TextBlock _previewHint = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _worldMeta = new() { FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") };

    private List<McInstance> _instances = new();
    private List<WorldService.WorldInfo> _worlds = new();
    private WorldService.WorldInfo? _selected;

    public SeedMapPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(22, 8, 22, 12) };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "种子地图", FontSize = 20, FontWeight = FontWeight.Bold });
        title.Children.Add(Ui.Wrap("选一个本地存档，自动读出世界种子，并生成近似地形预览。", 12, "TextMutedBrush"));
        header.Children.Add(title);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(_instanceBox);
        actions.Children.Add(Ui.Button("导入存档文件夹…", _b => { _ = ImportFolderAsync(); }, icon: Ui.Icon(Ico.Folder, 14)));
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        root.Children.Add(header);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("320,*"),
            Margin = new Thickness(22, 0, 22, 22),
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // 左：存档列表
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        left.Children.Add(new TextBlock { Text = "本地存档", FontSize = 13, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var scroll = new ScrollViewer
        {
            Content = _worldList,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Grid.SetRow(scroll, 1);
        left.Children.Add(scroll);
        Grid.SetRow(_status, 2);
        left.Children.Add(_status);
        body.Children.Add(left);

        // 右：种子详情
        var seedRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        seedRow.Children.Add(_seedBox);
        var copy = Ui.Button("复制", _b => { _ = CopySeedAsync(); }, icon: Ui.Icon(Ico.Copy, 14));
        Grid.SetColumn(copy, 1);
        seedRow.Children.Add(copy);
        var reroll = Ui.Button("随机种子", _ => RollRandom(), icon: Ui.Icon(Ico.Refresh, 14));
        Grid.SetColumn(reroll, 2);
        seedRow.Children.Add(reroll);

        var previewCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new Border
                    {
                        CornerRadius = new CornerRadius(12),
                        ClipToBounds = true,
                        Background = Ui.Res("Panel2Brush"),
                        Child = _preview,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    _previewHint,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            Ui.Button("在 Chunkbase 打开", _ => OpenOnline("chunkbase"), icon: Ui.Icon(Ico.Link, 14)),
                            Ui.Button("在 MCSeedMap 打开", _ => OpenOnline("mcseedmap"), icon: Ui.Icon(Ico.Link, 14)),
                        },
                    },
                },
            },
        };

        var right = new StackPanel { Spacing = 12, Margin = new Thickness(16, 0, 0, 0) };
        right.Children.Add(seedRow);
        right.Children.Add(_worldMeta);
        right.Children.Add(previewCard);
        body.Children.Add(right);
        Grid.SetColumn(right, 1);

        Content = root;

        _instanceBox.SelectionChanged += (_, _) => LoadWorlds();
    }

    public override async Task LoadAsync()
    {
        try
        {
            _instances = await App.Instances.ScanAsync();
            _instanceBox.ItemsSource = _instances.Select(i => i.DisplayName ?? i.Name).ToList();
            if (_instances.Count > 0)
                _instanceBox.SelectedIndex = 0;
            else
                RenderEmptyWorlds("还没有实例", "先去「实例库」安装一个版本，再回来看存档种子。");
        }
        catch (Exception ex)
        {
            _status.Text = "扫描失败：" + ex.Message;
        }
    }

    private void LoadWorlds()
    {
        if (_instanceBox.SelectedIndex < 0 || _instanceBox.SelectedIndex >= _instances.Count) return;
        var instance = _instances[_instanceBox.SelectedIndex];
        _worlds = App.Worlds.Scan(instance);
        RenderWorlds();
    }

    private void RenderWorlds()
    {
        _worldList.Children.Clear();
        _status.Text = $"共 {_worlds.Count} 个存档";

        if (_worlds.Count == 0)
        {
            RenderEmptyWorlds("这个实例还没有存档", "进入游戏生成一个世界，或点右上角导入存档文件夹。");
            return;
        }

        foreach (var world in _worlds)
        {
            var thumb = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(8),
                Background = Ui.Res("AccentBrushSofter"),
                Child = Ui.Icon(Ico.SeedMap, 17, "AccentBrush"),
            };
            var texts = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock { Text = Ui.Ellipsis(world.Name, 18), FontSize = 12.5, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = $"{(world.Version ?? "未知版本")} · {world.SizeBytes / 1024.0 / 1024.0:0.#} MB", FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush") },
                },
            };
            var chevron = new TextBlock { Text = "›", FontSize = 16, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8,
            };
            content.Children.Add(thumb);
            Grid.SetColumn(texts, 1);
            content.Children.Add(texts);
            Grid.SetColumn(chevron, 2);
            content.Children.Add(chevron);

            var row = new Border
            {
                Classes = { "card2" },
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(10),
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Child = content,
            };
            ToolTip.SetTip(row, world.Path);
            row.PointerPressed += (_, _) => Select(world);
            _worldList.Children.Add(row);
        }

        Select(_worlds[0]);
    }

    private void RenderEmptyWorlds(string title, string subtitle)
    {
        _worldList.Children.Clear();
        _worldList.Children.Add(new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(6, 24),
            Children =
            {
                new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold },
                Ui.Wrap(subtitle, 11.5),
            },
        });
        _selected = null;
        _seedBox.Text = "";
        _worldMeta.Text = "";
        _preview.Source = null;
        _previewHint.Text = "";
    }

    private void Select(WorldService.WorldInfo world)
    {
        _selected = world;
        _seedBox.Text = world.HasLevelDat ? world.Seed.ToString() : "（这个存档没有 level.dat）";
        _worldMeta.Text = $"{world.Name}\n版本 {world.Version ?? "未知"} · 模式 {world.GameMode ?? "未知"} · 难度 {world.Difficulty ?? "未知"} · 最后游玩 {world.LastPlayed:yyyy-MM-dd HH:mm}";
        RenderPreview(world.Seed);
    }

    private void RollRandom()
    {
        var seed = Random.Shared.NextInt64();
        _selected = null;
        _seedBox.Text = seed.ToString();
        _worldMeta.Text = "随机种子预览（未绑定存档），复制后可在新建世界时粘贴。";
        RenderPreview(seed);
    }

    private async Task CopySeedAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(Shell)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(_seedBox.Text ?? "");
            Toast.Show(Shell, "种子已复制", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Toast.Show(Shell, "复制失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void OpenOnline(string which)
    {
        if (!long.TryParse(_seedBox.Text, out var seed))
        {
            Toast.Show(Shell, "先选一个有 level.dat 的存档", ToastKind.Info);
            return;
        }
        var url = which == "chunkbase"
            ? $"https://www.chunkbase.com/apps/seed-map#seed={seed}"
            : $"https://mcseedmap.net/?seed={seed}";
        try { global::Quartzcraft.App.OpenUrl(url); }
        catch (Exception ex) { Toast.Show(Shell, "打不开浏览器：" + ex.Message, ToastKind.Error); }
    }

    private async Task ImportFolderAsync()
    {
        var dir = await FilePicker.PickFolderAsync(Shell, "选择存档文件夹（里面应有 level.dat）");
        if (dir is null) return;
        var levelDat = System.IO.Path.Combine(dir, "level.dat");
        if (!System.IO.File.Exists(levelDat))
        {
            Toast.Show(Shell, "这里没有 level.dat，请选择单个世界文件夹", ToastKind.Error, 5000);
            return;
        }
        try
        {
            var info = ReadSingleWorld(dir);
            _worlds.Insert(0, info);
            RenderWorlds();
            Select(info);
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

    // ------------------------------------------------------------ 近似地形预览

    private void RenderPreview(long seed)
    {
        try
        {
            const int size = 256;
            var pixels = new int[size * size];
            // 先算高度场，颜色和山体阴影分开处理：直接拿高度差做光照，地形才有立体感。
            var heights = new double[size * size];
            var heatMap = new double[size * size];
            var dampMap = new double[size * size];
            var rng = new SeededNoise(seed);

            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var nx = (x - size / 2.0) / (size / 2.0);
                    var nz = (y - size / 2.0) / (size / 2.0);
                    var continent = rng.Fbm(nx * 1.7 + 3.1, nz * 1.7 - 5.3, 5);
                    var ridge = 1 - Math.Abs(rng.Fbm(nx * 3.4 - 12.7, nz * 3.4 + 8.2, 4));
                    var detail = rng.Fbm(nx * 7.5 + 1.9, nz * 7.5 - 2.4, 3);
                    var island = 0.16 - 0.22 * (nx * nx + nz * nz);

                    var h = continent * 0.95 + detail * 0.2 + island;
                    if (h > 0.16) h += ridge * (h - 0.16) * 0.9;   // 山脉抬升
                    heights[y * size + x] = h;
                    heatMap[y * size + x] = rng.Fbm(nx * 2.1 + 31.7, nz * 2.1 - 17.3, 3) * 1.8;
                    dampMap[y * size + x] = rng.Fbm(nx * 2.3 - 9.1, nz * 2.3 + 4.4, 3) * 1.8 + 0.06;
                }
            }

            double H(int x, int y) => heights[Math.Clamp(y, 0, size - 1) * size + Math.Clamp(x, 0, size - 1)];

            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var i = y * size + x;
                    var h = heights[i];
                    var heat = heatMap[i];
                    var damp = dampMap[i];

                    int r, g, b;
                    if (h < -0.02)
                    {
                        // 水越深越暗；浅海偏青
                        var depth = Math.Clamp((-h - 0.02) / 0.34, 0, 1);
                        (r, g, b) = Lerp((74, 146, 178), (13, 40, 78), depth);
                    }
                    else if (h < 0.018)
                    {
                        (r, g, b) = (216, 202, 148);
                    }
                    else if (h > 0.34)
                    {
                        var snow = Math.Clamp((h - 0.34) / 0.22, 0, 1);
                        (r, g, b) = Lerp((114, 116, 108), (238, 242, 246), snow);
                    }
                    else if (h > 0.24)
                    {
                        (r, g, b) = Lerp((96, 116, 88), (128, 132, 118), (h - 0.24) / 0.1);
                    }
                    else if (heat > 0.26 && damp < 0.02)
                    {
                        (r, g, b) = (214, 190, 116);
                    }
                    else if (heat < -0.22)
                    {
                        (r, g, b) = (116, 144, 120);
                    }
                    else if (damp > 0.16)
                    {
                        (r, g, b) = (54, 102, 54);
                    }
                    else if (damp > 0.02)
                    {
                        (r, g, b) = (74, 128, 66);
                    }
                    else
                    {
                        (r, g, b) = (124, 166, 86);
                    }

                    // 光从左上打过来：比较左右、上下高度差做山体阴影
                    var relief = (H(x - 1, y) - H(x + 1, y)) + (H(x, y - 1) - H(x, y + 1));
                    var shade = Math.Clamp(1 + relief * 26, 0.62, 1.32);
                    if (h < -0.02) shade = 0.94 + relief * 6;   // 水面只保留很轻的波纹明暗

                    r = (int)Math.Clamp(r * shade, 0, 255);
                    g = (int)Math.Clamp(g * shade, 0, 255);
                    b = (int)Math.Clamp(b * shade, 0, 255);

                    // 出生点标记：中心留一个浅色小圆点
                    var dx = x - size / 2;
                    var dy = y - size / 2;
                    var dist2 = dx * dx + dy * dy;
                    if (dist2 is >= 4 and <= 11)
                    {
                        r = (int)(r * 0.3 + 255 * 0.7);
                        g = (int)(g * 0.3 + 255 * 0.7);
                        b = (int)(b * 0.3 + 255 * 0.7);
                    }

                    pixels[i] = unchecked((int)(0xFF000000 | (uint)(r << 16) | (uint)(g << 8) | (uint)b));
                }
            }

            var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using (var fb = bitmap.Lock())
            {
                for (var y = 0; y < size; y++)
                    Marshal.Copy(pixels, y * size, fb.Address + y * fb.RowBytes, size);
            }
            _preview.Source = bitmap;
            _previewHint.Text = $"seed = {seed} · 以出生点为中心约 {size * 4} × {size * 4} 格的近似地貌。\n" +
                                "这是按种子哈希生成的示意渲染，不代表真实群系边界；精确地图请点下面的在线地图。";
        }
        catch (Exception ex)
        {
            _preview.Source = null;
            _previewHint.Text = "预览生成失败：" + ex.Message;
        }
    }

    private static (int, int, int) Lerp((int, int, int) a, (int, int, int) b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return ((int)(a.Item1 + (b.Item1 - a.Item1) * t),
                (int)(a.Item2 + (b.Item2 - a.Item2) * t),
                (int)(a.Item3 + (b.Item3 - a.Item3) * t));
    }

    /// <summary>由种子初始化的值噪声；只用来画示意图。</summary>
    private sealed class SeededNoise
    {
        private readonly long _seed;

        public SeededNoise(long seed) => _seed = seed;

        private double Hash(int x, int y)
        {
            unchecked
            {
                var h = _seed ^ (x * 374761393L) ^ (y * 668265263L);
                h = (h ^ (h >> 13)) * 1274126177L;
                h ^= h >> 16;
                return (h & 0xFFFFFF) / (double)0xFFFFFF;
            }
        }

        private double Smooth(double x, double y)
        {
            var xi = (int)Math.Floor(x);
            var yi = (int)Math.Floor(y);
            var xf = x - xi;
            var yf = y - yi;
            var u = xf * xf * (3 - 2 * xf);
            var v = yf * yf * (3 - 2 * yf);
            var a = Hash(xi, yi);
            var b = Hash(xi + 1, yi);
            var c = Hash(xi, yi + 1);
            var d = Hash(xi + 1, yi + 1);
            return (a + (b - a) * u) * (1 - v) + (c + (d - c) * u) * v;
        }

        public double Fbm(double x, double y, int octaves)
        {
            double sum = 0, amp = 0.5, freq = 1, norm = 0;
            for (var i = 0; i < octaves; i++)
            {
                sum += (Smooth(x * freq, y * freq) * 2 - 1) * amp;
                norm += amp;
                amp *= 0.5;
                freq *= 2;
            }
            return norm > 0 ? sum / norm : 0;
        }
    }
}
