using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Services.Skin;
using Quartzcraft.Views.Controls;
using Quartzcraft.Views.Dialogs;

namespace Quartzcraft.Views.Pages;

/// <summary>皮肤：3D 预览 + 本地皮肤列表 + 导入 / 使用。</summary>
public sealed class SkinPage : PageBase
{
    private readonly SkinPreview3D _preview = new() { Width = 300, Height = 380 };
    private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeight.Bold };
    private readonly TextBlock _subtitle = new() { FontSize = 11.5, Foreground = Ui.Res("TextMutedBrush") };
    private readonly WrapPanel _grid = new() { ItemWidth = double.NaN };

    private SkinEntry? _selected;

    public SkinPage(AppServices app, MainWindow shell) : base(app, shell)
    {
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock { Text = "皮肤", FontSize = 20, FontWeight = FontWeight.Bold });
        header.Children.Add(new TextBlock
        {
            Text = "拖动可以旋转。所选皮肤会体现在左上角账号头像上，也会写进启动参数供支持皮肤的模组读取。",
            FontSize = 12,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        // 预览区
        var previewCard = new Border
        {
            Classes = { "card2" },
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    _preview,
                    new StackPanel { Spacing = 2, Children = { _title, _subtitle } },
                },
            },
        };
        _preview.HorizontalAlignment = HorizontalAlignment.Center;
        // 卡片按内容高度（预览 + 名字），不要被 Grid 拉成整页高，否则下面会空出一大块
        previewCard.VerticalAlignment = VerticalAlignment.Top;

        // 右侧列表
        var right = new DockPanel { Margin = new Thickness(16, 0, 0, 0) };

        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
        };
        var import = new Button { Classes = { "primary" }, Content = "导入皮肤…", Padding = new Thickness(13, 7) };
        import.Click += async (_, _) => await ImportAsync();
        tools.Children.Add(import);

        var use = new Button { Classes = { "ghost" }, Content = "使用这个皮肤", Padding = new Thickness(13, 7) };
        use.Click += (_, _) => ApplySelected();
        tools.Children.Add(use);

        var edit = new Button { Classes = { "ghost" }, Content = "像素编辑", Padding = new Thickness(13, 7) };
        edit.Click += async (_, _) =>
        {
            var target = _selected ?? App.Skins.Active ?? App.Skins.Entries.FirstOrDefault();
            if (target is null) return;
            if (await SkinEditorDialog.ShowAsync(Shell, App, target))
            {
                RenderList();
                Toast.Show(this, "新皮肤已加入列表，点「使用这个皮肤」即可切换", ToastKind.Success, 5000);
            }
        };
        tools.Children.Add(edit);

        // 离线账号想让皮肤真的在游戏里生效，必须靠资源包替换默认纹理。
        // 这个按钮把当前选中的皮肤打包成资源包，丢进当前实例的 resourcepacks。
        var toPack = new Button
        {
            Classes = { "accent" },
            Padding = new Thickness(13, 7),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Ui.Icon(Ico.Layers, 14, "TextPrimaryBrush"),
                    new TextBlock { Text = "生成离线皮肤包", FontSize = 12.5, Foreground = Brushes.White },
                },
            },
        };
        ToolTip.SetTip(toPack, "把当前皮肤打包成资源包，放进选中实例的 resourcepacks，离线也能显示");
        toPack.Click += async (_, _) => await CreateOfflinePackAsync();
        tools.Children.Add(toPack);

        var reset = new Button { Classes = { "ghost" }, Content = "恢复默认", Padding = new Thickness(13, 7) };
        reset.Click += (_, _) =>
        {
            App.Skins.ResetToDefault();
            Shell.RefreshAccounts();
            Toast.Show(this, "已恢复默认皮肤", ToastKind.Info);
            RenderList();
        };
        tools.Children.Add(reset);

        DockPanel.SetDock(tools, Dock.Top);
        right.Children.Add(tools);

        var scroll = new ScrollViewer
        {
            Content = _grid,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        right.Children.Add(scroll);

        // 说明皮肤是从哪来的，省得用户到处找 CustomSkinLoader 的目录
        var localDirs = App.Skins.Entries
            .Where(e => e.Source == "本地皮肤")
            .Select(e => System.IO.Path.GetDirectoryName(e.Path) ?? "")
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hint = new TextBlock
        {
            Text = localDirs.Count > 0
                ? "已在 CustomSkinLoader 里找到皮肤：" + localDirs[0]
                : "提示：把 64×64 的 PNG 放进 CustomSkinLoader/LocalSkin/Skins 就会被自动识别；也可以直接点「导入皮肤」。",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 8, 0),
        };
        DockPanel.SetDock(hint, Dock.Bottom);
        // DockPanel 是按加入顺序分配空间的：先 Bottom 再放那个自适应的 ScrollViewer，
        // 否则 hint 会被挤到没有剩余空间的位置，跑到列表右边去
        right.Children.Insert(1, hint);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
        };
        body.Children.Add(previewCard);
        Grid.SetColumn(right, 1);
        body.Children.Add(right);

        var root = new DockPanel { Margin = new Thickness(22, 8, 22, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(body);
        Content = root;
    }

    public override Task LoadAsync()
    {
        RenderList();
        return Task.CompletedTask;
    }

    private void RenderList()
    {
        _grid.Children.Clear();
        foreach (var entry in App.Skins.Entries)
            _grid.Children.Add(BuildCard(entry));

        _grid.Children.Add(BuildAddCard());

        var active = App.Skins.Active;
        Select(active ?? App.Skins.Entries.FirstOrDefault());
    }

    private void Select(SkinEntry? entry)
    {
        if (entry is null) return;
        _selected = entry;
        var img = App.Skins.Load(entry);
        _preview.SetSkin(img);
        _title.Text = entry.Name;
        _subtitle.Text = img is null
            ? "这张图读不出来，可能不是皮肤文件。"
            : $"{entry.Source} · {img.Width}×{img.Height}{(img.HasOverlay ? " · 含第二层" : "")}";

        foreach (var child in _grid.Children.OfType<Border>())
        {
            if (child.Tag is not SkinEntry e) continue;
            var on = e == entry;
            child.BorderBrush = on ? Ui.Res("AccentBrush") : Ui.Res("BorderBrushSoft");
            child.BorderThickness = new Thickness(on ? 2 : 1);
        }
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "位图所有权移交给 Image/Border 控件，由控件负责释放，外部再 Dispose 会打断绘制。")]
    private Control BuildCard(SkinEntry entry)
    {
        var skin = App.Skins.Load(entry);
        var avatar = skin is null ? null : SkinAvatar.Avatar(skin, 64);

        var stack = new StackPanel { Spacing = 6 };
        if (avatar is not null)
        {
            var im = new Image { Source = avatar, Width = 62, Height = 62, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(im, BitmapInterpolationMode.None);
            stack.Children.Add(im);
        }
        stack.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 11,
            MaxWidth = 62,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        var card = new Border
        {
            Width = 86,
            Padding = new Thickness(10, 10),
            Margin = new Thickness(0, 0, 8, 8),
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("Panel2Brush"),
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Tag = entry,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Child = stack,
        };

        card.PointerPressed += (_, _) => Select(entry);
        card.DoubleTapped += (_, _) => { Select(entry); ApplySelected(); };
        return card;
    }

    private Control BuildAddCard()
    {
        var stack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = "+",
            FontSize = 26,
            FontWeight = FontWeight.Light,
            Foreground = Ui.Res("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "导入",
            FontSize = 11,
            Foreground = Ui.Res("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        var card = new Border
        {
            Width = 86,
            Height = 108,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 8, 8),
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            BorderBrush = Ui.Res("BorderBrushSoft"),
            BorderThickness = new Thickness(1),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Child = stack,
        };
        card.PointerPressed += async (_, _) => await ImportAsync();
        return card;
    }

    private async Task ImportAsync()
    {
        var file = await FilePicker.PickFileAsync(Shell, "选择皮肤文件", "皮肤图片", "*.png");
        if (string.IsNullOrWhiteSpace(file)) return;

        var entry = App.Skins.Import(file);
        if (entry is null)
        {
            Toast.Show(this, "这不是有效的皮肤文件（需要 64×64 或 64×32 的 PNG）", ToastKind.Error, 6000);
            return;
        }
        RenderList();
        Select(entry);
        Toast.Show(this, $"已导入 {entry.Name}", ToastKind.Success);
    }

    private void ApplySelected()
    {
        if (_selected is null) return;
        App.Skins.SetActive(_selected);
        Shell.RefreshAccounts();
        Toast.Show(this, $"已切换到 {_selected.Name}", ToastKind.Success);
        RenderList();
    }

    /// <summary>
    /// 把当前选中的皮肤打包成「离线皮肤资源包」，写进当前实例的 resourcepacks。
    ///
    /// 为什么需要这一步：离线账号没有服务端皮肤，启动器里选好的皮肤只是本机展示。
    /// 只有把皮肤做成资源包替换默认玩家纹理，游戏里才真的看得到。
    /// </summary>
    private async Task CreateOfflinePackAsync()
    {
        var skin = _selected ?? App.Skins.Active ?? App.Skins.Entries.FirstOrDefault();
        if (skin is null)
        {
            Toast.Show(this, "先导入一张皮肤再生成资源包", ToastKind.Warning, 5000);
            return;
        }

        var instance = App.Instances.Instances
            .FirstOrDefault(i => i.Name == App.Settings.SelectedInstance)
            ?? App.Instances.Instances.FirstOrDefault();
        if (instance is null)
        {
            Toast.Show(this, "还没有实例。先建一个游戏版本，皮肤包才有地方放。", ToastKind.Warning, 6000);
            return;
        }

        try
        {
            var packFormat = OfflineSkinPack.GuessPackFormat(instance.VersionId);
            var path = await OfflineSkinPack.CreateAsync(instance, skin.Path,
                OfflineSkinPack.SuggestedName, packFormat);

            Toast.Show(this,
                $"已生成离线皮肤包：{System.IO.Path.GetFileName(path)}\n" +
                $"放进「{instance.DisplayName ?? instance.Name}」的 resourcepacks。\n" +
                "进游戏后到「选项 → 资源包」里启用它，皮肤就会生效。",
                ToastKind.Success, 9000);
            Log.Info("Skin", $"离线皮肤包已写入 {path}");
        }
        catch (Exception ex)
        {
            Toast.Show(this, "生成失败：" + ex.Message, ToastKind.Error, 7000);
            Log.Warn("Skin", "生成离线皮肤包失败：" + ex.Message);
        }
    }
}
