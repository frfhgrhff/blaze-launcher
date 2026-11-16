using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 资源下载：模组 / 整合包 / 资源包 / 光影 / 地图 / 投影。
///
/// 数据来源按资源类型分流：Modrinth 的库更大、分页更稳，四类常规资源都走它；
/// 地图和投影只有 CurseForge 有，走社区镜像（不需要用户填 Key）。
/// 列表是"滚到底自动接着加载"，一次 30 条，理论上能一直翻到接口给不出数据为止。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "CancellationTokenSource 在每次重建/导航时取消并释放；页面本身由导航生命周期管理。")]
public sealed class DownloadPage : PageBase
{
    private const int PageSize = 30;

    private sealed record KindDef(string Key, string Title, string Icon, bool CurseForge);

    private static readonly KindDef[] Kinds =
    {
        new("mod", "模组", Ico.Puzzle, false),
        new("modpack", "整合包", Ico.Package, false),
        new("resourcepack", "资源包", Ico.Image, false),
        new("shader", "光影", Ico.Sparkle, false),
        new("world", "地图", Ico.Map, true),
        new("schematic", "投影", Ico.Projector, true),
    };

    private sealed record Entry(
        string Source, string Id, string Slug, string Title, string Author,
        string Description, string? IconUrl, long Downloads, string Kind);

    private readonly StackPanel _kindRow = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBox _search = new() { Watermark = "搜索，例如 sodium、create、冒险地图…", MinHeight = 34 };
    private readonly StackPanel _list = new() { Spacing = 6 };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _cartButton;
    private readonly ScrollViewer _scroll;
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, Height = 3, IsVisible = false };

    private KindDef _kind = Kinds[0];
    private string _sort = "downloads";
    private int _offset;
    private bool _loading;
    private bool _hasMore = true;
    private bool _favoritesOnly;
    private CancellationTokenSource? _cts;

    private static readonly HttpClient ImgHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Dictionary<string, Bitmap?> IconCache = new();
    private static readonly SemaphoreSlim IconGate = new(6);
    private static readonly string IconDir = Path.Combine(Core.Paths.CacheDir, "icons");

    public DownloadPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = "资源下载", FontSize = 20, FontWeight = FontWeight.Bold });
        titles.Children.Add(new TextBlock
        {
            Text = "模组、整合包、资源包、光影走 Modrinth；地图与投影走 CurseForge 镜像，都不需要自己配 Key。",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titles);

        _cartButton = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(13, 7),
            VerticalAlignment = VerticalAlignment.Center,
            Content = CartContent(),
        };
        _cartButton.Click += (_, _) => ShowCart();
        Grid.SetColumn(_cartButton, 1);
        header.Children.Add(_cartButton);

        // 搜索 + 排序
        var sortBox = new ComboBox
        {
            MinHeight = 34,
            Width = 128,
            Margin = new Thickness(8, 0, 0, 0),
            ItemsSource = new[] { "按下载量", "按相关度", "最近更新" },
            SelectedIndex = 0,
        };
        sortBox.SelectionChanged += (_, _) =>
        {
            _sort = sortBox.SelectedIndex switch { 1 => "relevance", 2 => "updated", _ => "downloads" };
            _ = ReloadAsync();
        };

        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        searchRow.Children.Add(_search);
        Grid.SetColumn(sortBox, 1);
        searchRow.Children.Add(sortBox);

        BuildKindRow();

        var toolbar = new StackPanel { Spacing = 9, Margin = new Thickness(0, 12, 0, 10) };
        toolbar.Children.Add(searchRow);
        toolbar.Children.Add(_kindRow);

        _scroll = new ScrollViewer
        {
            Content = _list,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _scroll.ScrollChanged += (_, _) =>
        {
            // 离底 800 像素就预加载下一页，滚动手感不会断
            if (_scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 800)
                _ = LoadMoreAsync();
        };

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        footer.Children.Add(_status);
        var more = new Button { Content = "加载更多", Classes = { "sm" }, Padding = new Thickness(12, 5) };
        more.Click += async (_, _) => await LoadMoreAsync();
        Grid.SetColumn(more, 1);
        footer.Children.Add(more);

        var root = new DockPanel { Margin = new Thickness(22, 8, 22, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        DockPanel.SetDock(_busy, Dock.Top);
        root.Children.Add(_busy);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(_scroll);
        Content = root;

        _search.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) await ReloadAsync();
        };
        _search.TextChanged += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_search.Text)) await ReloadAsync();
        };

        App.Cart.Changed += OnCartChanged;
    }

    private void OnCartChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        _cartButton.Content = CartContent();
    });

    private Control CartContent()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        panel.Children.Add(Ui.Icon(Ico.Cart, 15, "TextSecondaryBrush"));
        panel.Children.Add(new TextBlock
        {
            Text = App.Cart.Count == 0 ? "购物车" : $"购物车 {App.Cart.Count}",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private void BuildKindRow()
    {
        _kindRow.Children.Clear();
        foreach (var kind in Kinds)
        {
            var k = kind;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(Ui.Icon(k.Icon, 14, !_favoritesOnly && k == _kind ? "AccentBrush" : "TextSecondaryBrush"));
            content.Children.Add(new TextBlock
            {
                Text = k.Title,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = !_favoritesOnly && k == _kind ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush"),
                FontWeight = !_favoritesOnly && k == _kind ? FontWeight.SemiBold : FontWeight.Normal,
            });

            var btn = new Button
            {
                Content = content,
                Padding = new Thickness(11, 6),
                Margin = new Thickness(0, 0, 4, 0),
                CornerRadius = new CornerRadius(10),
                Background = !_favoritesOnly && k == _kind ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Tag = k.Key,
            };
            btn.Click += async (_, _) =>
            {
                _kind = k;
                _favoritesOnly = false;
                BuildKindRow();
                await ReloadAsync();
            };
            _kindRow.Children.Add(btn);
        }

        // 收藏夹：本地筛选，不发网络请求
        var favContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        favContent.Children.Add(Ui.Icon(Ico.StarLine, 14, _favoritesOnly ? "AccentBrush" : "TextSecondaryBrush"));
        favContent.Children.Add(new TextBlock
        {
            Text = App.Favorites.Count == 0 ? "收藏夹" : $"收藏夹 {App.Favorites.Count}",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _favoritesOnly ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush"),
            FontWeight = _favoritesOnly ? FontWeight.SemiBold : FontWeight.Normal,
        });
        var favBtn = new Button
        {
            Content = favContent,
            Padding = new Thickness(11, 6),
            Margin = new Thickness(10, 0, 0, 0),
            CornerRadius = new CornerRadius(10),
            Background = _favoritesOnly ? Ui.Res("AccentBrushSoft") : Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        favBtn.Click += async (_, _) =>
        {
            _favoritesOnly = true;
            BuildKindRow();
            await ReloadAsync();
        };
        _kindRow.Children.Add(favBtn);
    }

    public override async Task LoadAsync()
    {
        if (_list.Children.Count == 0) await ReloadAsync();
    }

    public override void OnNavigatedAway()
    {
        _cts?.Cancel();
    }

    private async Task ReloadAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();          // 旧源不释放，挂在它上面的续期注册会一直留着
        _cts = new CancellationTokenSource();

        _offset = 0;
        _hasMore = true;
        _list.Children.Clear();

        if (_favoritesOnly)
        {
            RenderFavorites();
            return;
        }

        _status.Text = "正在加载…";
        await LoadMoreAsync();
    }

    private void RenderFavorites()
    {
        var keyword = (_search.Text ?? "").Trim();
        var items = App.Favorites.Items
            .Where(i => keyword.Length == 0 || i.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _list.Children.Clear();
        if (items.Count == 0)
        {
            _list.Children.Add(Ui.EmptyState(Ico.StarLine, "收藏夹是空的",
                "在资源列表里点星标就能收藏，换电脑时收藏夹会跟着数据目录走。"));
            _status.Text = "共 0 个收藏";
            return;
        }
        foreach (var item in items)
        {
            var entry = new Entry(item.Source, item.Id, item.Slug, item.Title, "已收藏",
                KindLabel(item.Kind), item.IconUrl, item.Downloads, item.Kind);
            _list.Children.Add(EntryRow(entry));
        }
        _status.Text = $"共 {items.Count} 个收藏 · 点星标可取消收藏";
    }

    private static string KindLabel(string kind) => kind switch
    {
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "world" => "地图",
        "schematic" => "投影",
        _ => "模组",
    };

    private async Task LoadMoreAsync()
    {
        if (_favoritesOnly) return;
        if (_loading || !_hasMore) return;
        _loading = true;
        _busy.IsVisible = true;

        var ct = _cts?.Token ?? CancellationToken.None;
        var keyword = (_search.Text ?? "").Trim();
        var firstPage = _offset == 0;
        var skeleton = false;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        // 首屏先把骨架铺上：网络往返再慢，界面也是「立刻有反应」
        if (firstPage)
        {
            _list.Children.Clear();
            for (var i = 0; i < 6; i++) _list.Children.Add(SkeletonRow());
            skeleton = true;
            _status.Text = _kind.CurseForge
                ? "正在连 CurseForge 镜像（首次约 10~20 秒，之后有缓存）…"
                : "正在连接 Modrinth…";
        }

        try
        {
            var entries = await FetchAsync(keyword, _offset, PageSize, ct);
            Core.Log.Debug("Download", $"{_kind.Key} 取到 {entries.Count} 条，用时 {watch.ElapsedMilliseconds} ms");
            if (skeleton)
            {
                _list.Children.Clear();
                skeleton = false;
            }

            if (entries.Count == 0)
            {
                _hasMore = false;
                if (_offset == 0) _list.Children.Add(EmptyHint(keyword));
            }
            else
            {
                foreach (var e in entries) _list.Children.Add(EntryRow(e));
                _offset += entries.Count;
                if (entries.Count < PageSize) _hasMore = false;
            }

            watch.Stop();
            _status.Text = _offset == 0
                ? "没有结果"
                : $"已加载 {_offset} 个 · 本页 {watch.ElapsedMilliseconds} ms" + (_hasMore ? "，继续下滑加载更多" : "，已经到底了");

            // CurseForge 镜像拼一页要十几秒，趁用户还在看第一页，后台把第二页先取回来存缓存，
            // 这样往下滑就是秒出。
            if (firstPage && _hasMore && _kind.CurseForge)
            {
                var nextOffset = _offset;
                var nextKeyword = keyword;
                _ = Task.Run(async () =>
                {
                    try { await FetchAsync(nextKeyword, nextOffset, PageSize, CancellationToken.None); }
                    catch { }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (skeleton) { _list.Children.Clear(); skeleton = false; }
            _status.Text = "加载失败：" + ex.Message;
            _hasMore = false;
        }
        finally
        {
            if (skeleton) _list.Children.Clear();
            _loading = false;
            _busy.IsVisible = false;
        }
    }

    /// <summary>骨架行：一个方块图标位 + 两行文字条，用于等待接口返回时占位。</summary>
    private static Control SkeletonRow()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Height = 62,
            Margin = new Thickness(0, 1, 0, 1),
            Opacity = 0.75,
        };

        var box = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("PanelBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(box);

        var lines = new StackPanel { Spacing = 7, Margin = new Thickness(11, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new Border
        {
            Height = 11,
            Width = 210,
            CornerRadius = new CornerRadius(4),
            Background = Ui.Res("PanelBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        lines.Children.Add(new Border
        {
            Height = 9,
            Width = 340,
            CornerRadius = new CornerRadius(4),
            Background = Ui.Res("PanelBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Opacity = 0.6,
        });
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);

        return grid;
    }

    private async Task<List<Entry>> FetchAsync(string keyword, int offset, int limit, CancellationToken ct)
    {
        var gameVersion = TargetInstance?.VersionId;

        if (!_kind.CurseForge)
        {
            var hits = await App.Modrinth.SearchAsync(keyword, _kind.Key, null, null, limit, offset, _sort, ct);
            return hits.Select(h => new Entry("modrinth", h.Id, h.Slug, h.Title, h.Author,
                h.Description, h.IconUrl, h.Downloads, _kind.Key)).ToList();
        }

        var cfHits = await App.CurseForge.SearchAsync(keyword, _kind.Key, null, limit, offset, _sort, null, ct);
        return cfHits.Select(h => new Entry("curseforge", h.Id.ToString(), "", h.Title, h.Author,
            h.Description, h.IconUrl, h.Downloads, _kind.Key)).ToList();
    }

    private static Control EmptyHint(string keyword) => new TextBlock
    {
        Text = string.IsNullOrEmpty(keyword)
            ? "这一栏暂时没取到数据，可能是网络问题，稍后再试一次。"
            : $"没找到和「{keyword}」相关的内容。",
        FontSize = 12.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 30, 4, 4),
    };

    private Control EntryRow(Entry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        var icon = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(11),
            Background = Ui.Res("PanelBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        grid.Children.Add(icon);
        _ = LoadIconAsync(e.IconUrl, icon);

        var texts = new StackPanel { Spacing = 3, Margin = new Thickness(11, 0, 8, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        titleRow.Children.Add(new TextBlock
        {
            Text = e.Title,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 360,
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = e.Source == "modrinth" ? "Modrinth" : "CurseForge",
            FontSize = 9.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        });
        texts.Children.Add(titleRow);
        texts.Children.Add(new TextBlock
        {
            Text = e.Description,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
        });
        texts.Children.Add(new TextBlock
        {
            Text = $"{e.Author} · {FormatCount(e.Downloads)} 次下载",
            FontSize = 10.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var item = ToCartItem(e);

        var star = new Button { Classes = { "sm" }, Padding = new Thickness(8, 5) };
        void SyncStar()
        {
            star.Content = Ui.Icon(Ico.StarLine, 15,
                App.Favorites.Contains(item) ? "AccentBrush" : "TextSecondaryBrush");
            ToolTip.SetTip(star, App.Favorites.Contains(item) ? "取消收藏" : "收藏");
        }
        SyncStar();
        star.Click += (_, _) =>
        {
            var added = App.Favorites.Toggle(item);
            Toast.Show(this, added ? $"已收藏：{e.Title}" : $"已取消收藏：{e.Title}", ToastKind.Info);
            if (_favoritesOnly)
            {
                BuildKindRow();
                RenderFavorites();
                return;
            }
            BuildKindRow();
            SyncStar();
        };
        actions.Children.Add(star);

        var cart = new Button { Classes = { "sm" }, Padding = new Thickness(9, 5) };
        cart.Content = App.Cart.Contains(item) ? "已加入" : "加入购物车";
        cart.Click += (_, _) =>
        {
            var added = App.Cart.Toggle(item);
            cart.Content = App.Cart.Contains(item) ? "已加入" : "加入购物车";
            Toast.Show(this, added ? $"已加入购物车：{e.Title}" : "已从购物车移除", ToastKind.Info);
        };
        actions.Children.Add(cart);

        var install = new Button { Classes = { "primary" }, Padding = new Thickness(11, 5), Content = "安装" };
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            install.Content = "安装中";
            try { await InstallOneAsync(e); }
            finally { install.IsEnabled = true; install.Content = "安装"; }
        };
        actions.Children.Add(install);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10),
            Child = grid,
        };
    }

    private static CartItem ToCartItem(Entry e) => new()
    {
        Source = e.Source,
        Id = e.Id,
        Slug = e.Slug,
        Title = e.Title,
        IconUrl = e.IconUrl,
        Kind = e.Kind,
        Downloads = e.Downloads,
    };

    private async Task LoadIconAsync(string? url, Border host)
    {
        var bmp = await GetIconAsync(url);
        if (bmp is null) return;
        var img = new Image { Source = bmp, Width = 46, Height = 46, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
        host.Child = img;
    }

    private static async Task<Bitmap?> GetIconAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        lock (IconCache) if (IconCache.TryGetValue(url!, out var cached)) return cached;

        // 图标缓存落盘：同一个模组第二次进页面就不用再等网络
        string file = "";
        try
        {
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url!))).ToLowerInvariant();
            file = Path.Combine(IconDir, key + ".img");
            if (File.Exists(file))
            {
                using var fs = File.OpenRead(file);
                var local = new Bitmap(fs);
                lock (IconCache) IconCache[url!] = local;
                return local;
            }
        }
        catch { }

        // 一次只放 6 个请求，避免首屏几十个图标互相抢带宽把列表拖死
        await IconGate.WaitAsync();
        try
        {
            lock (IconCache) if (IconCache.TryGetValue(url!, out var again)) return again;
            var bytes = await ImgHttp.GetByteArrayAsync(url);
            using var ms = new MemoryStream(bytes);
            var bmp = new Bitmap(ms);
            lock (IconCache) IconCache[url!] = bmp;
            if (file.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(IconDir);
                    File.WriteAllBytes(file, bytes);
                }
                catch { }
            }
            return bmp;
        }
        catch
        {
            lock (IconCache) IconCache[url!] = null;
            return null;
        }
        finally { IconGate.Release(); }
    }

    private McInstance? TargetInstance
    {
        get
        {
            var all = App.Instances.Instances;
            return all.FirstOrDefault(i => i.Name == App.Settings.SelectedInstance) ?? all.FirstOrDefault();
        }
    }

    private async Task<bool> InstallOneAsync(Entry e)
    {
        var instance = TargetInstance;
        if (instance is null)
        {
            Toast.Show(this, "先装一个游戏版本，资源才有地方放", ToastKind.Warning, 5000);
            return false;
        }

        try
        {
            if (e.Source == "modrinth")
            {
                var hit = new ModrinthService.Hit
                {
                    Id = e.Id,
                    Slug = e.Slug,
                    Title = e.Title,
                    Description = e.Description,
                    IconUrl = e.IconUrl,
                    Author = e.Author,
                    Downloads = e.Downloads,
                    ProjectType = e.Kind,
                };
                var loader = instance.Loaders.FirstOrDefault();
                var ok = await App.Modrinth.InstallAsync(App, hit, instance, loader, instance.VersionId);
                Toast.Show(this, ok ? $"已安装 {e.Title}" : $"{e.Title} 没有适配 {instance.VersionId} 的版本",
                    ok ? ToastKind.Success : ToastKind.Warning, 5000);
                return ok;
            }

            var cfHit = new CurseForgeService.Hit
            {
                Id = int.Parse(e.Id),
                Title = e.Title,
                Description = e.Description,
                IconUrl = e.IconUrl,
                Author = e.Author,
                Downloads = e.Downloads,
                ProjectType = e.Kind,
            };
            var (okCf, message) = await App.CurseForge.InstallAsync(App, cfHit, instance, instance.VersionId);
            Toast.Show(this, okCf ? $"已安装 {e.Title}" : message, okCf ? ToastKind.Success : ToastKind.Warning, 6000);
            return okCf;
        }
        catch (Exception ex)
        {
            Toast.Show(this, "安装失败：" + ex.Message, ToastKind.Error, 6000);
            return false;
        }
    }

    // ------------------------------------------------------------ 购物车

    private void ShowCart()
    {
        var window = CartDialog.Create(App,
            TargetInstance?.DisplayName ?? TargetInstance?.Name ?? "未选择实例",
            async item => await InstallOneAsync(new Entry(item.Source, item.Id, item.Slug, item.Title, "", "",
                item.IconUrl, item.Downloads, item.Kind)));
        _ = window.ShowDialog(Shell);
    }

    private static string FormatCount(long n) => n switch
    {
        <= 0 => "0",
        < 1000 => n.ToString(),
        < 1_000_000 => $"{n / 1000.0:0.#}k",
        _ => $"{n / 1_000_000.0:0.#}M",
    };
}
