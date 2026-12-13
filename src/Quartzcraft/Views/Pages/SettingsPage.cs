using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 设置页：外观 / 启动 / Java / 账号 / 下载 / 联机 / 其他，含设置导出导入（对应 G02）。
/// </summary>
public sealed class SettingsPage : PageBase
{
    private readonly StackPanel _nav = new() { Spacing = 4 };
    private readonly StackPanel _content = new() { Spacing = 12 };
    private readonly ScrollViewer _contentScroll;
    private int _section;

    private static readonly (string Title, string Icon)[] Sections =
    {
        ("外观", Ico.Sparkle),
        ("启动", Ico.Play),
        ("Java", Ico.Java),
        ("下载", Ico.Download),
        ("联机", Ico.Link),
        ("账号", Ico.Users),
        ("其他", Ico.Settings),
        ("关于", Ico.Info),
    };

    public SettingsPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        // 内容再长也不会被约束在可视区内，ScrollViewer 就滑不动了。
        // 这是「设置页往下滑一段就滑不动」的根因。
        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("200,*"),
            RowDefinitions = new RowDefinitions("*"),
        };
        var left = new StackPanel { Spacing = 10, Margin = new Thickness(24, 8, 10, 20) };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = "设置", FontSize = 21, FontWeight = FontWeight.SemiBold });
        left.Children.Add(title);
        for (var i = 0; i < Sections.Length; i++)
        {
            var index = i;
            var button = new Button
            {
                Classes = { "ghost" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(10),
                Tag = index,
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(Ui.Icon(Sections[i].Icon, 15, index == 0 ? "AccentBrush" : "TextSecondaryBrush"));
            line.Children.Add(new TextBlock { Text = Sections[i].Title, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            button.Content = line;
            button.Click += (_, _) => { _section = index; Render(); };
            _nav.Children.Add(button);
        }
        left.Children.Add(_nav);
        root.Children.Add(left);

        _contentScroll = new ScrollViewer
        {
            Content = _content,
            Padding = new Thickness(6, 8, 28, 28),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetColumn(_contentScroll, 1);
        root.Children.Add(_contentScroll);
        Content = root;
    }

    public override Task LoadAsync()
    {
        Render();
        return Task.CompletedTask;
    }

    /// <summary>按标题跳转到某个分区（如「下载」「Java」），供其它页面做深链接。</summary>
    public void ShowSection(string title)
    {
        var index = Array.FindIndex(Sections, s => string.Equals(s.Title, title, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        _section = index;
        Render();
    }

    // ---------------------------------------------------------------- 渲染

    private void Render()
    {
        foreach (var button in _nav.Children.OfType<Button>())
        {
            var on = button.Tag is int i && i == _section;
            button.Background = on ? Ui.Res("AccentBrushSofter") : Brushes.Transparent;
            if (button.Content is StackPanel sp && sp.Children.Count == 2)
            {
                ((IconShape)sp.Children[0]).IconBrush = on ? Ui.Res("AccentBrush") : Ui.Res("TextSecondaryBrush");
                ((TextBlock)sp.Children[1]).Foreground = on ? Ui.Res("AccentBrush") : Ui.Res("TextPrimaryBrush");
                ((TextBlock)sp.Children[1]).FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }

        _content.Children.Clear();
        switch (_section)
        {
            case 0: RenderAppearance(); break;
            case 1: RenderLaunch(); break;
            case 2: RenderJava(); break;
            case 3: RenderDownload(); break;
            case 4: RenderLink(); break;
            case 5: RenderAccount(); break;
            case 6: RenderOther(); break;
            default: RenderAbout(); break;
        }
    }

    private void Save() => App.Settings.Save();

    private Control SectionCard(string title, string? subtitle, params Control[] rows)
    {
        var stack = new StackPanel { Spacing = 12 };
        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold });
        if (!string.IsNullOrEmpty(subtitle))
            head.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush"), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(head);
        foreach (var row in rows) stack.Children.Add(row);
        return Ui.Card(stack, "18");
    }

    /// <summary>「检查更新」一行：按钮 + 结果文字。</summary>
    /// <summary>「清理缓存」一行：按钮 + 结果文字。</summary>
    private Control BuildCleanCacheRow()
    {
        var (launcherBytes, gameBytes) = CacheCleaner.Estimate(App.Instances.Instances);
        var total = launcherBytes + gameBytes;

        var status = new TextBlock
        {
            Text = total > 0 ? $"可清理约 {Fmt.Size(total)}" : "暂无可清理内容",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = Ui.Button("立即清理", async b =>
        {
            b.IsEnabled = false;
            status.Text = "正在清理…";
            try
            {
                var launcher = await CacheCleaner.CleanLauncherCacheAsync();
                var game = await CacheCleaner.CleanGameCacheAsync(App.Instances.Instances);
                var files = launcher.Files + game.Files;
                var bytes = launcher.Bytes + game.Bytes;
                status.Text = files == 0
                    ? "没有可清理的内容"
                    : $"已清理 {files} 个文件，腾出 {Fmt.Size(bytes)}";
                if (files > 0)
                    Toast.Show(Shell, $"缓存已清理：{Fmt.Size(bytes)}", ToastKind.Success, 2200);
            }
            catch (Exception ex) { status.Text = "清理失败：" + ex.Message; }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Trash, 13));

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(button);
        row.Children.Add(status);
        return row;
    }

    /// <summary>
    /// 「检查更新」一行：检查 + 一键更新。
    ///
    /// 之前只把 Release 页面在浏览器里打开，用户还得自己下载、解压、覆盖。
    /// 现在检查到新版本后直接给「立即更新」按钮：下载 → 解压 → 生成替换脚本 → 重启。
    /// 脚本会先把旧版本备份到 backup-<版本>，出问题可以手动回滚。
    /// </summary>
    /// <summary>自定义更新源输入框。留空则只用内置源。</summary>
    private Control BuildCustomSourceBox()
    {
        var box = new TextBox
        {
            Text = App.Settings.CustomUpdateSource,
            Watermark = "https://gh.example.com/",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Width = 300,
            MinHeight = 34,
        };
        box.LostFocus += (_, _) =>
        {
            var v = box.Text?.Trim() ?? "";
            if (v == App.Settings.CustomUpdateSource) return;
            App.Settings.CustomUpdateSource = v;
            Save();
        };
        return box;
    }

    /// <summary>下载源测速：点一下分别测各源的首字节时间与吞吐。</summary>
    private Control BuildSpeedTestRow()
    {
        var status = new TextBlock
        {
            Text = "未测速",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var list = new StackPanel { Spacing = 2, IsVisible = false };

        var button = Ui.Button("开始测速", async b =>
        {
            b.IsEnabled = false;
            status.Text = "正在测速…";
            list.Children.Clear();
            list.IsVisible = true;
            try
            {
                var progress = new Progress<SpeedTest.Result>(r =>
                {
                    list.Children.Add(new TextBlock
                    {
                        Text = "  " + r.Describe(),
                        FontSize = 10.5,
                        Foreground = Ui.Res(r.Ok ? "TextSecondaryBrush" : "DangerBrush"),
                    });
                });

                var results = await SpeedTest.TestAllAsync(progress);
                var best = results.FirstOrDefault(r => r.Ok);
                status.Text = best is not null
                    ? $"最快：{best.Name}（{best.FirstByteMs} ms{(best.Mbps > 0 ? $"，{best.Mbps:0.0} MB/s" : "")}）"
                    : "所有源都连不上";
            }
            catch (Exception ex) { status.Text = "测速失败：" + ex.Message; }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Trend, 13));

        var stack = new StackPanel { Spacing = 6 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(button);
        row.Children.Add(status);
        stack.Children.Add(row);
        stack.Children.Add(list);
        return stack;
    }

    private Control BuildUpdateRow()
    {
        var status = new TextBlock
        {
            Text = "当前版本 " + Views.Ui.AppVersion,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 4,
            Width = 260,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var updateBtn = Ui.Button("立即更新", async b =>
        {
            b.IsEnabled = false;
            bar.IsVisible = true;
            try
            {
                var check = await UpdateChecker.CheckAsync();
                if (check is not { HasUpdate: true } || string.IsNullOrWhiteSpace(check.DownloadUrl))
                {
                    status.Text = "没有可用的更新包";
                    return;
                }

                var progress = new Progress<UpdateInstaller.Progress>(p =>
                {
                    status.Text = p.Message;
                    bar.Value = p.Percent;
                });

                var script = await UpdateInstaller.PrepareAsync(check.DownloadUrl!, check.LatestTag, progress);
                if (script is null) return;

                status.Text = "即将重启完成更新…";
                await Task.Delay(600);
                UpdateInstaller.RunAndExit(script);
            }
            finally
            {
                b.IsEnabled = true;
                bar.IsVisible = false;
            }
        }, accent: true, icon: Ui.Icon(Ico.Download, 13));
        updateBtn.IsVisible = false;

        var checkBtn = Ui.Button("检查更新", async b =>
        {
            b.IsEnabled = false;
            status.Text = "正在检查…";
            try
            {
                var r = await UpdateChecker.CheckAsync();
                if (r is null)
                {
                    status.Text = "检查失败（网络问题），稍后再试";
                    return;
                }
                if (r.HasUpdate)
                {
                    status.Text = $"发现新版本 {r.LatestTag}";
                    updateBtn.IsVisible = true;
                }
                else
                {
                    status.Text = $"已是最新版（{r.CurrentVersion}）";
                    updateBtn.IsVisible = false;
                }
            }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Refresh, 13));

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(checkBtn);
        row.Children.Add(updateBtn);
        row.Children.Add(bar);
        row.Children.Add(status);
        return row;
    }

    private static Control Row(string label, string? hint, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
        text.Children.Add(new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeight.Medium });
        if (!string.IsNullOrEmpty(hint))
            text.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.4,   // 中文长句需要更宽松的行高
                TextAlignment = TextAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Left,
                MaxWidth = 420,
            });
        grid.Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private Control ToggleRow(string label, string? hint, bool value, Action<bool> onChange)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        toggle.IsCheckedChanged += (_, _) => onChange(toggle.IsChecked == true);
        return Row(label, hint, toggle);
    }

    private TextBox TextSetting(string value, int width = 320, string? watermark = null)
    {
        var box = new TextBox { Text = value, Width = width, MinHeight = 34, Watermark = watermark };
        return box;
    }

    private static NumericUpDown Number(double value, double min, double max, double step, double width = 130) => new()
    {
        Value = (decimal)value,
        Minimum = (decimal)min,
        Maximum = (decimal)max,
        Increment = (decimal)step,
        Width = width,
        MinHeight = 34,
        FormatString = "0",
    };

    // ---------------------------------------------------------------- 外观

    private void RenderAppearance()
    {
        var themeBox = new ComboBox
        {
            ItemsSource = new List<string> { "深色", "浅色", "跟随系统" },
            SelectedIndex = App.Settings.Theme switch { "light" => 1, "system" => 2, _ => 0 },
            Width = 150,
            MinHeight = 34,
        };
        themeBox.SelectionChanged += (_, _) =>
        {
            App.Settings.Theme = themeBox.SelectedIndex switch { 1 => "light", 2 => "system", _ => "dark" };
            App.Theme.Apply();
            Save();
            Shell.ReloadCurrentPage();
        };

        var swatches = new WrapPanel { MaxWidth = 380 };
        foreach (var (key, name, hex) in ThemeService.Presets)
        {
            var selected = string.Equals(App.Settings.AccentColor, hex, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.Parse(hex)),
                Margin = new Thickness(0, 0, 8, 8),
                BorderBrush = selected ? Ui.Res("TextPrimaryBrush") : Brushes.Transparent,
                BorderThickness = new Thickness(selected ? 2 : 0),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(dot, name);
            dot.PointerPressed += (_, _) =>
            {
                App.Settings.AccentColor = hex;
                App.Theme.Apply();
                Save();
                Render();
            };
            swatches.Children.Add(dot);
        }

        var customHex = new TextBox
        {
            Text = App.Settings.AccentColor,
            Width = 108,
            MinHeight = 34,
            Watermark = "#RRGGBB",
            FontFamily = new FontFamily("Consolas"),
        };
        var customDot = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Background = TryBrush(App.Settings.AccentColor),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var applyCustom = Ui.Button("应用", _ =>
        {
            var hex = (customHex.Text ?? "").Trim();
            if (!hex.StartsWith('#')) hex = "#" + hex;
            if (hex.Length != 7 || !Color.TryParse(hex, out var parsed))
            {
                Toast.Show(Shell, "颜色要写成 #RRGGBB，例如 #4C9A7C", ToastKind.Error);
                return;
            }
            App.Settings.AccentColor = "#" + parsed.R.ToString("X2") + parsed.G.ToString("X2") + parsed.B.ToString("X2");
            App.Theme.Apply();
            Save();
            Render();
        }, accent: true);
        var customRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { customDot, customHex, applyCustom },
        };
        customHex.TextChanged += (_, _) => customDot.Background = TryBrush(customHex.Text);
        var accentPanel = new StackPanel { Spacing = 10, Children = { swatches, customRow } };

        // 渐变取色器：预设色板找不到想要的颜色时，直接在上面两条渐变上拖。
        var picker = new Views.Controls.GradientPicker { Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        picker.SetColor(Color.TryParse(App.Settings.AccentColor, out var accentNow) ? accentNow : Color.Parse("#6BA8F5"));
        var pickerHex = new TextBlock
        {
            Text = picker.Hex,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Ui.Res("TextSecondaryBrush"),
        };
        var pickerApply = Ui.Button("用这个颜色", _ =>
        {
            App.Settings.AccentColor = picker.Hex;
            App.Theme.Apply();
            Save();
            Render();
        }, accent: true);
        picker.ColorChanged += _ => pickerHex.Text = picker.Hex;
        var pickerLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { pickerHex, pickerApply },
        };
        accentPanel.Children.Add(picker);
        accentPanel.Children.Add(pickerLine);

        var scale = Number(App.Settings.UiScale * 100, 80, 140, 5, 110);
        scale.ValueChanged += (_, _) =>
        {
            App.Settings.UiScale = (double)(scale.Value ?? 100) / 100.0;
            Save();
        };

        _content.Children.Add(SectionCard("外观", null,
            Row("主题", null, themeBox),
            Row("强调色", null, accentPanel),
            ToggleRow("界面动效", null, App.Settings.Animations, v => { App.Settings.Animations = v; Anim.Enabled = v; Save(); }),
            Row("启动器日志", "打开日志文件夹，排查问题时用", new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    Ui.Button("打开日志", b => global::Quartzcraft.App.OpenUrl(Paths.LogsDir),
                        icon: Ui.Icon(Ico.Folder, 13)),
                    Ui.Button("打开数据目录", b => global::Quartzcraft.App.OpenUrl(Paths.DataDir),
                        icon: Ui.Icon(Ico.Library, 13)),
                },
            }),
            ToggleRow("侧边栏显示文字", null, App.Settings.ShowSidebarLabels, v => { App.Settings.ShowSidebarLabels = v; Save(); }),
            Row("界面缩放（%）", null, scale)));

        // 多语种：切换后导航与设置分组立即重建（L.LanguageChanged 已在主窗口订阅）
        _content.Children.Add(SettingsSections.LanguageSection.Build(App, Shell.ReloadCurrentPage));

        RenderWallpaper();
    }

    // ---------------------------------------------------------------- 壁纸 / 毛玻璃

    [SuppressMessage("Reliability", "CA2000", Justification = "位图所有权移交给 Image/Border 控件，由控件负责释放，外部再 Dispose 会打断绘制。")]
    private void RenderWallpaper()
    {
        var custom = !string.IsNullOrWhiteSpace(App.Settings.BackgroundPath) && File.Exists(App.Settings.BackgroundPath);
        var usingDefault = !custom;
        var hasWallpaper = custom || Ui.DefaultWallpaper is not null;

        // 预览缩略图
        Control preview;
        var previewBitmap = custom ? ImageUtil.Load(App.Settings.BackgroundPath!) : Ui.DefaultWallpaper;
        if (hasWallpaper && previewBitmap is { } bmp)
        {
            preview = new Border
            {
                Width = 220,
                Height = 124,
                CornerRadius = new CornerRadius(12),
                ClipToBounds = true,
                BorderThickness = new Thickness(1),
                BorderBrush = Ui.Res("BorderBrushSoft"),
                Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill },
            };
        }
        else
        {
            preview = new Border
            {
                Width = 220,
                Height = 124,
                CornerRadius = new CornerRadius(12),
                Background = Ui.Res("Panel2Brush"),
                BorderThickness = new Thickness(1),
                BorderBrush = Ui.Res("BorderBrushSoft"),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 6,
                    Children =
                    {
                        Ui.Icon(Ico.Image, 24, "TextMutedBrush"),
                        new TextBlock
                        {
                            Text = "未设置壁纸",
                            FontSize = 11,
                            Foreground = Ui.Res("TextMutedBrush"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                    },
                },
            };
        }

        var pick = Ui.Button("选择壁纸…", async _ =>
        {
            var file = await FilePicker.PickFileAsync(Shell, "选择壁纸图片", "图片", "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp");
            if (file is null) return;
            App.Settings.BackgroundPath = file;
            Save();
            Shell.ApplyBackdrop(true);
            Render();
            Toast.Show(this, "壁纸已应用", ToastKind.Success);
        }, accent: true, icon: Ui.Icon(Ico.Image, 14, "TextPrimaryBrush"));

        var clear = Ui.Button("恢复默认", _ =>
        {
            App.Settings.BackgroundPath = null;
            Save();
            Shell.ApplyBackdrop(true);
            Render();
            Toast.Show(this, "已恢复内置默认壁纸", ToastKind.Info);
        }, icon: Ui.Icon(Ico.Refresh, 13));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { pick, clear },
        };
        ToolTip.SetTip(clear, "丢掉自定义图片，换回内置在程序里的默认壁纸");
        if (usingDefault) clear.IsEnabled = false;

        // 明确告诉用户当前用的是哪张：内置默认 / 自己选的图片
        var currentLabel = new TextBlock
        {
            Text = usingDefault
                ? "当前：内置默认壁纸（已编译进程序，换机器也还在）"
                : "当前：自定义图片 · " + App.Settings.BackgroundPath,
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 420,
        };

        var blurText = new TextBlock
        {
            Text = $"{App.Settings.BackgroundBlur:0}",
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 34,
            TextAlignment = TextAlignment.Right,
        };
        var blur = new Slider
        {
            Minimum = 0,
            Maximum = 60,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(App.Settings.BackgroundBlur, 0, 60),
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center,
        };
        blur.ValueChanged += (_, _) =>
        {
            App.Settings.BackgroundBlur = blur.Value;
            blurText.Text = $"{blur.Value:0}";
            Save();
            // 拖动中不能重建页面：重建会把正在拖的滑块本身销毁，拖一下就断
            Shell.ApplyBackdrop(false);
        };

        var dimText = new TextBlock
        {
            Text = $"{App.Settings.BackgroundDim * 100:0}%",
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 42,
            TextAlignment = TextAlignment.Right,
        };
        var dim = new Slider
        {
            Minimum = 0,
            Maximum = 85,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(App.Settings.BackgroundDim * 100, 0, 85),
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dim.ValueChanged += (_, _) =>
        {
            App.Settings.BackgroundDim = dim.Value / 100.0;
            dimText.Text = $"{dim.Value:0}%";
            Save();
            Shell.ApplyBackdrop(false);
        };

        var opacityText = new TextBlock
        {
            Text = $"{App.Settings.PanelOpacity * 100:0}%",
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 42,
            TextAlignment = TextAlignment.Right,
        };
        var opacity = new Slider
        {
            Minimum = 15,
            Maximum = 100,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(App.Settings.PanelOpacity * 100, 15, 100),
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center,
        };
        opacity.ValueChanged += (_, _) =>
        {
            App.Settings.PanelOpacity = opacity.Value / 100.0;
            opacityText.Text = $"{opacity.Value:0}%";
            Save();
            Shell.ApplyBackdrop(false);
        };

        // 松手后统一重建一次页面：面板底色之类是建页时快照下来的，不重建就跟不上。
        // 放在 PointerReleased 而不是 ValueChanged，是为了避免拖动过程中反复销毁滑块。
        var backdropCommitted = false;
        void CommitBackdrop()
        {
            if (backdropCommitted) return;
            backdropCommitted = true;
            Dispatcher.UIThread.Post(() =>
            {
                backdropCommitted = false;
                Shell.ApplyBackdrop(true);
            }, DispatcherPriority.Background);
        }
        foreach (var slider in new[] { blur, dim, opacity })
        {
            slider.PointerReleased += (_, _) => CommitBackdrop();
            slider.PointerCaptureLost += (_, _) => CommitBackdrop();
        }

        static StackPanel SliderRow(Slider slider, TextBlock value)
            => new() { Orientation = Orientation.Horizontal, Spacing = 10, Children = { slider, value } };

        _content.Children.Add(SectionCard("壁纸", null,
            Row("桌面壁纸", null, new StackPanel { Spacing = 10, Children = { preview, buttons, currentLabel } }),
            ToggleRow("动态壁纸", null, App.Settings.DynamicWallpaper, v =>
            {
                App.Settings.DynamicWallpaper = v;
                Save();
                Shell.ApplyBackdrop(true);
            }),
            Row("背景模糊", null, SliderRow(blur, blurText)),
            Row("背景压暗", null, SliderRow(dim, dimText)),
            Row("面板不透明度", null, SliderRow(opacity, opacityText)),
            ToggleRow("系统亚克力模糊", "Windows 11 效果最好，不支持时退回自绘模糊。", App.Settings.AcrylicBlur, v =>
            {
                App.Settings.AcrylicBlur = v;
                Save();
                Shell.ApplyBackdrop(true);
            }),
            ToggleRow("最大化后等比缩放", "整个界面按比例放大。", App.Settings.LayoutScale, v =>
            {
                App.Settings.LayoutScale = v;
                Save();
                Shell.ApplyLayoutScale();
            })));
    }

    // ---------------------------------------------------------------- 启动

    private McInstance? CurrentInstance()
    {
        var name = App.Settings.SelectedInstance;
        if (!string.IsNullOrEmpty(name))
        {
            var found = App.Instances.FindByName(name!);
            if (found is not null) return found;
        }
        return App.Instances.Instances.FirstOrDefault();
    }

    private void RenderLaunch()
    {
        var advice = MemoryAdvisor.Recommend(MemoryAdvisor.CountMods(CurrentInstance()?.ContentRoot ?? ""));
        var memoryValue = App.Settings.SmartMemory ? Math.Min(advice.MemoryMb, 6144) : App.Settings.MaxMemoryMb;

        var memoryText = new TextBlock
        {
            Text = $"{memoryValue / 1024.0:0.0} GB",
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            MinWidth = 62,
        };
        var memory = new Slider
        {
            Minimum = 512,
            Maximum = 6144,
            TickFrequency = 512,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(memoryValue, 512, 6144),
            Width = 218,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var guard = false;   // 程序改滑杆时不要误判成「用户手动拖动」
        memory.ValueChanged += (_, _) =>
        {
            memoryText.Text = $"{memory.Value / 1024.0:0.0} GB";
            if (guard) return;
            App.Settings.MaxMemoryMb = (int)memory.Value;
            // 手动拖过就退出智能模式，否则拖了也会被下次启动覆盖，用户会以为滑杆坏了
            App.Settings.SmartMemory = false;
            Save();
        };

        var smartToggle = new ToggleSwitch
        {
            IsChecked = App.Settings.SmartMemory,
            OnContent = "开",
            OffContent = "关",
            VerticalAlignment = VerticalAlignment.Center,
        };
        smartToggle.IsCheckedChanged += (_, _) =>
        {
            App.Settings.SmartMemory = smartToggle.IsChecked == true;
            if (App.Settings.SmartMemory)
            {
                var a = MemoryAdvisor.Recommend(MemoryAdvisor.CountMods(CurrentInstance()?.ContentRoot ?? ""));
                guard = true;
                memory.Value = Math.Clamp(a.MemoryMb, 512, 6144);
                guard = false;
                App.Settings.MaxMemoryMb = (int)memory.Value;
                memoryText.Text = $"{memory.Value / 1024.0:0.0} GB";
            }
            Save();
        };

        var memoryRight = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        memoryRight.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { memory, memoryText },
        });
        memoryRight.Children.Add(new TextBlock
        {
            Text = advice.Reason + (App.Settings.SmartMemory ? "（当前生效）" : ""),
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var minMemory = Number(App.Settings.MinMemoryMb, 256, 6144, 256);
        minMemory.ValueChanged += (_, _) => { App.Settings.MinMemoryMb = (int)(minMemory.Value ?? 512); Save(); };

        var jvm = TextSetting(App.Settings.JvmArgs, 380);
        jvm.AcceptsReturn = true;
        jvm.Height = 76;
        jvm.TextWrapping = TextWrapping.Wrap;
        jvm.LostFocus += (_, _) => { App.Settings.JvmArgs = jvm.Text ?? ""; Save(); };

        var gameArgs = TextSetting(App.Settings.GameArgs, 380);
        gameArgs.LostFocus += (_, _) => { App.Settings.GameArgs = gameArgs.Text ?? ""; Save(); };

        var dirPanel = new StackPanel { Spacing = 6 };
        foreach (var dir in App.Settings.GameDirs.ToList())
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Width = 380 };
            line.Children.Add(new TextBlock
            {
                Text = dir,
                FontSize = 11.5,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var remove = new Button { Classes = { "icon" }, Width = 26, Height = 26, Content = Ui.Icon(Ico.Trash, 13, "DangerBrush") };
            ToolTip.SetTip(remove, "移除这个目录（不会删除文件）");
            remove.Click += (_, _) =>
            {
                App.Settings.GameDirs.Remove(dir);
                Save();
                Render();
            };
            Grid.SetColumn(remove, 1);
            line.Children.Add(remove);
            dirPanel.Children.Add(line);
        }
        var addDir = Ui.Button("添加游戏目录…", async _ =>
        {
            var dir = await FilePicker.PickFolderAsync(Shell, "选择 .minecraft 目录");
            if (dir is null) return;
            if (!App.Settings.GameDirs.Contains(dir)) App.Settings.GameDirs.Add(dir);
            if (App.Settings.GameDirs.Count == 1) { }
            Save();
            await App.Instances.ScanAsync();
            Render();
        }, icon: Ui.Icon(Ico.Plus, 14));
        dirPanel.Children.Add(addDir);

        var fixPerm = Ui.Button("修复目录权限", _ =>
        {
            var ok = 0;
            foreach (var dir in App.Settings.GameDirs.ToList())
                if (FsGuard.TryGrant(dir)) ok++;
            if (FsGuard.TryGrant(Paths.DataDir)) ok++;
            Toast.Show(this, ok > 0
                ? $"已给 {ok} 个目录补了写权限。如果还是失败，请把 Breeze Launcher 加进火绒 / 毒霸 / 360 的信任列表。"
                : "补权限没生效。请手动把启动器加入安全软件白名单，或把游戏目录换到 D 盘。",
                ok > 0 ? ToastKind.Info : ToastKind.Warning, 8000);
        }, icon: Ui.Icon(Ico.Shield, 14));
        dirPanel.Children.Add(fixPerm);

        _content.Children.Add(SectionCard("启动", null,
            Row("游戏目录", null, dirPanel),
            Row("智能分配内存", null, smartToggle),
            Row("最大内存", "上限 6.0 GB，整合包建议 4.0 ~ 6.0 GB。", memoryRight),
            Row("最小内存（MB）", null, minMemory),
            Row("JVM 参数", "每行一条，追加到自动生成的参数后。", jvm),
            Row("游戏参数", "例如 -fullscreen。", gameArgs),
            ToggleRow("全屏启动", null, App.Settings.Fullscreen, v => { App.Settings.Fullscreen = v; Save(); }),
            ToggleRow("显示游戏控制台", null, App.Settings.ShowGameConsole, v => { App.Settings.ShowGameConsole = v; Save(); }),
            ToggleRow("启动前检查文件完整性", "校验 libraries / 客户端 jar / 资源索引。", App.Settings.AutoVerifyFiles, v => { App.Settings.AutoVerifyFiles = v; Save(); }),
            ToggleRow("缺少 Java 时自动安装", "从 Adoptium 下载到启动器数据目录，不装进系统。", App.Settings.AutoCheckJava, v => { App.Settings.AutoCheckJava = v; Save(); })));

        // 世界预设：游戏模式 / 难度 / 种子 / 作弊 / 视频 / 按键，对之后新建的世界生效
        _content.Children.Add(SettingsSections.PresetSection.Build(App, Shell.ReloadCurrentPage));
    }

    // ---------------------------------------------------------------- Java

    private void RenderJava()
    {
        var list = new StackPanel { Spacing = 8, Width = 460 };
        var runtimes = App.Java.Cached;
        if (runtimes.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "还没有检测到 Java。点「重新检测」，或手动指定 java 可执行文件。",
                FontSize = 11.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17.8,   // 中文长句需要更宽松的行高
            });
        }
        foreach (var rt in runtimes)
        {
            var row = new Border { Classes = { "card2" }, Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") } };
            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock { Text = $"Java {rt.Major} · {rt.Vendor}", FontSize = 12.5, FontWeight = FontWeight.Medium });
            info.Children.Add(new TextBlock
            {
                Text = rt.Path,
                FontSize = 10.5,
                Foreground = Ui.Res("TextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 380,
            });
            ((Grid)row.Child!).Children.Add(info);
            list.Children.Add(row);
        }

        var custom = TextSetting(App.Settings.CustomJavaPath ?? "", 460, "留空则自动选择");
        custom.LostFocus += (_, _) => { App.Settings.CustomJavaPath = string.IsNullOrWhiteSpace(custom.Text) ? null : custom.Text!.Trim(); Save(); };

        var browse = Ui.Button("选择 java 可执行文件…", async _ =>
        {
            var file = await FilePicker.PickFileAsync(Shell, "选择 java", "可执行文件", "*");
            if (file is null) return;
            App.Settings.CustomJavaPath = file;
            App.Settings.AutoJava = false;
            Save();
            Render();
        }, icon: Ui.Icon(Ico.Folder, 14));

        // —— 直接下载：按主版本挑一个，从 Adoptium 拉 zip，解到数据目录下，不动系统环境
        var majorBox = new ComboBox
        {
            ItemsSource = new List<string> { "Java 8", "Java 11", "Java 16", "Java 17", "Java 21", "Java 25" },
            SelectedIndex = 4,
            Width = 130,
            MinHeight = 34,
        };
        var downloadBtn = Ui.Button("直接下载", async b =>
        {
            var majors = new[] { 8, 11, 16, 17, 21, 25 };
            var major = majors[Math.Clamp(majorBox.SelectedIndex, 0, majors.Length - 1)];
            b.IsEnabled = false;
            try
            {
                Toast.Show(this, $"开始下载 Java {major}…", ToastKind.Info, 4000);
                var path = await JavaInstaller.InstallAsync(major, m => Log.Info("Java", m));
                if (path is null)
                {
                    Toast.Show(this, $"Java {major} 下载失败，可以稍后重试或手动指定路径", ToastKind.Error, 6000);
                    return;
                }
                App.Settings.CustomJavaPath = path;
                App.Settings.AutoJava = false;
                Save();
                await App.Java.DiscoverAsync(true);
                Toast.Show(this, $"Java {major} 已就绪", ToastKind.Success);
                Render();
            }
            catch (Exception ex)
            {
                Toast.Show(this, "下载失败：" + ex.Message, ToastKind.Error, 7000);
            }
            finally { b.IsEnabled = true; }
        }, accent: true, icon: Ui.Icon(Ico.Download, 14, "TextPrimaryBrush"));

        // —— 全盘检测：扫常见安装位置 + 各盘符下的 JDK 目录，可能慢十几秒
        var scanBtn = Ui.Button("全盘检测", async b =>
        {
            b.IsEnabled = false;
            try
            {
                Toast.Show(this, "正在全盘搜索 Java，可能要十几秒…", ToastKind.Info, 5000);
                var found = await App.Java.DiscoverAsync(true, deep: true);
                Toast.Show(this, found.Count == 0
                    ? "没有在本机找到任何 Java，可以点「直接下载」装一个"
                    : $"找到 {found.Count} 个 Java 运行时", found.Count == 0 ? ToastKind.Warning : ToastKind.Success, 6000);
                Render();
            }
            catch (Exception ex)
            {
                Toast.Show(this, "检测失败：" + ex.Message, ToastKind.Error, 6000);
            }
            finally { b.IsEnabled = true; }
        }, icon: Ui.Icon(Ico.Search, 14));

        var downloadRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { majorBox, downloadBtn, scanBtn },
        };

        _content.Children.Add(SectionCard("Java 运行时", null,
            Row("已检测到的 Java", null, list),
            Row("装一个 Java", "从 Adoptium 下载，只放到启动器数据目录。", downloadRow),
            ToggleRow("自动选择 Java", null, App.Settings.AutoJava, v => { App.Settings.AutoJava = v; Save(); }),
            Row("手动指定路径", null, custom),
            Row("", null, new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    browse,
                    Ui.Button("重新检测", async _ => { await App.Java.DiscoverAsync(true); Render(); }, icon: Ui.Icon(Ico.Refresh, 14)),
                },
            })));
    }

    // ---------------------------------------------------------------- 下载

    private void RenderDownload()
    {
        var sources = new[] { ("auto", "自动（优先官方，失败换镜像）"), ("official", "仅官方"), ("mirror", "仅镜像"), ("thirdparty", "第三方镜像") };
        var sourceBox = new ComboBox
        {
            ItemsSource = sources.Select(s => s.Item2).ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(sources, s => s.Item1 == App.Settings.DownloadSource)),
            Width = 260,
            MinHeight = 34,
        };
        sourceBox.SelectionChanged += (_, _) =>
        {
            App.Settings.DownloadSource = sources[Math.Max(0, sourceBox.SelectedIndex)].Item1;
            Save();
        };

        var cfKey = TextSetting(App.Settings.CurseForgeApiKey ?? "", 380, "留空则只用 Modrinth");
        cfKey.LostFocus += (_, _) =>
        {
            var key = cfKey.Text?.Trim();
            App.Settings.CurseForgeApiKey = string.IsNullOrWhiteSpace(key) ? null : key;
            Save();
            Toast.Show(this, string.IsNullOrEmpty(App.Settings.CurseForgeApiKey) ? "已切换为仅 Modrinth" : "已保存 CurseForge Key", ToastKind.Success);
        };

        var threadText = new TextBlock
        {
            Text = App.Settings.DownloadThreads.ToString(),
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Res("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            MinWidth = 40,
        };
        var threads = new Slider
        {
            Minimum = 1,
            Maximum = 128,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(App.Settings.DownloadThreads, 1, 128),
            Width = 218,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var threadsRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { threads, threadText },
        };
        threads.ValueChanged += (_, _) =>
        {
            App.Settings.DownloadThreads = (int)threads.Value;
            threadText.Text = App.Settings.DownloadThreads.ToString();
            App.Download.Threads = App.Settings.DownloadThreads;
            Save();
        };

        var limit = Number(App.Settings.SpeedLimitMb <= 0 ? 10 : App.Settings.SpeedLimitMb, 1, 200, 1);
        limit.IsEnabled = App.Settings.EnableSpeedLimit;
        limit.ValueChanged += (_, _) => { App.Settings.SpeedLimitMb = (double)(limit.Value ?? 0); Save(); };

        _content.Children.Add(SectionCard("下载", null,
            Row("下载源", null, sourceBox),
            Row("下载源测速", "实测各源对同一文件的响应速度，帮你判断该选哪个。", BuildSpeedTestRow()),
            Row("并发线程", "默认 85；机械硬盘可降到 16–32。", threadsRight),
            ToggleRow("启用限速", null, App.Settings.EnableSpeedLimit, v =>
            {
                App.Settings.EnableSpeedLimit = v;
                limit.IsEnabled = v;
                Save();
            }),
            Row("限速（MB/s）", null, limit),
            Row("资源来源", null,
                Ui.Pill(CurseForgeService.HasKey ? "Modrinth + CurseForge 官方" : "Modrinth + CurseForge 镜像", "AccentBrush", "AccentBrushSoft")),
            Row("CurseForge API Key（可选）", "留空走社区镜像。", cfKey),
            ToggleRow("启动前自动更新资源", "只替换与当前实例兼容的最新版本，失败不拦启动。", App.Settings.AutoUpdateResources, v => { App.Settings.AutoUpdateResources = v; Save(); })));
    }

    // ---------------------------------------------------------------- 联机

    /// <summary>
    /// 「账号」分区：正版登录所需的 Azure 客户端 ID。
    ///
    /// 为什么需要用户自己填：微软要求每个应用注册自己的客户端 ID，
    /// 不能内置一个通用的（否则任何人都能冒充）。之前硬编码空串，
    /// 结果就是「正版账号不可用」而且用户完全不知道该怎么办。
    /// </summary>
    private void RenderAccount()
    {
        var box = new TextBox
        {
            Text = App.Settings.MicrosoftClientId,
            Watermark = "例如 00000000-0000-0000-0000-000000000000",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Width = 380,
        };
        box.LostFocus += (_, _) =>
        {
            var v = box.Text?.Trim() ?? "";
            if (v == App.Settings.MicrosoftClientId) return;
            App.Settings.MicrosoftClientId = v;
            Save();
        };

        var hint = new TextBlock
        {
            Text = "申请步骤：portal.azure.com → 应用注册 → 新注册 → 账户类型选「个人 Microsoft 账户」" +
                   "→ 平台选「移动和桌面应用」→ 允许公共客户端流 → 把「应用程序(客户端) ID」填到上面。" +
                   "不填也能用「离线账号」进游戏。",
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.8,   // 中文长句需要更宽松的行高
            MaxWidth = 520,
        };

        var status = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(App.Settings.MicrosoftClientId)
                ? "当前未配置 —— 正版登录不可用"
                : "已配置",
            FontSize = 11.5,
            Foreground = Ui.Res(string.IsNullOrWhiteSpace(App.Settings.MicrosoftClientId) ? "WarningBrush" : "SuccessBrush"),
        };

        _content.Children.Add(SectionCard("正版登录（微软账号）", null,
            Row("Azure 客户端 ID", "微软要求每个启动器注册自己的应用 ID。", box),
            Row("状态", null, status),
            Row("怎么申请", null, hint)));
    }

    private void RenderLink()
    {
        var name = TextSetting(App.Settings.PlayerName, 240);
        name.LostFocus += (_, _) => { App.Settings.PlayerName = name.Text?.Trim() ?? ""; Save(); };

        var version = TextSetting(App.Settings.TerracottaVersion, 160, "latest");
        version.LostFocus += (_, _) => { App.Settings.TerracottaVersion = string.IsNullOrWhiteSpace(version.Text) ? "latest" : version.Text!.Trim(); Save(); };

        var serverArgs = TextSetting(App.Settings.ServerJavaArgs, 380);
        serverArgs.LostFocus += (_, _) => { App.Settings.ServerJavaArgs = serverArgs.Text ?? ""; Save(); };

        _content.Children.Add(SectionCard("联机与服务端", null,
            ToggleRow("启用陶瓦联机", null, App.Settings.EnableTerracotta, v => { App.Settings.EnableTerracotta = v; Save(); }),
            Row("联机昵称", null, name),
            Row("陶瓦版本", "留 latest 自动取最新发布版。", version),
            Row("服务端 JVM 参数", "例如 -Xmx4G。", serverArgs),
            Row("", null, Ui.Button("打开联机页", _ => Shell.Navigate(NavKey.Link), icon: Ui.Icon(Ico.Link, 14)))));
    }

    // ---------------------------------------------------------------- 其他

    private void RenderOther()
    {
        var actions = new WrapPanel();
        actions.Children.Add(Ui.Button("导出设置…", b => _ = ExportSettingsAsync(), accent: true, icon: Ui.Icon(Ico.Upload, 14, "TextPrimaryBrush")));
        actions.Children.Add(Ui.Button("导入设置…", b => _ = ImportSettingsAsync(), icon: Ui.Icon(Ico.Download, 14)));
        actions.Children.Add(Ui.Button("打开数据目录", _ => global::Quartzcraft.App.OpenUrl(Paths.DataDir), icon: Ui.Icon(Ico.Folder, 14)));
        actions.Children.Add(Ui.Button("打开日志目录", _ => global::Quartzcraft.App.OpenUrl(Paths.LogsDir), icon: Ui.Icon(Ico.Console, 14)));
        actions.Children.Add(Ui.Button("打开缓存目录", _ => global::Quartzcraft.App.OpenUrl(Paths.CacheDir), icon: Ui.Icon(Ico.Box, 14)));

        _content.Children.Add(SectionCard("其他", null,
            Row("设置导出 / 导入", "JSON 格式，不含账号信息。", actions),
            ToggleRow("启动时检查更新", "只提示，不替换程序文件。", App.Settings.NotifyUpdate, v => { App.Settings.NotifyUpdate = v; Save(); }),
            Row("检查更新", "查 GitHub 上有没有新版本（只提示，不替换文件）。", BuildUpdateRow()),
            Row("自定义更新源", "可选。自建反代地址（如 https://gh.example.com/），留空用内置源。", BuildCustomSourceBox()),
            Row("清理缓存", "删除启动器缓存与 7 天前的旧日志/崩溃报告（不碰存档、模组、资源包）。", BuildCleanCacheRow()),
            Row("数据目录", Paths.DataDir, new TextBlock { Text = "", FontSize = 11, Foreground = Ui.Res("TextMutedBrush") })));

        // Java / 基岩版模式切换：切换后主窗口重建导航并跳到对应首页。
        _content.Children.Add(SettingsSections.EditionSection.Build(App, Shell.ApplyEditionChange));
    }

    private async Task ExportSettingsAsync()
    {
        var path = await FilePicker.SaveFileAsync(Shell, "导出设置", "breeze-settings.json", "JSON 配置", ".json");
        if (path is null) return;
        try
        {
            var payload = new
            {
                app = Paths.Brand,
                version = Paths.Version,
                exportedAt = DateTime.Now,
                settings = App.Settings,
            };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(payload, Json.Options));
            Toast.Show(this, "已导出：" + path, ToastKind.Success, 5000);
        }
        catch (Exception ex)
        {
            Toast.Show(this, "导出失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private async Task ImportSettingsAsync()
    {
        var path = await FilePicker.PickFileAsync(Shell, "导入设置", "JSON 配置", "*.json");
        if (path is null) return;
        try
        {
            var text = File.ReadAllText(path);
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("settings", out var node))
                throw new InvalidDataException("文件里没有 settings 字段，可能不是 Breeze Launcher 的设置文件");
            var imported = System.Text.Json.JsonSerializer.Deserialize<Settings>(node.GetRawText(), Json.Options)
                           ?? throw new InvalidDataException("设置内容无法解析");
            CopySettings(imported, App.Settings);
            Save();
            App.Theme.Apply();
            Toast.Show(this, "设置已导入", ToastKind.Success);
            Shell.Navigate(NavKey.Settings);
        }
        catch (Exception ex)
        {
            Toast.Show(this, "导入失败：" + ex.Message, ToastKind.Error, 6000);
        }
    }

    private static void CopySettings(Settings from, Settings to)
    {
        to.Theme = from.Theme;
        to.AccentColor = from.AccentColor;
        to.Animations = from.Animations;
        to.UiScale = from.UiScale;
        to.Language = from.Language;
        to.ShowSidebarLabels = from.ShowSidebarLabels;
        to.MaxMemoryMb = from.MaxMemoryMb;
        to.MinMemoryMb = from.MinMemoryMb;
        to.JvmArgs = from.JvmArgs;
        to.GameArgs = from.GameArgs;
        to.CustomJavaPath = from.CustomJavaPath;
        to.AutoJava = from.AutoJava;
        to.Fullscreen = from.Fullscreen;
        to.ShowGameConsole = from.ShowGameConsole;
        to.CheckGameFile = from.CheckGameFile;
        to.DownloadThreads = from.DownloadThreads;
        to.DownloadSource = from.DownloadSource;
        to.EnableSpeedLimit = from.EnableSpeedLimit;
        to.SpeedLimitMb = from.SpeedLimitMb;
        to.CurseForgeEnabled = from.CurseForgeEnabled;
        to.EnableTerracotta = from.EnableTerracotta;
        to.TerracottaVersion = from.TerracottaVersion;
        to.PlayerName = from.PlayerName;
        to.ServerJavaArgs = from.ServerJavaArgs;
        to.NotifyUpdate = from.NotifyUpdate;
        to.AutoUpdate = from.AutoUpdate;
    }

    // ---------------------------------------------------------------- 关于

    private void RenderAbout()
    {
        var stack = new StackPanel { Spacing = 10 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        head.Children.Add(new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(16),
            Background = Ui.Res("Panel2Brush"),
            Child = Ui.Icon(Ico.Cube, 28, "AccentBrush"),
        });
        var title = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "Breeze Launcher", FontSize = 20, FontWeight = FontWeight.Bold });
        title.Children.Add(new TextBlock { Text = $"v{Ui.AppVersion} · Avalonia 11 · .NET 10", FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") });
        head.Children.Add(title);
        stack.Children.Add(head);

        stack.Children.Add(new Border { Classes = { "hairline" } });
        foreach (var line in new[]
        {
            "Minecraft Java 版启动器。",
            "所有数据保存在本机，不上报任何统计。",
            "联机由第三方开源项目「陶瓦联机 Terracotta」提供（AGPL-3.0 例外条款），本项目仅以未修改的二进制启动并调用其本机接口。",
            "Minecraft 是 Mojang Studios 的商标，本项目与 Mojang 无关。",
        })
        {
            stack.Children.Add(new TextBlock { Text = line, FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        }

        var actions = new WrapPanel();
        actions.Children.Add(Ui.Button("打开数据目录", _ => global::Quartzcraft.App.OpenUrl(Paths.DataDir), icon: Ui.Icon(Ico.Folder, 14)));
        actions.Children.Add(Ui.Button("查看日志", _ => global::Quartzcraft.App.OpenUrl(Paths.LogsDir), icon: Ui.Icon(Ico.Console, 14)));
        stack.Children.Add(actions);
        _content.Children.Add(SectionCard("关于", null, stack));
    }

    private static IBrush TryBrush(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex.Trim(), out var c))
            return new SolidColorBrush(c);
        return Brushes.Transparent;
    }
}
