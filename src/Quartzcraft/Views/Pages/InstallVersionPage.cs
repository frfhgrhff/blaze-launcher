using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Views.Pages;

/// <summary>
/// 「安装版本」整页。
///
/// 设计参考（Prism 的 SetupWizard 与 Modrinth App 的实例创建页）后确定的取舍：
///
///   · 整页不该只是「两个按钮」—— 那样很空旷，也没有利用整页的价值；
///   · 但也不该把完整向导搬进来 —— 现有 CreateInstanceDialog / ImportVersionDialog
///     已经有多步流程，重复实现会变成两套 UI 表达同一件事。
///
/// 所以这里的定位是「**选择器 + 快速入口**」：
///   · 顶部：两个入口卡片（安装新版 / 导入已有）
///   · 中部：**常用版本快速安装** —— 直接列出最新的正式版、快照和各大加载器，
///     点一个就能进入向导并预设好版本，省掉在长列表里翻找
///   · 这样整页有实质内容，同时仍然复用既有向导。
/// </summary>
public sealed class InstallVersionPage : PageBase
{
    private readonly StackPanel _quickHost = new() { Spacing = 10 };
    private readonly StackPanel _loaderHost = new() { Spacing = 10 };
    private bool _loaded;

    public InstallVersionPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        Content = Build();
    }

    public override async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        await LoadVersionsAsync();
    }

    private Control Build()
    {
        var root = new StackPanel
        {
            Spacing = 16,
            Margin = new Thickness(36, 28, 36, 36),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // ---------- 标题 ----------
        var head = new StackPanel { Spacing = 4 };
        head.Children.Add(new TextBlock
        {
            Text = "安装游戏版本",
            FontSize = 21,
            FontWeight = FontWeight.SemiBold,
        });
        head.Children.Add(new TextBlock
        {
            Text = "选择一种方式开始。下载器会自动补齐客户端、库文件与资源。",
            FontSize = 12.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 32.6,   // 中文长句需要更宽松的行高
        });
        // 标题区包卡片：直接放壁纸上时副标题几乎读不清
        root.Children.Add(Ui.Card(head, "14"));

        // ---------- 两个入口 ----------
        var entries = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
        };
        entries.Children.Add(EntryCard(
            Ico.Download, "安装新版本",
            "从 Mojang 官方源下载任意版本，可选 Fabric / Forge / NeoForge / Quilt 加载器。",
            "打开安装向导", accent: true,
            async () =>
            {
                if (TopLevel.GetTopLevel(this) is not Window owner) return;
                var dialog = new Views.Dialogs.CreateInstanceDialog(App);
                await dialog.ShowDialog(owner);
                if (dialog.Outcome is { } outcome)
                {
                    await App.Instances.ScanAsync();
                    Toast.Show(Shell, $"已安装 {outcome.InstalledId}", ToastKind.Success);
                    Shell.Navigate(NavKey.Instances);
                }
            }));

        entries.Children.Add(EntryCard(
            Ico.Folder, "导入已有版本",
            "支持选 Versions 目录、单个版本文件夹，以及 Modrinth 的 .mrpack 整合包。",
            "选择来源", accent: false,
            async () =>
            {
                if (TopLevel.GetTopLevel(this) is not Window owner) return;
                var imported = await Views.Dialogs.AddGameDialog.ShowAndRunAsync(owner, App);
                if (imported is null) return;
                await App.Instances.ScanAsync();
                App.Settings.SelectedInstance = imported.Name;
                App.Settings.Save();
                Toast.Show(Shell, $"已添加 {imported.DisplayName ?? imported.Name}", ToastKind.Success);
                Shell.Navigate(NavKey.Instances);
            }));
        root.Children.Add(entries);

        // ---------- 常用版本 ----------
        root.Children.Add(Ui.Card(SectionHead("常用版本", "点一下直接进入向导，版本已预设好。"), "12"));
        root.Children.Add(_quickHost);

        // ---------- 加载器 ----------
        root.Children.Add(Ui.Card(SectionHead("装加载器", "基于最新正式版，一步装好加载器。"), "12"));
        root.Children.Add(_loaderHost);

        return new ScrollViewer
        {
            Content = root,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private static Control SectionHead(string title, string hint)
    {
        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
        });
        stack.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });
        return stack;
    }

    /// <summary>加载版本清单，渲染「常用版本」与「加载器」。</summary>
    private async Task LoadVersionsAsync()
    {
        try
        {
            var manifest = await App.Game.LoadManifestAsync();
            var versions = manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>();

            var latestRelease = manifest.Latest?.Release;
            var latestSnapshot = manifest.Latest?.Snapshot;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _quickHost.Children.Clear();
                var wrap = new WrapPanel();

                if (!string.IsNullOrWhiteSpace(latestRelease))
                    wrap.Children.Add(QuickChip($"最新正式版 {latestRelease}", latestRelease, highlight: true));

                if (!string.IsNullOrWhiteSpace(latestSnapshot))
                    wrap.Children.Add(QuickChip($"最新快照 {latestSnapshot}", latestSnapshot, highlight: false));

                var recent = versions
                    .Where(v => v.Type == "release")
                    .Select(v => v.Id)
                    .Where(id => id != latestRelease)
                    .Take(4)
                    .ToList();

                foreach (var id in recent)
                    wrap.Children.Add(QuickChip(id, id, highlight: false));

                _quickHost.Children.Add(wrap.Children.Count > 0
                    ? wrap
                    : new TextBlock
                    {
                        Text = "版本清单暂时取不到（网络问题）。可以在向导里手动选择。",
                        FontSize = 11.5,
                        Foreground = Ui.Res("TextMutedBrush"),
                    });

                // ---- 加载器 ----
                _loaderHost.Children.Clear();
                var loaderWrap = new WrapPanel();
                var baseVersion = latestRelease ?? "1.21.1";

                foreach (var (loader, label, iconAsset) in new[]
                {
                    ("fabric", "Fabric", "icons/fabric.png"),
                    ("forge", "Forge", "icons/forge.png"),
                    ("neoforge", "NeoForge", "icons/neoforge.png"),
                    ("quilt", "Quilt", "icons/quilt.png"),
                })
                {
                    loaderWrap.Children.Add(LoaderChip(loader, label, iconAsset, baseVersion));
                }
                _loaderHost.Children.Add(loaderWrap);
            });
        }
        catch (Exception ex)
        {
            Quartzcraft.Core.Log.Warn("Install", "加载版本清单失败：" + ex.Message);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _quickHost.Children.Clear();
                _quickHost.Children.Add(new TextBlock
                {
                    Text = "版本清单加载失败：" + ex.Message,
                    FontSize = 11.5,
                    Foreground = Ui.Res("DangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17.8,   // 中文长句需要更宽松的行高
                });
            });
        }
    }

    private Control QuickChip(string label, string versionId, bool highlight)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            Foreground = Ui.Res(highlight ? "AccentBrush" : "TextPrimaryBrush"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = "点击安装",
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var card = new Border
        {
            Classes = { "card2", "hovercard" },
            Padding = new Thickness(14, 10),
            Margin = new Thickness(0, 0, 8, 8),
            Child = stack,
            Cursor = new Cursor(StandardCursorType.Hand),
            MinWidth = 132,
            Background = Ui.Res(highlight ? "AccentBrushSofter" : "Panel2Brush"),
        };
        card.PointerPressed += async (_, _) =>
        {
            try { await OpenWizardAsync(versionId); }
            catch (Exception ex) { Toast.Show(Shell, "打开失败：" + ex.Message, ToastKind.Error, 4000); }
        };
        return card;
    }

    private Control LoaderChip(string loader, string label, string iconAsset, string baseVersion)
    {
        var stack = new StackPanel { Spacing = 4 };
        var badge = Ui.Img(iconAsset);
        if (badge is not null)
            stack.Children.Add(new Image
            {
                Source = badge,
                Width = 22,
                Height = 22,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeight.Medium,
        });
        stack.Children.Add(new TextBlock
        {
            Text = baseVersion,
            FontSize = 10.5,
            Foreground = Ui.Res("TextMutedBrush"),
        });

        var card = new Border
        {
            Classes = { "card2", "hovercard" },
            Padding = new Thickness(14, 10),
            Margin = new Thickness(0, 0, 8, 8),
            Child = stack,
            Cursor = new Cursor(StandardCursorType.Hand),
            MinWidth = 108,
        };
        card.PointerPressed += async (_, _) =>
        {
            try { await OpenWizardAsync(baseVersion); }
            catch (Exception ex) { Toast.Show(Shell, "打开失败：" + ex.Message, ToastKind.Error, 4000); }
        };
        return card;
    }

    private async Task OpenWizardAsync(string versionId)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new Views.Dialogs.CreateInstanceDialog(App)
        {
            PresetVersion = versionId,
        };
        await dialog.ShowDialog(owner);

        if (dialog.Outcome is { } outcome)
        {
            await App.Instances.ScanAsync();
            Toast.Show(Shell, $"已安装 {outcome.InstalledId}", ToastKind.Success);
            Shell.Navigate(NavKey.Instances);
        }
    }

    private Control EntryCard(
        string icon, string title, string desc, string action,
        bool accent, Func<Task> onClick)
    {
        var stack = new StackPanel { Spacing = 12 };

        stack.Children.Add(new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res(accent ? "AccentBrushSoft" : "Panel2Brush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Ui.Icon(icon, 21, accent ? "AccentBrush" : "TextSecondaryBrush"),
        });

        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
        });

        stack.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 36,
            LineHeight = 17,
        });

        stack.Children.Add(Ui.Button(action, async b =>
        {
            b.IsEnabled = false;
            try { await onClick(); }
            catch (Exception ex) { Toast.Show(Shell, "操作失败：" + ex.Message, ToastKind.Error, 5000); }
            finally { b.IsEnabled = true; }
        }, accent: accent, icon: Ui.Icon(accent ? Ico.Download : Ico.Folder, 13,
            accent ? "TextPrimaryBrush" : "TextSecondaryBrush")));

        return new Border
        {
            Classes = { "card" },
            MinWidth = 340,
            Padding = new Thickness(18, 16),
            Child = stack,
        };
    }
}
