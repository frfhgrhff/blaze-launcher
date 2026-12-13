using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>下载任务：所有下载集中在这里看进度、取消、清空。</summary>
public sealed class TasksPage : PageBase
{
    private readonly StackPanel _list = new() { Spacing = 8 };
    private readonly TextBlock _summary = new() { FontSize = 12.5, Foreground = Brushes.White };
    private readonly ProgressBar _bar = new() { Height = 6, Minimum = 0, Maximum = 100 };
    private readonly TextBlock _empty = new()
    {
        Text = "没有进行中的下载任务",
        FontSize = 12.5,
        Foreground = Ui.Res("TextMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19.4,   // 中文长句需要更宽松的行高
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 60, 0, 0),
    };

    private DispatcherTimer? _timer;

    public TasksPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var header = new StackPanel { Spacing = 2 };
        header.Children.Add(new TextBlock { Text = "下载任务", FontSize = 21, FontWeight = FontWeight.SemiBold });
        top.Children.Add(header);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var clear = new Button { Content = "清空已完成", Classes = { "ghost" }, Padding = new Thickness(12, 6) };
        clear.Click += (_, _) => { App.Downloads.ClearFinished(); Render(); };
        actions.Children.Add(clear);

        var cancelAll = new Button { Content = "全部取消", Classes = { "ghost" }, Padding = new Thickness(12, 6) };
        cancelAll.Click += (_, _) => { App.Downloads.CancelAll(); Render(); };
        actions.Children.Add(cancelAll);
        Grid.SetColumn(actions, 1);
        top.Children.Add(actions);

        var progressCard = new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("Panel2Brush"),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 14, 0, 14),
            Child = new StackPanel { Spacing = 8, Children = { _summary, _bar } },
        };

        var scroll = new ScrollViewer
        {
            Content = new Panel { Children = { _empty, _list } },
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };

        var root = new DockPanel { Margin = new Thickness(22, 8, 22, 14) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        DockPanel.SetDock(progressCard, Dock.Top);
        root.Children.Add(progressCard);
        root.Children.Add(scroll);
        Content = root;
    }

    public override Task LoadAsync()
    {
        Render();
        _timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
        return Task.CompletedTask;
    }

    public override void OnNavigatedAway() => _timer?.Stop();

    private void OnTick(object? sender, EventArgs e)
    {
        if (App.Downloads.Snapshot().Any(t => t.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused))
            Render();
    }

    private void Render()
    {
        var tasks = App.Downloads.Snapshot().ToList();
        _empty.IsVisible = tasks.Count == 0;
        _list.IsVisible = tasks.Count > 0;

        var running = App.Downloads.Running.ToList();
        if (running.Count == 0)
        {
            _summary.Text = tasks.Count == 0 ? "空闲" : $"共 {tasks.Count} 个任务，当前没有进行中的下载";
            _bar.Value = 0;
        }
        else
        {
            _bar.Value = App.Downloads.OverallPercent;
            _summary.Text = $"{running.Count} 个任务进行中 · {App.Downloads.OverallPercent:0}% · {FormatSpeed(App.Downloads.OverallSpeed)}";
        }

        _list.Children.Clear();
        foreach (var t in tasks.Take(50))
            _list.Children.Add(BuildRow(t));
    }

    private Control BuildRow(DownloadTask t)
    {
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        };

        var (icon, color) = CategoryIcon(t);
        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(10),
            Background = Ui.Res("PanelBrush"),
            Child = Ui.Icon(icon, 18, color),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        grid.Children.Add(badge);

        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock
        {
            Text = t.Name,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var detail = t.IsFinished
            ? $"{t.StateText} · {t.Items.Count} 个文件"
            : $"{t.StateText} · {t.Percent:0}% · {FormatSize(t.Received)}/{FormatSize(t.Total)} · {FormatSpeed(t.Speed)}" +
              (t.Eta > TimeSpan.Zero ? $" · 剩余 {FormatEta(t.Eta)}" : "");
        // 显示实际在用的下载源：镜像站和官方速度差很多，用户有权知道走的是哪条线
        if (!t.IsFinished && t.Items.Select(x => x.Mirror).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) is { } activeMirror)
            detail += " · " + activeMirror;
        title.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        if ((t.State is DownloadState.Running or DownloadState.Paused) && !string.IsNullOrWhiteSpace(t.Current))
            title.Children.Add(new TextBlock
            {
                Text = "当前：" + Ui.Ellipsis(t.Current, 58),
                FontSize = 11,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!t.IsFinished)
        {
            if (t.State == DownloadState.Paused)
            {
                var resume = new Button { Content = "继续", Classes = { "sm" }, Padding = new Thickness(10, 4) };
                resume.Click += (_, _) => { App.Downloads.Resume(t); Render(); };
                right.Children.Add(resume);
            }
            else
            {
                var pause = new Button { Content = "暂停", Classes = { "sm" }, Padding = new Thickness(10, 4) };
                pause.Click += (_, _) => { App.Downloads.Pause(t); Render(); };
                right.Children.Add(pause);
            }
            var cancel = new Button { Content = "取消", Classes = { "sm" }, Padding = new Thickness(10, 4) };
            cancel.Click += (_, _) => { App.Downloads.Cancel(t); Render(); };
            right.Children.Add(cancel);
        }
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var bar = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 100,
            Value = t.Percent,
            Margin = new Thickness(0, 9, 0, 0),
            IsVisible = !t.IsFinished,
        };
        Grid.SetRow(bar, 1);
        Grid.SetColumn(bar, 1);
        Grid.SetColumnSpan(bar, 2);
        grid.Children.Add(bar);

        return new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 11),
            Child = grid,
        };
    }

    private static (string Icon, string Color) CategoryIcon(DownloadTask t)
    {
        var name = t.Name;
        if (name.Contains("整合包", StringComparison.Ordinal)) return (Ico.Package, "AccentBrush");
        if (name.Contains("服务端", StringComparison.Ordinal) || name.Contains("服务器", StringComparison.Ordinal)) return (Ico.Server, "AccentBrush");
        if (name.Contains("模组", StringComparison.Ordinal)) return (Ico.Puzzle, "AccentBrush");
        if (name.Contains("光影", StringComparison.Ordinal) || name.Contains("资源包", StringComparison.Ordinal)) return (Ico.Image, "AccentBrush");
        if (name.Contains("联机", StringComparison.Ordinal)) return (Ico.Link, "AccentBrush");
        if (name.Contains("Java", StringComparison.OrdinalIgnoreCase)) return (Ico.Java, "AccentBrush");
        if (name.Contains("皮肤", StringComparison.Ordinal)) return (Ico.Shirt, "AccentBrush");
        return (Ico.Download, "AccentBrush");
    }

    private static string FormatEta(TimeSpan eta) =>
        eta.TotalHours >= 1 ? $"{(int)eta.TotalHours} 小时 {eta.Minutes} 分" : eta.TotalMinutes >= 1 ? $"{(int)eta.TotalMinutes} 分 {eta.Seconds} 秒" : $"{Math.Max(1, eta.Seconds)} 秒";

    internal static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB",
    };

    internal static string FormatSpeed(double bytesPerSecond) => bytesPerSecond <= 0
        ? "—"
        : $"{FormatSize((long)bytesPerSecond)}/s";
}
