using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 游戏下载：列 Mojang 官方版本清单，按正式版 / 快照 / 愚人节 / 远古分类，
/// 点「安装」直接进安装向导（加载器在那一步选，跟 PCL 的两段式一致）。
/// </summary>
public sealed class GameDownloadPage : PageBase
{
    private readonly StackPanel _list = new() { Spacing = 6 };
    private readonly TextBox _search = new()
    {
        Watermark = "搜索版本号，例如 1.21 / 24w14a",
        MinHeight = 36,
        Margin = new Thickness(0, 0, 0, 10),
    };
    private readonly StackPanel _kindRow = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") };

    private readonly List<VersionManifest.VersionManifestEntry> _versions = new();
    private VersionKind _kind = VersionKind.Release;
    private bool _loaded;

    public GameDownloadPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(22, 8, 22, 12) };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "游戏下载", FontSize = 20, FontWeight = FontWeight.Bold });
        title.Children.Add(new TextBlock
        {
            Text = "原版、快照、愚人节版都在这里；选好版本后再挑 Fabric / Quilt / Forge / NeoForge。",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        header.Children.Add(title);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Ui.Button("从其他目录导入…", async _ =>
        {
            var dialog = new Views.Dialogs.ImportGameDialog(App);
            await dialog.ShowDialog(Shell);
            if (dialog.Succeeded) await LoadAsync();
        }, icon: Ui.Icon(Ico.Folder, 14)));
        actions.Children.Add(Ui.Button("新建实例…", _btn => { _ = Shell.OpenInstallGameAsync(); }, accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush")));
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);

        // 加载器横幅：四种加载器的图标摆出来，让用户一眼知道都支持
        var loaders = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(22, 0, 22, 12) };
        foreach (var (key, name, desc) in new[]
                 {
                     ("fabric", "Fabric", "轻量、更新快"),
                     ("quilt", "Quilt", "Fabric 的衍生"),
                     ("forge", "Forge", "模组生态最全"),
                     ("neoforge", "NeoForge", "1.20.2 之后的新分支"),
                 })
        {
            var card = new Border
            {
                Classes = { "card2" },
                Padding = new Thickness(12, 10),
                CornerRadius = new CornerRadius(12),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 9,
                    Children =
                    {
                        Ui.AssetIcon($"icons/{key}.png", 26),
                        new StackPanel
                        {
                            Spacing = 1,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeight.SemiBold },
                                new TextBlock { Text = desc, FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush") },
                            },
                        },
                    },
                },
            };
            loaders.Children.Add(card);
        }

        foreach (VersionKind kind in Enum.GetValues<VersionKind>()) BuildKindChip(kind);

        var filters = new StackPanel { Spacing = 0, Margin = new Thickness(22, 0, 22, 0) };
        filters.Children.Add(_search);
        filters.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { _kindRow, _status },
        });
        _status.VerticalAlignment = VerticalAlignment.Center;

        var scroll = new ScrollViewer
        {
            Content = _list,
            Padding = new Thickness(22, 10, 22, 22),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        root.Children.Add(header);
        Grid.SetRow(loaders, 1);
        root.Children.Add(loaders);
        Grid.SetRow(filters, 2);
        root.Children.Add(filters);
        Grid.SetRow(scroll, 3);
        root.Children.Add(scroll);
        Content = root;

        _search.TextChanged += (_, _) => ApplyFilter(_search.Text);
    }

    private void BuildKindChip(VersionKind kind)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        content.Children.Add(Ui.AssetIcon(VersionClassifier.Icon(kind), 20));
        content.Children.Add(new TextBlock
        {
            Text = VersionClassifier.Label(kind),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(10, 6),
            Classes = { kind == _kind ? "primary" : "ghost" },
            Tag = kind,
        };
        btn.Click += (_, _) =>
        {
            _kind = kind;
            foreach (var b in _kindRow.Children.OfType<Button>())
            {
                var on = b.Tag is VersionKind k && k == kind;
                b.Classes.Set("primary", on);
                b.Classes.Set("ghost", !on);
            }
            ApplyFilter(_search.Text);
        };
        _kindRow.Children.Add(btn);
    }

    public override async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        _status.Text = "读取版本清单…";
        try
        {
            var manifest = await App.Game.LoadManifestAsync(false);
            _versions.Clear();
            _versions.AddRange(manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>());
            ApplyFilter("");
        }
        catch (Exception ex)
        {
            _status.Text = "版本清单读取失败：" + ex.Message;
            _list.Children.Add(Ui.EmptyState(Ico.Warn, "拿不到版本清单",
                "无法连接 Mojang。可以在「设置 → 下载」切换下载源后点右上角刷新。"));
        }
    }

    private void ApplyFilter(string? keyword)
    {
        var list = VersionClassifier.Where(_versions, _kind).AsEnumerable();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            list = list.Where(v => v.Id.Contains(k, StringComparison.OrdinalIgnoreCase));
        }
        var shown = list.Take(400).ToList();
        var total = VersionClassifier.Where(_versions, _kind).Count();

        _status.Text = $"{VersionClassifier.Label(_kind)} · 共 {total} 个，已显示 {shown.Count} 个";

        _list.Children.Clear();
        foreach (var v in shown) _list.Children.Add(BuildRow(v));
        if (shown.Count == 0)
            _list.Children.Add(Ui.EmptyState(Ico.Cube, "没有匹配的版本", "换个关键词，或者切到别的分类看看。"));
    }

    private Control BuildRow(VersionManifest.VersionManifestEntry v)
    {
        var kind = VersionClassifier.Of(v);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

        grid.Children.Add(Ui.AssetIcon(VersionClassifier.Icon(kind), 26));

        var info = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = v.Id, FontSize = 13, FontWeight = FontWeight.SemiBold });
        var sub = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (v.ReleaseTime is { } rt)
            sub.Children.Add(new TextBlock { Text = rt.ToLocalTime().ToString("yyyy-MM-dd"), FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush") });
        sub.Children.Add(new TextBlock { Text = VersionClassifier.Label(kind), FontSize = 10.5, Foreground = Ui.Res("TextMutedBrush") });
        info.Children.Add(sub);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var installed = App.Instances.Instances.Any(i =>
            string.Equals(i.VersionId ?? i.Name, v.Id, StringComparison.OrdinalIgnoreCase));
        var tag = Ui.Pill(installed ? "已安装" : "未安装", installed ? "AccentBrush" : "TextMutedBrush",
            installed ? "AccentBrushSofter" : "Panel2Brush");
        tag.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tag, 2);
        grid.Children.Add(tag);

        var install = new Button
        {
            Classes = { installed ? "ghost" : "primary" },
            Padding = new Thickness(14, 6),
            Margin = new Thickness(10, 0, 0, 0),
            Content = new TextBlock { Text = installed ? "再装一个" : "安装", FontSize = 12.5 },
        };
        if (!installed) install.Foreground = Brushes.White;
        install.Click += (_, _) => _ = Shell.OpenInstallGameAsync(v.Id);
        Grid.SetColumn(install, 3);
        grid.Children.Add(install);

        return new Border
        {
            Classes = { "card2" },
            Padding = new Thickness(12, 10),
            Child = grid,
        };
    }
}
