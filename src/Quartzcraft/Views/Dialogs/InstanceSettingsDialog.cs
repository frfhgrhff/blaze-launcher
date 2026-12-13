using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Dialogs;

/// <summary>实例设置：显示名、内存、Java、启动参数、图标与背景、隔离模式。</summary>
public sealed class InstanceSettingsDialog : DialogBase
{
    private readonly AppServices _app;
    private readonly McInstance _instance;

    private readonly TextBox _displayName;
    private readonly TextBox _description;
    private readonly NumericUpDown _memory;
    private readonly CheckBox _followGlobal;
    private readonly ComboBox _javaBox = new() { MinHeight = 34 };
    private readonly TextBox _javaPath;
    private readonly TextBox _server;
    private readonly TextBox _windowTitle;
    private readonly TextBox _jvm;
    private readonly TextBox _gameArgs;
    private readonly CheckBox _isolated;
    private readonly TextBlock _iconHint = new() { FontSize = 11, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap };

    private List<JavaRuntime> _javas = new();
    private bool _saved;

    public InstanceSettingsDialog(AppServices app, McInstance instance)
        : base("实例设置", $"{instance.Name} · 这些设置只影响当前实例。", 560)
    {
        _app = app;
        _instance = instance;

        _displayName = Input(instance.DisplayName ?? instance.Name);
        _description = Input(instance.Description, "一句话描述这个实例");
        _memory = new NumericUpDown
        {
            Minimum = 0.5m,
            Maximum = 6.0m,
            Increment = 0.5m,
            Value = Math.Clamp((instance.MemoryMb ?? app.Settings.MaxMemoryMb) / 1024m, 0.5m, 6.0m),
            MinHeight = 34,
            FormatString = "0.0",
        };
        _followGlobal = Check("跟随全局内存设置（推荐）", instance.MemoryMb is null);
        _followGlobal.IsCheckedChanged += (_, _) =>
        {
            _memory.IsEnabled = _followGlobal.IsChecked != true;
        };
        _memory.IsEnabled = _followGlobal.IsChecked != true;
        _javaPath = Input(instance.JavaPath, "留空则自动选择匹配的 Java");
        _server = Input(instance.ServerAddress, "例如 play.example.com 或 127.0.0.1:25565");
        _windowTitle = Input(instance.WindowTitle, "自定义游戏窗口标题，可留空");
        _jvm = Input(string.Join(' ', instance.JvmArgsOverride), "附加 JVM 参数，每行一个");
        _jvm.AcceptsReturn = true;
        _jvm.Height = 74;
        _jvm.TextWrapping = TextWrapping.Wrap;
        _gameArgs = Input(string.Join(' ', instance.GameArgsOverride), "附加游戏参数");
        _isolated = Check("隔离模式：模组 / 存档 / 资源包只使用本实例目录", instance.Isolated);

        Body.Children.Add(SectionTitle("基本"));
        Body.Children.Add(Field("显示名称", _displayName));
        Body.Children.Add(Field("描述", _description));
        Body.Children.Add(SectionTitle("运行"));
        Body.Children.Add(Field("内存上限（GB）", new StackPanel { Spacing = 6, Children = { _memory, _followGlobal } },
            $"全局默认 {app.Settings.MaxMemoryMb / 1024.0:0.0} GB，单个实例最高 6.0 GB。大整合包建议 4.0 ~ 6.0 GB。"));
        Body.Children.Add(Field("Java 运行时", new StackPanel { Spacing = 6, Children = { _javaBox, _javaPath } }));
        Body.Children.Add(_isolated);
        Body.Children.Add(SectionTitle("启动参数"));
        Body.Children.Add(Field("默认服务器", _server));
        Body.Children.Add(Field("窗口标题", _windowTitle));

        // JVM 参数：预设 + 手动编辑。
        // 手写满屏 -XX: 开关对新手不友好，且容易写出互相冲突的参数（两个 -XX:+Use?GC
        // 会让 JVM 直接启动失败）。这里给一组带说明的预设，选中即填入；
        // 参数框始终可编辑，预设只是「起手式」，不会锁死用户。
        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var presetBox = new ComboBox
        {
            MinWidth = 240,
            MinHeight = 32,
            PlaceholderText = "选择预设（可再手动改）",
            ItemsSource = JvmPresets.All.Select(p => (p.Recommended ? "★ " : "") + p.Name).ToList(),
        };
        var presetHint = new TextBlock
        {
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,   // 中文长句需要更宽松的行高
            IsVisible = false,
        };

        presetBox.SelectionChanged += (_, _) =>
        {
            var idx = presetBox.SelectedIndex;
            if (idx < 0 || idx >= JvmPresets.All.Count) return;
            var preset = JvmPresets.All[idx];
            // 应用时自动清掉同族冲突参数，避免 +UseG1GC 和 +UseZGC 并存
            var merged = JvmPresets.Apply(Tokenize(_jvm.Text), preset);
            _jvm.Text = JvmPresets.ToText(merged);
            presetHint.Text = preset.Summary + "\n\n" + preset.Detail;
            presetHint.IsVisible = true;
        };

        presetRow.Children.Add(presetBox);
        presetRow.Children.Add(Ui.Button("查看说明", _ =>
        {
            var idx = presetBox.SelectedIndex;
            var preset = idx >= 0 && idx < JvmPresets.All.Count ? JvmPresets.All[idx] : null;
            presetHint.Text = preset is null
                ? "先选一个预设，再点这里看它做了什么、有什么代价。"
                : preset.Summary + "\n\n" + preset.Detail;
            presetHint.IsVisible = true;
        }, icon: Ui.Icon(Ico.Info, 13)));

        Body.Children.Add(Field("JVM 参数预设", new StackPanel { Spacing = 8, Children = { presetRow, presetHint } },
            "预设只填空，不会覆盖你自己写的 -D 参数；同族的冲突参数会被自动替换。"));

        Body.Children.Add(Field("JVM 参数", _jvm));
        Body.Children.Add(Field("游戏参数", _gameArgs));
        Body.Children.Add(SectionTitle("外观"));
        Body.Children.Add(BuildImageRow());
        Body.Children.Add(_iconHint);
        Body.Children.Add(SectionTitle("截图"));
        Body.Children.Add(BuildScreenshotRow());

        AddCancel();
        AddFooter("保存", () =>
        {
            Save();
            if (_saved) Close(true);
            return Task.CompletedTask;
        }, primary: true);

        Opened += async (_, _) => await LoadJavaAsync();
    }

    private Control BuildImageRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var icon = new Button { Classes = { "ghost" }, Padding = new Thickness(12, 7), Content = new TextBlock { Text = "选择图标…", FontSize = 12 } };
        icon.Click += async (_, _) => await PickImageAsync(true);
        row.Children.Add(icon);

        var bg = new Button { Classes = { "ghost" }, Padding = new Thickness(12, 7), Content = new TextBlock { Text = "选择背景图…", FontSize = 12 } };
        bg.Click += async (_, _) => await PickImageAsync(false);
        row.Children.Add(bg);

        var clear = new Button { Classes = { "ghost" }, Padding = new Thickness(12, 7), Content = new TextBlock { Text = "清除", FontSize = 12 } };
        clear.Click += (_, _) =>
        {
            _instance.IconPath = null;
            _instance.BackgroundImage = null;
            _iconHint.Text = "已清除，将使用默认水晶图标。";
        };
        row.Children.Add(clear);
        return row;
    }

    private Control BuildScreenshotRow()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "截图", FontSize = 12.5 });
        row.Children.Add(text);
        var view = Ui.Button("查看截图", btn => _ = ScreenshotBrowserDialog.ShowAsync(this, _app, _instance), icon: Ui.Icon(Ico.Camera, 14));
        Grid.SetColumn(view, 1);
        row.Children.Add(view);
        return row;
    }

    private async Task PickImageAsync(bool isIcon)
    {
        var file = await FilePicker.PickFileAsync(this, isIcon ? "选择实例图标" : "选择背景图", "图片", "*.png", "*.jpg", "*.jpeg");
        if (file is null) return;
        try
        {
            var dest = Path.Combine(_instance.Dir, isIcon ? "icon.png" : "background.png");
            File.Copy(file, dest, true);
            if (isIcon) _instance.IconPath = dest;
            else _instance.BackgroundImage = dest;
            _iconHint.Text = $"已保存为 {Path.GetFileName(dest)}";
        }
        catch (Exception ex)
        {
            _iconHint.Text = "保存失败：" + ex.Message;
        }
    }

    private async Task LoadJavaAsync()
    {
        try
        {
            _javas = await _app.Java.DiscoverAsync();
        }
        catch { _javas = new List<JavaRuntime>(); }

        var items = new List<string> { "自动选择（推荐）" };
        items.AddRange(_javas.Select(j => $"Java {j.Major} · {j.Vendor} · {j.Path}"));
        _javaBox.ItemsSource = items;
        _javaBox.SelectedIndex = 0;

        if (!string.IsNullOrWhiteSpace(_instance.JavaPath))
        {
            var index = _javas.FindIndex(j => string.Equals(j.Path, _instance.JavaPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _javaBox.SelectedIndex = index + 1;
        }
    }

    private void Save()
    {
        var name = (_displayName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus("显示名称不能为空");
            return;
        }
        _instance.DisplayName = name;
        _instance.Description = string.IsNullOrWhiteSpace(_description.Text) ? null : _description.Text!.Trim();
        _instance.MemoryMb = _followGlobal.IsChecked == true
            ? null
            : Math.Clamp((int)Math.Round((_memory.Value ?? 4.0m) * 1024m), 512, 6144);
        _instance.JavaPath = _javaBox.SelectedIndex > 0
            ? _javas[Math.Min(_javaBox.SelectedIndex - 1, _javas.Count - 1)].Path
            : (string.IsNullOrWhiteSpace(_javaPath.Text) ? null : _javaPath.Text!.Trim());
        _instance.ServerAddress = string.IsNullOrWhiteSpace(_server.Text) ? null : _server.Text!.Trim();
        _instance.WindowTitle = string.IsNullOrWhiteSpace(_windowTitle.Text) ? null : _windowTitle.Text!.Trim();
        _instance.JvmArgsOverride = Tokenize(_jvm.Text);
        _instance.GameArgsOverride = Tokenize(_gameArgs.Text);
        _instance.Isolated = _isolated.IsChecked == true;

        if (!_app.Game.SaveInstanceMetadata(_instance))
        {
            SetStatus("写入实例目录失败，请检查磁盘权限或空间；设置没有保存。");
            return;
        }
        _saved = true;
    }

    private static List<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        return text.Replace("\r", "\n").Split(new[] { '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
    }

    public bool Saved => _saved;
}
