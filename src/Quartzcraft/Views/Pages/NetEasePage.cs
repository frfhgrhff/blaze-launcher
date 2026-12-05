using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 网易服务器：保存「名称 + 地址 + Java/基岩」条目，Java 条目可以选一个已安装实例直接带 --server 启动。
/// 网易账号登录态不在启动器能力范围内，失败原因会原样显示，不会假装成功。
/// </summary>
public sealed class NetEasePage : PageBase
{
    private readonly NetEaseService _service;
    private readonly StackPanel _list = new() { Spacing = 8 };
    private readonly TextBox _name = new() { Watermark = "服务器名称（备注）", MinHeight = 34, Width = 200 };
    private readonly TextBox _address = new() { Watermark = "地址，例如 mc.example.net:25565", MinHeight = 34, Width = 300 };
    private readonly ComboBox _edition = new()
    {
        ItemsSource = new List<string> { "Java 版", "基岩版" },
        SelectedIndex = 0,
        MinHeight = 34,
        Width = 110,
    };
    private readonly ComboBox _instance = new() { MinHeight = 34, Width = 260 };
    private List<McInstance> _instances = new();

    public NetEasePage(AppServices app, MainWindow shell) : base(app, shell)
    {
        _service = new NetEaseService();

        var root = new StackPanel { Spacing = 14, Margin = new Thickness(24, 12, 24, 20) };
        root.Children.Add(new TextBlock { Text = "网易服务器", FontSize = 21, FontWeight = FontWeight.SemiBold });
        root.Children.Add(Ui.Wrap(
            "网易版 Java / 基岩服的登录态走网易账号体系，启动器不能替你登录。这里保存服务器地址，" +
            "Java 条目可以用任意已安装实例带 --server 直连；基岩条目只能唤起本机基岩版后手动进入。", 11.5));

        // 添加
        var addRow = new WrapPanel { Orientation = Orientation.Horizontal };
        addRow.Children.Add(_name);
        addRow.Children.Add(_address);
        addRow.Children.Add(_edition);
        var add = Ui.Button("添加", _ => AddServer(), accent: true, icon: Ui.Icon(Ico.Plus, 14, "TextPrimaryBrush"));
        add.Margin = new Thickness(8, 0, 0, 0);
        addRow.Children.Add(add);
        root.Children.Add(Ui.Card(addRow, "14"));

        // 直连用的实例
        var launchRow = new StackPanel { Spacing = 6 };
        launchRow.Children.Add(new TextBlock { Text = "Java 直连使用的实例", FontSize = 12.5 });
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(_instance);
        launchRow.Children.Add(line);
        root.Children.Add(launchRow);

        root.Children.Add(_list);
        Content = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
    }

    public override async Task LoadAsync()
    {
        _instances = (await App.Instances.ScanAsync()).ToList();
        _instance.ItemsSource = _instances.Select(i => $"{i.DisplayName ?? i.Name} · {i.LoaderText}").ToList();
        if (_instances.Count > 0) _instance.SelectedIndex = 0;
        Render();
    }

    private void AddServer()
    {
        var name = (_name.Text ?? "").Trim();
        var address = (_address.Text ?? "").Trim();
        if (name.Length == 0 || address.Length == 0)
        {
            Toast.Show(this, "名称和地址都要填", ToastKind.Warning);
            return;
        }
        _service.Add(new NetEaseServer
        {
            Name = name,
            Address = address,
            Edition = _edition.SelectedIndex == 1 ? "bedrock" : "java",
        });
        _name.Text = "";
        _address.Text = "";
        Render();
        Toast.Show(this, "已添加", ToastKind.Success, 1800);
    }

    private void Render()
    {
        _list.Children.Clear();
        if (_service.Store.Servers.Count == 0)
        {
            _list.Children.Add(Ui.EmptyState(Ico.Server, "还没有网易服务器", "上面的表单可以添加第一条。"));
            return;
        }

        foreach (var server in _service.Store.Servers.OrderByDescending(s => s.AddedAt).ToList())
            _list.Children.Add(Row(server));
    }

    private Control Row(NetEaseServer server)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var info = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock { Text = server.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        titleRow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = server.Edition == "bedrock"
                ? new SolidColorBrush(Color.Parse("#3AA9B4"))
                : Ui.Res("AccentBrushSofter"),
            Padding = new Thickness(6, 1),
            Child = new TextBlock
            {
                Text = server.Edition == "bedrock" ? "基岩" : "Java",
                FontSize = 10,
                Foreground = server.Edition == "bedrock" ? Brushes.White : Ui.Res("AccentBrush"),
            },
        });
        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = server.Address,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        grid.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (server.Edition == "bedrock")
        {
            actions.Children.Add(Ui.Button("唤起基岩版", b => _ = LaunchBedrockAsync(), icon: Ui.Icon(Ico.Play, 13)));
        }
        else
        {
            actions.Children.Add(Ui.Button("直连启动", b => _ = LaunchJavaAsync(server), accent: true,
                icon: Ui.Icon(Ico.Play, 13, "TextPrimaryBrush")));
        }
        actions.Children.Add(Ui.Button("复制地址", b =>
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;
            _ = clip.SetTextAsync(server.Address);
            Toast.Show(this, "已复制地址", ToastKind.Info, 1500);
        }, icon: Ui.Icon(Ico.Copy, 13)));
        actions.Children.Add(Ui.Button("删除", _ =>
        {
            _service.Remove(server);
            Render();
        }, icon: Ui.Icon(Ico.Trash, 13)));
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        return Ui.Card(grid, "12");
    }

    private async Task LaunchJavaAsync(NetEaseServer server)
    {
        if (_instance.SelectedIndex < 0 || _instance.SelectedIndex >= _instances.Count)
        {
            Toast.Show(this, "先选一个 Java 实例", ToastKind.Warning);
            return;
        }
        var instance = _instances[_instance.SelectedIndex];
        await Shell.LaunchAsync(instance, new LaunchOptions
        {
            ServerAddress = NetEaseService.ToServerArgument(server.Address),
        });
    }

    private async Task LaunchBedrockAsync()
    {
        var installs = await BedrockService.DetectAsync();
        if (installs.Count == 0)
        {
            Toast.Show(this, "本机没有检测到基岩版，请先在 Microsoft Store 安装", ToastKind.Warning, 5000);
            return;
        }
        if (BedrockService.Launch(installs[0], out var error))
            Toast.Show(this, "已唤起基岩版；网易基岩服需要在客户端内登录后进入", ToastKind.Info, 5000);
        else
            Toast.Show(this, "唤起失败：" + error, ToastKind.Error, 5000);
    }
}