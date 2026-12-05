using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 新建实例：选游戏版本 + 加载器 + 安装位置，直接调用版本安装器补齐全部文件。
/// 对应功能包 G00 / G04 的「实例库 → 新建」入口。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "CancellationTokenSource 在每次重建/导航时取消并释放；页面本身由导航生命周期管理。")]
public sealed class CreateInstanceDialog : DialogBase
{
    public sealed class Result
    {
        public string InstanceName { get; init; } = "";
        public string InstalledId { get; init; } = "";
        public string GameDir { get; init; } = "";
    }

    private readonly AppServices _app;
    private readonly List<VersionManifest.VersionManifestEntry> _versions = new();

    /// <summary>从「游戏下载」页点某个版本进来时，预先选中它。</summary>
    public string? PresetVersion { get; init; }

    private readonly ComboBox _versionBox = new() { MinHeight = 34, Width = 220, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
    private readonly TextBox _search = new() { Watermark = "搜索版本，例如 1.20.1 / 1.21", MinHeight = 32 };
    private readonly TextBox _nameBox = new() { MinHeight = 34 };
    private readonly ComboBox _dirBox = new() { MinHeight = 34 };
    private readonly ComboBox _loaderVersionBox = new() { MinHeight = 34 };
    private readonly StackPanel _loaderVersionField;
    private readonly WrapPanel _loaderChips = new() { ItemWidth = double.NaN };
    private readonly TextBox _log = LogBox(150);
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 5, IsVisible = false };
    private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _progressPanel = new() { Spacing = 8, IsVisible = false };

    private string _loader = "vanilla";
    private VersionKind _kind = VersionKind.Release;
    private readonly StackPanel _kindRow = new() { Orientation = Orientation.Horizontal, Spacing = 0 };
    private bool _nameDirty;
    private bool _busy;
    private bool _loaded;
    private CancellationTokenSource? _cts;
    private Button? _createButton;
    private Button? _cancelButton;

    public Result? Outcome { get; private set; }

    private static readonly (string Key, string Title, string Note)[] Loaders =
    {
        ("vanilla", "原版", "官方客户端，不含任何加载器"),
        ("fabric", "Fabric", "轻量、更新快，主流模组平台"),
        ("quilt", "Quilt", "Fabric 的衍生分支"),
        ("forge", "Forge", "老牌加载器，整合包多"),
        ("neoforge", "NeoForge", "1.20.1+ 的 Forge 分支"),
        ("optifine", "OptiFine", "光影与优化（不含模组）"),
    };

    public CreateInstanceDialog(AppServices app) : base("新建实例", "选择游戏版本与加载器，安装器会自动下载并校验全部游戏文件。", 560)
    {
        _app = app;

        for (var i = 0; i < Loaders.Length; i++)
        {
            var (key, title, note) = Loaders[i];
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (key is "fabric" or "quilt" or "forge" or "neoforge")
                chipContent.Children.Add(Ui.AssetIcon($"icons/{key}.png", 16));
            chipContent.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var chip = new Button
            {
                Content = chipContent,
                Padding = new Thickness(11, 6),
                Margin = new Thickness(0, 0, 6, 6),
                Classes = { key == "vanilla" ? "primary" : "ghost" },
                Tag = key,
            };
            ToolTip.SetTip(chip, note);
            chip.Click += (_, _) => SelectLoader(key);
            _loaderChips.Children.Add(chip);
        }

        BuildKindRow();
        Body.Children.Add(Field("版本类型", _kindRow,
            "正式版用草方块、快照版用命令方块、愚人节版用金块、远古版用早期圆石作为标识。"));
        Body.Children.Add(Field("游戏版本", new StackPanel { Spacing = 6, Children = { _search, _versionBox, _hint } },
            "列表来自 Mojang 官方版本清单，按发布时间倒序。"));
        Body.Children.Add(Field("加载器", _loaderChips));
        _loaderVersionField = Field("加载器版本", _loaderVersionBox, "留空使用最新稳定版。");
        _loaderVersionField.IsVisible = false;
        Body.Children.Add(_loaderVersionField);
        Body.Children.Add(SectionTitle("实例"));
        Body.Children.Add(Field("实例名", _nameBox));
        Body.Children.Add(Field("游戏目录", new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                _dirBox,
                BuildBrowseButton(),
            },
        }));

        _progressPanel.Children.Add(new TextBlock { Text = "安装日志", FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") });
        _progressPanel.Children.Add(_bar);
        _progressPanel.Children.Add(_log);
        Body.Children.Add(_progressPanel);

        _cancelButton = AddFooter("取消", () =>
        {
            _cts?.Cancel();
            Close();
            return Task.CompletedTask;
        });
        _createButton = AddFooter("创建并安装", CreateAsync, primary: true);

        _search.TextChanged += (_, _) => ApplyFilter(_search.Text);
        _versionBox.SelectionChanged += (_, _) => OnVersionChanged();
        _nameBox.TextChanged += (_, _) => { if (!_busy) _nameDirty = true; };

        foreach (var dir in app.Settings.GameDirs) _dirBox.Items.Add(dir);
        if (_dirBox.ItemCount > 0) _dirBox.SelectedIndex = 0;

        Opened += async (_, _) => await LoadVersionsAsync();
    }

    private void BuildKindRow()
    {
        foreach (VersionKind kind in Enum.GetValues<VersionKind>())
        {
            var k = kind;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(new Views.Controls.BlockIcon
            {
                Kind = Views.Controls.VersionIcons.ForDownloadKind(k),
                IconSize = 22,
                VerticalAlignment = VerticalAlignment.Center,
            });
            content.Children.Add(new TextBlock
            {
                Text = VersionClassifier.Label(k),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var btn = new Button
            {
                Content = content,
                Padding = new Thickness(10, 6),
                Margin = new Thickness(0, 0, 6, 0),
                Classes = { k == _kind ? "primary" : "ghost" },
                Tag = k,
            };
            btn.Click += (_, _) =>
            {
                _kind = k;
                UpdateKindRow();
                ApplyFilter(_search.Text);
                var n = VersionClassifier.Where(_versions, k).Count();
                SetStatus($"{VersionClassifier.Label(k)}：{n} 个版本");
            };
            _kindRow.Children.Add(btn);
        }
    }

    private void UpdateKindRow()
    {
        foreach (var b in _kindRow.Children.OfType<Button>())
        {
            if (b.Tag is not VersionKind k) continue;
            b.Classes.Set("primary", k == _kind);
            b.Classes.Set("ghost", k != _kind);
        }
    }

    private Control BuildBrowseButton()
    {
        var browse = new Button
        {
            Content = new TextBlock { Text = "浏览…", FontSize = 12 },
            Classes = { "ghost" },
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(12, 7),
        };
        browse.Click += async (_, _) =>
        {
            var dir = await FilePicker.PickFolderAsync(this, "选择 .minecraft 目录");
            if (dir is null) return;
            if (!_dirBox.Items.Contains(dir)) _dirBox.Items.Add(dir);
            _dirBox.SelectedItem = dir;
        };
        Grid.SetColumn(browse, 1);
        return browse;
    }

    private async Task LoadVersionsAsync()
    {
        if (_loaded) return;
        _loaded = true;
        SetStatus("读取版本清单…");
        try
        {
            var manifest = await _app.Game.LoadManifestAsync(false);
            _versions.Clear();
            _versions.AddRange(manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>());
            ApplyFilter("");
            var latest = manifest.Latest?.Release;
            if (!string.IsNullOrEmpty(PresetVersion) && _versions.Any(v => v.Id == PresetVersion))
            {
                // 从「游戏下载」页指定的版本优先，而且要把分类切到它所在的那一类，
                // 否则下拉框里根本没有这一项
                _kind = VersionClassifier.Of(_versions.First(v => v.Id == PresetVersion));
                UpdateKindRow();
                ApplyFilter("");
                _versionBox.SelectedItem = PresetVersion;
            }
            else if (latest is not null && _versions.Any(v => v.Id == latest))
                _versionBox.SelectedItem = latest;
            else if (_versionBox.ItemCount > 0)
                _versionBox.SelectedIndex = 0;
            SetStatus($"共 {_versions.Count} 个版本");
        }
        catch (Exception ex)
        {
            SetStatus("版本清单读取失败：" + ex.Message);
            _hint.Text = "无法连接 Mojang 版本清单。可以关闭代理后重试，或在「设置 → 下载」切换下载源。";
        }
    }

    private void ApplyFilter(string? keyword)
    {
        var list = VersionClassifier.Where(_versions, _kind).AsEnumerable();
        if (!string.IsNullOrWhiteSpace(keyword))
            list = list.Where(v => v.Id.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase));
        var items = list.Take(220).Select(v => v.Id).ToList();
        _versionBox.ItemsSource = items;
        if (items.Count > 0) _versionBox.SelectedIndex = 0;
    }

    private void OnVersionChanged()
    {
        if (_versionBox.SelectedItem is not string id) return;
        var entry = _versions.FirstOrDefault(v => v.Id == id);
        if (entry is not null)
        {
            _hint.Text = $"{entry.TypeName} · 发布于 {entry.ReleaseTime?.ToLocalTime():yyyy-MM-dd}";
            if (!string.IsNullOrEmpty(entry.Sha1))
                _hint.Text += " · 已校验版本信息签名";
        }
        if (!_nameDirty) _nameBox.Text = DefaultName(id);
        _ = LoadLoaderVersionsAsync(id);
    }

    private string DefaultName(string mcVersion) => _loader switch
    {
        "fabric" => $"{mcVersion}-fabric",
        "quilt" => $"{mcVersion}-quilt",
        "forge" => $"{mcVersion}-forge",
        "neoforge" => $"{mcVersion}-neoforge",
        "optifine" => $"{mcVersion}-optifine",
        _ => mcVersion
    };

    private void SelectLoader(string key)
    {
        _loader = key;
        foreach (var chip in _loaderChips.Children.OfType<Button>())
        {
            var selected = (string?)chip.Tag == key;
            chip.Classes.Clear();
            chip.Classes.Add(selected ? "primary" : "ghost");
            if (chip.Content is TextBlock tb)
            {
                tb.Foreground = selected ? Brushes.White : Ui.Res("TextPrimaryBrush");
                tb.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }
        _loaderVersionField.IsVisible = key is "fabric" or "quilt" or "forge" or "neoforge";
        if (!_nameDirty && _versionBox.SelectedItem is string id) _nameBox.Text = DefaultName(id);
        if (_versionBox.SelectedItem is string mc) _ = LoadLoaderVersionsAsync(mc);
    }

    private async Task LoadLoaderVersionsAsync(string mcVersion)
    {
        _loaderVersionBox.ItemsSource = new List<string> { "最新" };
        _loaderVersionBox.SelectedIndex = 0;

        // Fabric / Quilt 的加载器版本可以直接从官方 meta 接口列出来；
        // 列不出来时保持「最新」，安装阶段会重新拉一次，失败也会给出明确原因。
        try
        {
            var versions = _loader switch
            {
                "fabric" => await _app.Installer.GetFabricLoaderVersionsAsync(mcVersion),
                "quilt" => await _app.Installer.GetQuiltLoaderVersionsAsync(),
                _ => new List<string>(),
            };
            if (versions.Count > 0)
            {
                var items = new List<string> { "最新" };
                items.AddRange(versions.Take(40));
                _loaderVersionBox.ItemsSource = items;
                _loaderVersionBox.SelectedIndex = 0;
            }
            else if (_loader is "fabric" or "quilt")
            {
                // 元数据里没有这个游戏版本 → 加载器不支持，提前说清楚，别让用户等到安装失败
                SetStatus($"{_loader} 目前不提供 {mcVersion} 的加载器，换一个游戏版本试试。");
            }
        }
        catch { /* 离线时保持「最新」，安装阶段会再次拉取 */ }
    }

    private async Task CreateAsync()
    {
        if (_busy) return;
        var mc = _versionBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(mc))
        {
            SetStatus("请选择一个游戏版本");
            return;
        }
        var gameDir = _dirBox.SelectedItem as string ?? _app.Settings.GameDirs.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            SetStatus("请先选择游戏目录");
            return;
        }
        var name = (_nameBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus("实例名不能为空");
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            SetStatus("实例名包含非法字符");
            return;
        }
        if (Directory.Exists(Path.Combine(gameDir, "versions", name)))
        {
            SetStatus($"实例「{name}」已存在");
            return;
        }

        _busy = true;
        _cts?.Cancel();
        _cts?.Dispose();          // 上一次安装（失败后重试）的源要一起释放
        _cts = new CancellationTokenSource();
        _log.Text = "";
        _progressPanel.IsVisible = true;
        _bar.IsVisible = true;
        _hint.Text = "正在安装，请勿关闭窗口。下载任务会同时出现在「下载」页。";
        if (_createButton is not null) _createButton.IsEnabled = false;
        if (_cancelButton is not null)
        {
            _cancelButton.Content = new TextBlock { Text = "中止安装", FontSize = 12.5, Foreground = Ui.Res("DangerBrush") };
        }

        void Append(string line) => Dispatcher.UIThread.Post(() =>
        {
            _log.Text = string.IsNullOrEmpty(_log.Text) ? line : _log.Text + Environment.NewLine + line;
            _log.CaretIndex = _log.Text?.Length ?? 0;
        });

        try
        {
            var loaderVersion = _loaderVersionField.IsVisible ? _loaderVersionBox.SelectedItem as string : null;
            if (loaderVersion == "最新") loaderVersion = "latest";
            var request = new VersionInstaller.InstallRequest
            {
                GameDir = gameDir,
                McVersion = mc,
                Type = _loader,
                LoaderVersion = loaderVersion,
                CustomName = name,
            };

            var installedId = await Task.Run(() => _app.Installer.InstallAsync(request, Append, _cts.Token), _cts.Token);
            Append("安装完成，正在登记实例…");

            if (!string.Equals(installedId, name, StringComparison.OrdinalIgnoreCase)
                && !Directory.Exists(Path.Combine(gameDir, "versions", name)))
            {
                await _app.Instances.CreateAsync(gameDir, name, installedId, name, _cts.Token);
            }
            await _app.Instances.EnsureLayoutAsync(gameDir, name, installedId, name, _cts.Token);

            await _app.Instances.ScanAsync(_cts.Token);
            var instance = _app.Instances.Find(gameDir, name) ?? _app.Instances.Find(gameDir, installedId);
            if (instance is not null)
            {
                instance.DisplayName = name;
                _app.Game.SaveInstanceMetadata(instance);
                _app.Settings.SelectedInstance = instance.Name;
                _app.Settings.Save();
            }

            Append("实例已就绪，可以启动。");
            Outcome = new Result { InstanceName = instance?.Name ?? name, InstalledId = installedId, GameDir = gameDir };
            await Task.Delay(400);
            Close(Outcome);
        }
        catch (OperationCanceledException)
        {
            Append("已中止安装。");
            SetStatus("已中止");
            _busy = false;
            if (_createButton is not null) _createButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Append("安装失败：" + ex.Message);
            SetStatus("安装失败：" + ex.Message);
            Log.Error("Install", ex.ToString());
            _busy = false;
            _bar.IsVisible = false;
            if (_createButton is not null) _createButton.IsEnabled = true;
        }
    }
}
