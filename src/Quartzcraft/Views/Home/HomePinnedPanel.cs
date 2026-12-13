using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Home;

/// <summary>
/// 首页的「固定项」区块：固定的世界 / 固定的服务器 / 固定的实例。
///
/// 首页应该只放「最可能想立刻点开的东西」，而不是把所有功能摊一遍。
/// 三个区块共用同一套磁贴样式，只是数据源不同：
///   · 固定世界   —— 当前实例的存档（按最近游玩排序）
///   · 固定服务器 —— 服务器列表（本地开的服）
///   · 固定实例   —— 实例库里最常用的实例
///
/// 没有数据时给一句轻提示，不占大块空白。
/// </summary>
public sealed class HomePinnedPanel : UserControl
{
    private readonly AppServices _app;
    private readonly MainWindow _shell;
    private readonly StackPanel _host = new() { Spacing = 14 };

    public HomePinnedPanel(AppServices app, MainWindow shell)
    {
        _app = app;
        _shell = shell;
        Content = _host;
        Refresh();
    }

    /// <summary>重新读取并重画（实例 / 世界 / 服务器变化后调用）。</summary>
    public void Refresh()
    {
        _host.Children.Clear();

        _host.Children.Add(BuildSection(
            "固定的世界", Ico.Globe, WorldTiles(),
            "还没找到存档。启动一次游戏后，你玩过的世界会出现在这里。"));

        _host.Children.Add(BuildSection(
            "固定的服务器", Ico.Server, ServerTiles(),
            "还没有创建本地服务器。到「服务器」页新建一个即可。"));

        _host.Children.Add(BuildSection(
            "固定的实例", Ico.Library, InstanceTiles(),
            "还没有实例。到「实例库」新建一个。"));

    }

    // ---------------------------------------------------------------- 数据

    private sealed record Tile(string Name, string Detail, Action OnClick);

    /// <summary>当前实例的存档，按最近游玩排序取前 4 个。</summary>
    private List<Tile> WorldTiles()
    {
        var result = new List<Tile>();
        try
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            if (instance is null) return result;

            foreach (var w in _app.Worlds.Scan(instance)
                         .Where(w => w.HasLevelDat)
                         .OrderByDescending(w => w.LastPlayed)
                         .Take(4))
            {
                var detail = string.Join(" · ", new[]
                {
                    w.Version ?? "",
                    w.GameMode ?? "",
                    Fmt.TimeAgo(w.LastPlayed) + "玩过",
                }.Where(s => !string.IsNullOrWhiteSpace(s)));

                var path = w.Path;
                result.Add(new Tile(w.Name, detail, () =>
                {
                    // 存档的具体管理在实例库里；这里直接打开文件夹最直观
                    try { global::Quartzcraft.App.OpenUrl(path); }
                    catch (Exception ex) { Log.Debug("Home", ex.Message); }
                }));
            }
        }
        catch (Exception ex) { Log.Debug("Home", "读取世界失败：" + ex.Message); }
        return result;
    }

    private List<Tile> ServerTiles()
    {
        var result = new List<Tile>();
        try
        {
            foreach (var s in _app.Servers.Store.Servers.Take(4))
            {
                var name = string.IsNullOrWhiteSpace(s.Instance)
                    ? Path.GetFileName(s.Dir.TrimEnd(Path.DirectorySeparatorChar))
                    : s.Instance;
                var detail = $"{s.McVersion} · 端口 {s.Port}";
                result.Add(new Tile(name, detail, () => _shell.Navigate(NavKey.Server)));
            }
        }
        catch (Exception ex) { Log.Debug("Home", "读取服务器失败：" + ex.Message); }
        return result;
    }

    private List<Tile> InstanceTiles()
    {
        var result = new List<Tile>();
        try
        {
            foreach (var i in _app.Instances.Instances
                         .OrderByDescending(x => _app.Stats.Get(x).LastLaunch ?? DateTime.MinValue)
                         .Take(4))
            {
                var detail = $"{i.VersionId} · {i.LoaderText}";
                var instance = i;
                result.Add(new Tile(i.DisplayName ?? i.Name, detail,
                    () => _shell.Navigate(NavKey.Instances, instance)));
            }
        }
        catch (Exception ex) { Log.Debug("Home", "读取实例失败：" + ex.Message); }
        return result;
    }

    // ---------------------------------------------------------------- 渲染



    private Control BuildSection(string title, string icon, List<Tile> items, string emptyHint)
    {
        var stack = new StackPanel { Spacing = 9 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        head.Children.Add(Ui.Icon(icon, 14, "AccentBrush"));
        head.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        if (items.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = emptyHint,
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
                Margin = new Thickness(0, 2, 0, 0),
            });
            return Ui.Card(stack, "14");
        }

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var t in items) wrap.Children.Add(TileView(t));
        stack.Children.Add(wrap);

        return Ui.Card(stack, "14");
    }

    private Control TileView(Tile t)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock
        {
            Text = t.Name,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 168,
        });
        stack.Children.Add(new TextBlock
        {
            Text = t.Detail,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 168,
        });

        var tile = new Border
        {
            Classes = { "card2", "hovercard" },
            Width = 186,
            Padding = new Thickness(11, 9),
            Margin = new Thickness(0, 0, 8, 8),
            Child = stack,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        tile.PointerPressed += (_, _) => t.OnClick();
        return tile;
    }
}
