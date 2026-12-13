using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 购物车弹窗：把「加入购物车」攒下来的资源一次性装到当前实例。
/// 单独拆出来是为了能被截图脚本和自检直接构造，不用先跑一遍页面。
/// </summary>
public static class CartDialog
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static Window Create(AppServices app, string targetName, Func<CartItem, Task<bool>> install)
    {
        var dialog = new Window
        {
            Title = "购物车",
            Width = 560,
            Height = 560,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = Brushes.Transparent,
            SystemDecorations = SystemDecorations.None,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
        };
        Chrome.WindowFx.MakeCard(dialog, 15, false, 16);

        var list = new StackPanel { Spacing = 6 };
        var status = new TextBlock { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") };

        void Render()
        {
            list.Children.Clear();
            if (app.Cart.IsEmpty)
            {
                list.Children.Add(new TextBlock
                {
                    Text = "购物车是空的",
                    FontSize = 12.5,
                    Foreground = Ui.Res("TextMutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19.4,   // 中文长句需要更宽松的行高
                    Margin = new Thickness(2, 20, 2, 0),
                });
                status.Text = "";
                return;
            }

            foreach (var item in app.Cart.Items.ToList())
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                var icon = new Border
                {
                    Width = 34,
                    Height = 34,
                    CornerRadius = new CornerRadius(9),
                    Background = Ui.Res("PanelBrush"),
                    ClipToBounds = true,
                };
                _ = LoadIconAsync(item.IconUrl, icon);
                row.Children.Add(icon);

                var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0) };
                texts.Children.Add(new TextBlock
                {
                    Text = item.Title,
                    FontSize = 12.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                texts.Children.Add(new TextBlock
                {
                    Text = $"{KindLabel(item.Kind)} · {item.Source}",
                    FontSize = 10.5,
                    Foreground = Ui.Res("TextMutedBrush"),
                });
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);

                var del = new Button { Classes = { "icon" }, Width = 24, Height = 24, Content = Ui.Icon(Ico.Trash, 12, "TextMutedBrush") };
                ToolTip.SetTip(del, "从购物车移除");
                del.Click += (_, _) => { app.Cart.Remove(item); Render(); };
                Grid.SetColumn(del, 2);
                row.Children.Add(del);

                list.Children.Add(new Border
                {
                    Classes = { "card2" },
                    Background = Ui.Res("Panel2Brush"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(9, 7),
                    Child = row,
                });
            }
            status.Text = $"共 {app.Cart.Count} 项，会依次装到「{targetName}」";
        }

        Render();

        var downloadAll = new Button
        {
            Classes = { "primary" },
            Content = "全部下载",
            Padding = new Thickness(16, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        downloadAll.Click += async (_, _) =>
        {
            if (app.Cart.IsEmpty) return;
            downloadAll.IsEnabled = false;
            var items = app.Cart.Items.ToList();
            var ok = 0;
            foreach (var item in items)
            {
                status.Text = $"正在安装 {item.Title}（{ok + 1}/{items.Count}）…";
                try { if (await install(item)) ok++; }
                catch (Exception ex) { Core.Log.Warn("Cart", $"{item.Title}：{ex.Message}"); }
            }
            app.Cart.Clear();
            Render();
            downloadAll.IsEnabled = true;
            status.Text = $"完成：成功 {ok} / {items.Count}";
            if (dialog.Content is not null)
                Toast.Show(dialog, $"购物车下载完成：{ok}/{items.Count}", ok > 0 ? ToastKind.Success : ToastKind.Warning, 5000);
        };

        var clear = new Button { Classes = { "ghost" }, Content = "清空", Padding = new Thickness(14, 8) };
        clear.Click += (_, _) => { app.Cart.Clear(); Render(); };

        var close = new Button { Classes = { "ghost" }, Content = "关闭", Padding = new Thickness(14, 8) };
        close.Click += (_, _) => dialog.Close();

        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 8) };
        buttons.Children.Add(clear);
        Grid.SetColumn(downloadAll, 1);
        downloadAll.Margin = new Thickness(8, 0, 8, 0);
        buttons.Children.Add(downloadAll);
        Grid.SetColumn(close, 2);
        buttons.Children.Add(close);

        var root = new DockPanel { Margin = new Thickness(20, 16) };
        var title = new TextBlock { Text = "购物车", FontSize = 17, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(title, Dock.Top);
        root.Children.Add(title);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = list });

        if (dialog.Content is Panel shell && shell.Children.Count > 0)
            ((Border)shell.Children[0]).Child = root;
        else dialog.Content = root;
        return dialog;
    }

    private static string KindLabel(string kind) => kind switch
    {
        "mod" => "模组",
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "world" => "地图",
        "schematic" => "投影",
        _ => kind,
    };

    private static async Task LoadIconAsync(string? url, Border host)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var bytes = await Http.GetByteArrayAsync(url!);
            using var ms = new MemoryStream(bytes);
            var bmp = new Bitmap(ms);
            host.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
        }
        catch { }
    }
}
