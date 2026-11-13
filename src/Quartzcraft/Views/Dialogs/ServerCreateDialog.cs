using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>在指定实例下创建本地服务端（对应 G10 的创建表单）。</summary>
public sealed class ServerCreateDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly ComboBox _instanceBox = new() { MinHeight = 34 };
    private readonly ComboBox _versionBox = new() { MinHeight = 34 };
    private readonly NumericUpDown _memory = new() { Minimum = 1024, Maximum = 32768, Increment = 512, Value = 2048, MinHeight = 34 };
    private readonly WrapPanel _typeChips = new();
    private readonly TextBox _log = LogBox(120);
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 5, IsVisible = false };
    private readonly StackPanel _progress = new() { Spacing = 8, IsVisible = false };

    private string _type = "vanilla";
    private bool _busy;

    public ServerEntry? Created { get; private set; }

    private static readonly (string Key, string Title, string Note)[] Types =
    {
        ("vanilla", "原版", "官方服务端，最稳定"),
        ("paper", "Paper", "插件服，性能更好"),
        ("purpur", "Purpur", "Paper 的扩展分支"),
        ("fabric", "Fabric", "轻量模组服"),
        ("quilt", "Quilt", "Fabric 分支"),
        ("forge", "Forge", "老牌模组服"),
        ("neoforge", "NeoForge", "1.20.1+ 的 Forge 分支"),
    };

    public ServerCreateDialog(AppServices app, McInstance? preset) : base("创建本地服务器", "服务端建在 版本目录/server/ 下，创建后可以直接在启动器里启停与发指令。", 560)
    {
        _app = app;

        foreach (var instance in app.Instances.Instances)
            _instanceBox.Items.Add(instance.Name);
        if (_instanceBox.ItemCount > 0)
        {
            var index = preset is null ? 0 : Math.Max(0, app.Instances.Instances.FindIndex(i => i.Name == preset.Name));
            _instanceBox.SelectedIndex = index;
        }
        _instanceBox.SelectionChanged += (_, _) => _ = LoadVersionsAsync();

        foreach (var (key, title, note) in Types)
        {
            var chip = new Button
            {
                Content = new TextBlock { Text = title, FontSize = 12 },
                Padding = new Thickness(11, 5),
                Margin = new Thickness(0, 0, 6, 6),
                Classes = { key == "vanilla" ? "primary" : "ghost" },
                Tag = key,
            };
            ToolTip.SetTip(chip, note);
            chip.Click += (_, _) => SelectType(key);
            _typeChips.Children.Add(chip);
        }

        Body.Children.Add(Field("所属实例", _instanceBox, "服务端会放在该实例目录下的 server 文件夹。"));
        Body.Children.Add(Field("服务端类型", _typeChips));
        Body.Children.Add(Field("游戏版本", _versionBox));
        Body.Children.Add(Field("内存上限（MB）", _memory, "小型好友服 2048–4096 足够。"));

        _progress.Children.Add(new TextBlock { Text = "创建日志", FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") });
        _progress.Children.Add(_bar);
        _progress.Children.Add(_log);
        Body.Children.Add(_progress);

        AddCancel();
        AddFooter("创建服务端", CreateAsync, primary: true);

        Opened += async (_, _) => await LoadVersionsAsync();
    }

    private void SelectType(string key)
    {
        _type = key;
        foreach (var chip in _typeChips.Children.OfType<Button>())
        {
            var on = (string?)chip.Tag == key;
            chip.Classes.Clear();
            chip.Classes.Add(on ? "primary" : "ghost");
            if (chip.Content is TextBlock tb)
            {
                tb.Foreground = on ? Brushes.White : Ui.Res("TextPrimaryBrush");
                tb.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }
    }

    private async Task LoadVersionsAsync()
    {
        try
        {
            var manifest = await _app.Game.LoadManifestAsync(false);
            var releases = (manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>())
                .Where(v => v.Type == "release")
                .OrderByDescending(v => v.ReleaseTime ?? DateTime.MinValue)
                .Select(v => v.Id)
                .ToList();
            _versionBox.ItemsSource = releases;
            var instance = SelectedInstance();
            var preferred = instance?.InheritsFrom;
            if (string.IsNullOrEmpty(preferred) && instance is not null)
            {
                var match = System.Text.RegularExpressions.Regex.Match(instance.VersionId, @"\d+\.\d+(?:\.\d+)?");
                if (match.Success) preferred = match.Value;
            }
            if (preferred is not null && releases.Contains(preferred))
                _versionBox.SelectedItem = preferred;
            else if (releases.Count > 0)
                _versionBox.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetStatus("读取版本清单失败：" + ex.Message);
        }
    }

    private McInstance? SelectedInstance() =>
        _instanceBox.SelectedItem is string name ? _app.Instances.FindByName(name) : null;

    private async Task CreateAsync()
    {
        if (_busy) return;
        var instance = SelectedInstance();
        if (instance is null)
        {
            SetStatus("先选择一个实例");
            return;
        }
        if (_versionBox.SelectedItem is not string version)
        {
            SetStatus("先选择游戏版本");
            return;
        }
        if (Directory.Exists(Path.Combine(instance.Dir, "server", "server.properties")))
        {
            SetStatus("该实例已经有服务端了，去「服务器」页管理它");
            return;
        }

        _busy = true;
        _bar.IsVisible = true;
        _progress.IsVisible = true;
        _log.Text = "";

        void Append(string line) => Dispatcher.UIThread.Post(() =>
        {
            _log.Text = string.IsNullOrEmpty(_log.Text) ? line : _log.Text + Environment.NewLine + line;
            _log.CaretIndex = _log.Text?.Length ?? 0;
        });

        try
        {
            var entry = await Task.Run(() => _app.Servers.CreateAsync(
                instance, _type, version, "latest", (int)(_memory.Value ?? 2048), Append));

            // 陶瓦联机时端口不需要手动映射，但保持服务端在本地可直连
            _app.Servers.Save();
            Created = entry;
            Append("完成，可在控制台里点「启动」。");
            await Task.Delay(300);
            Close(true);
        }
        catch (Exception ex)
        {
            Append("创建失败：" + ex.Message);
            SetStatus("创建失败：" + ex.Message);
            Log.Error("Server", ex.ToString());
            _busy = false;
            _bar.IsVisible = false;
        }
    }
}
