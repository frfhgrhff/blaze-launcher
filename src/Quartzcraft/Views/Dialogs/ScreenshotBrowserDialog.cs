using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Chrome;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 截图中心浏览器：按「实例 → 世界」两级分组查看游戏截图，
/// 支持按实例 / 世界筛选、放大查看、打开文件夹、删除（回收站）。
/// </summary>
public sealed class ScreenshotBrowserDialog : Window
{
    private readonly AppServices _app;
    private readonly McInstance? _fixedInstance;

    private readonly ComboBox _instanceBox = new() { MinWidth = 210, MinHeight = 32, FontSize = 12.5 };
    private readonly ComboBox _worldBox = new() { MinWidth = 190, MinHeight = 32, FontSize = 12.5 };
    private readonly TextBlock _countText = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _groupsHost = new() { Spacing = 14 };

    private List<ScreenshotService.Shot> _shots = new();
    private List<McInstance> _instances = new();

    public ScreenshotBrowserDialog(AppServices app, McInstance? filterInstance)
    {
        _app = app;
        _fixedInstance = filterInstance;

        Title = filterInstance is null ? "截图中心" : $"截图 · {filterInstance.DisplayName ?? filterInstance.Name}";
        Width = 920;
        Height = 660;
        MinWidth = 720;
        MinHeight = 480;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Ui.Res("AppBrush");
        WindowFx.MakeCard(this, 15, resizable: true, shadow: 16);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleStack = new StackPanel { Spacing = 3 };
        titleStack.Children.Add(new TextBlock
        {
            Text = filterInstance is null ? "截图中心" : "实例截图",
            FontSize = 17,
            FontWeight = FontWeight.Bold,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "游戏内 F2 拍摄的截图都会出现在这里，按实例与存档归档（世界归属按游玩时间推断）。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titleStack);
        var closeBtn = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Close, 15), VerticalAlignment = VerticalAlignment.Top };
        closeBtn.Click += (_, _) => Close();
        header.Children.Add(closeBtn);

        // 筛选行
        var filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (filterInstance is null)
        {
            _instanceBox.SelectedIndex = 0;
            _instanceBox.SelectionChanged += (_, _) => { FillWorlds(); Rebuild(); };
            filterRow.Children.Add(_instanceBox);
        }
        _worldBox.SelectedIndex = 0;
        _worldBox.SelectionChanged += (_, _) => Rebuild();
        filterRow.Children.Add(_worldBox);
        var refresh = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Refresh, 15) };
        ToolTip.SetTip(refresh, "重新扫描");
        refresh.Click += (_, _) => _ = ReloadAsync();
        filterRow.Children.Add(refresh);
        var spacer = new Border { Width = 8 };
        filterRow.Children.Add(spacer);
        filterRow.Children.Add(_countText);

        var scroll = new ScrollViewer
        {
            Content = _groupsHost,
            Padding = new Thickness(0, 4, 4, 4),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        var hint = Ui.Text("点击截图放大查看，支持 ← → 切换", 11, "TextMutedBrush");
        footer.Children.Add(hint);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Grid.SetColumn(actions, 2);
        actions.Children.Add(Ui.Button("打开截图文件夹", _ => OpenFolder(), icon: Ui.Icon(Ico.Folder, 14)));
        var close = Ui.Button("关闭", _ => Close());
        actions.Children.Add(close);
        footer.Children.Add(actions);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(22, 18, 22, 16) };
        root.Children.Add(header);
        filterRow.Margin = new Thickness(0, 14, 0, 0);
        Grid.SetRow(filterRow, 1);
        root.Children.Add(filterRow);
        Grid.SetRow(scroll, 2);
        scroll.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(scroll);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        Content = root;

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += async (_, _) => await ReloadAsync();
    }

    public static Task ShowAsync(Window owner, AppServices app, McInstance? instance) =>
        new ScreenshotBrowserDialog(app, instance).ShowDialog(owner);

    private async Task ReloadAsync()
    {
        _countText.Text = "正在扫描截图…";
        var service = new ScreenshotService();
        try
        {
            await Task.Run(() =>
            {
                if (_fixedInstance is not null)
                {
                    _instances = new List<McInstance> { _fixedInstance };
                    _shots = service.ScanInstance(_fixedInstance);
                }
                else
                {
                    _instances = _app.Instances.Instances.ToList();
                    _shots = service.ScanAll(_instances);
                }
            });
        }
        catch (Exception ex)
        {
            _countText.Text = "扫描失败：" + ex.Message;
            return;
        }

        if (_fixedInstance is null)
        {
            var items = new List<string> { "全部实例" };
            items.AddRange(_instances.Select(i => i.DisplayName ?? i.Name));
            _instanceBox.ItemsSource = items;
            _instanceBox.SelectedIndex = 0;
        }
        FillWorlds();
        Rebuild();
    }

    private List<McInstance> SelectedInstances()
    {
        if (_fixedInstance is not null) return new List<McInstance> { _fixedInstance };
        if (_instanceBox.SelectedIndex > 0 && _instanceBox.SelectedIndex - 1 < _instances.Count)
            return new List<McInstance> { _instances[_instanceBox.SelectedIndex - 1] };
        return _instances;
    }

    private void FillWorlds()
    {
        var worlds = _shots.Where(s => s.WorldName is not null).Select(s => s.WorldName!)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(w => w).ToList();
        var items = new List<string> { "全部世界" };
        items.AddRange(worlds);
        _worldBox.ItemsSource = items;
        _worldBox.SelectedIndex = 0;
    }

    private void Rebuild()
    {
        _groupsHost.Children.Clear();
        var worldFilter = _worldBox.SelectedIndex > 0 ? _worldBox.SelectedItem as string : null;

        var visible = _shots.Where(s => worldFilter is null || string.Equals(s.WorldName, worldFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var groups = visible
            .GroupBy(s => s.InstanceName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key);

        foreach (var byInstance in groups)
        {
            _groupsHost.Children.Add(GroupHeader(byInstance.Key + "  ·  " + byInstance.Count() + " 张", null));
            foreach (var byWorld in byInstance.GroupBy(s => s.WorldText).OrderByDescending(g => g.Max(s => s.TakenAt)))
            {
                _groupsHost.Children.Add(GroupHeader(byWorld.Key, "TextSecondaryBrush", sub: true));
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var shot in byWorld.OrderByDescending(s => s.TakenAt))
                    wrap.Children.Add(BuildThumb(shot, visible));
                _groupsHost.Children.Add(wrap);
            }
        }

        _countText.Text = visible.Count == 0 ? "没有截图" : $"共 {visible.Count} 张截图";
    }

    private static Control GroupHeader(string text, string? brushKey, bool sub = false)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = sub ? 11.5 : 13,
            FontWeight = sub ? FontWeight.Normal : FontWeight.SemiBold,
            Foreground = Ui.Res(brushKey ?? "TextPrimaryBrush"),
            Margin = new Thickness(2, sub ? 2 : 6, 0, sub ? 4 : 2),
        };
    }

    private Control BuildThumb(ScreenshotService.Shot shot, List<ScreenshotService.Shot> list)
    {
        var thumb = ImageUtil.LoadThumbnail(shot.Path, 340);
        Control content;
        if (thumb is not null)
        {
            var image = new Image { Source = thumb, Stretch = Stretch.UniformToFill, Width = 176, Height = 100 };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
            content = image;
        }
        else
        {
            content = new Panel
            {
                Width = 176,
                Height = 100,
                Children = { Ui.Icon(Ico.Image, 30, "TextMutedBrush") },
            };
        }

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new Border
        {
            Width = 176,
            Height = 100,
            CornerRadius = new CornerRadius(8),
            Background = Ui.Res("Panel2Brush"),
            ClipToBounds = true,
            Child = content,
        });
        stack.Children.Add(new TextBlock
        {
            Text = Ui.Ellipsis(shot.FileName, 22),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(new TextBlock
        {
            Text = shot.TakenAt.ToString("yyyy-MM-dd HH:mm"),
            FontSize = 10,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var card = new Border
        {
            Classes = { "card", "hovercard" },
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 10, 10),
            Child = stack,
        };
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerPressed += (_, _) =>
        {
            var index = list.IndexOf(shot);
            if (index >= 0) _ = ScreenshotViewerWindow.ShowAsync(this, shot, list, index, () => _ = ReloadAsync());
        };
        ToolTip.SetTip(card, $"{shot.FileName}\n{shot.InstanceName} · {shot.WorldText}\n{shot.TakenAt:yyyy年M月d日 HH:mm}");
        return card;
    }

    private void OpenFolder()
    {
        var dirs = _shots.Select(s => Path.GetDirectoryName(Path.GetFullPath(s.Path))!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (dirs.Count == 0)
        {
            Toast.Show(this, "还没有截图可打开", ToastKind.Info);
            return;
        }
        App.OpenUrl(dirs[0]);
    }
}

/// <summary>单张截图的全屏查看器：← → 切换、删除（回收站）、打开文件夹。</summary>
public sealed class ScreenshotViewerWindow : Window
{
    private readonly List<ScreenshotService.Shot> _list;
    private readonly Action? _onChanged;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _info = new()
    {
        FontSize = 11.5,
        Foreground = Ui.Res("TextSecondaryBrush"),
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
    };
    private int _index;

    public static Task ShowAsync(Window owner, ScreenshotService.Shot shot, List<ScreenshotService.Shot> list, int index, Action? onChanged = null)
        => new ScreenshotViewerWindow(shot, list, index, onChanged).ShowDialog(owner);

    public ScreenshotViewerWindow(ScreenshotService.Shot shot, List<ScreenshotService.Shot> list, int index, Action? onChanged)
    {
        _list = list;
        _index = index;
        _onChanged = onChanged;

        Title = shot.FileName;
        Width = 1080;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Ui.Res("AppBrush");
        WindowFx.MakeCard(this, 12, resizable: true, shadow: 18);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = $"{shot.InstanceName} · {shot.WorldText}",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var closeBtn = new Button { Classes = { "icon" }, Content = Ui.Icon(Ico.Close, 15) };
        closeBtn.Click += (_, _) => Close();
        header.Children.Add(closeBtn);

        var host = new Border
        {
            Background = Ui.Res("Panel2Brush"),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = _image,
            MinHeight = 120,
        };

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(_info);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Grid.SetColumn(actions, 2);
        var prev = Ui.Button("上一张", _ => Step(-1), icon: Ui.Icon(Ico.ChevronLeft, 13));
        var next = Ui.Button("下一张", _ => Step(1), icon: Ui.Icon(Ico.ChevronRight, 13));
        var folder = Ui.Button("打开文件夹", _ => App.OpenUrl(Path.GetDirectoryName(Path.GetFullPath(shot.Path))!), icon: Ui.Icon(Ico.Folder, 14));
        var delete = Ui.Button("删除", _ => DeleteCurrent(), icon: Ui.Icon(Ico.Trash, 14));
        actions.Children.Add(prev);
        actions.Children.Add(next);
        actions.Children.Add(folder);
        actions.Children.Add(delete);
        footer.Children.Add(actions);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(18) };
        root.Children.Add(header);
        Grid.SetRow(host, 1);
        host.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(host);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Left) Step(-1);
            else if (e.Key == Key.Right) Step(1);
        };
        ShowCurrent();
    }

    private void ShowCurrent()
    {
        if (_index < 0 || _index >= _list.Count) { Close(); return; }
        var shot = _list[_index];
        Title = shot.FileName;
        _image.Source = ImageUtil.Load(shot.Path);
        _info.Text = $"{shot.FileName}　·　{_index + 1}/{_list.Count}　·　{shot.TakenAt:yyyy年M月d日 HH:mm}\n{shot.InstanceName} · {shot.WorldText}";
    }

    private void Step(int delta)
    {
        if (_list.Count == 0) return;
        _index = (_index + delta + _list.Count) % _list.Count;
        ShowCurrent();
    }

    private void DeleteCurrent()
    {
        if (_index < 0 || _index >= _list.Count) return;
        var shot = _list[_index];
        try
        {
            IoEx.MoveToRecycleBin(shot.Path);
            Log.Info("Shots", "已删除截图：" + shot.Path);
        }
        catch (Exception ex)
        {
            Toast.Show(this, "删除失败：" + ex.Message, ToastKind.Error);
            return;
        }
        _list.RemoveAt(_index);
        _onChanged?.Invoke();
        if (_list.Count == 0) Close();
        else
        {
            if (_index >= _list.Count) _index = _list.Count - 1;
            ShowCurrent();
        }
    }
}
