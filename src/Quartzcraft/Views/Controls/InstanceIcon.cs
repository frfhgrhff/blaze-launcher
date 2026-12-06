using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 实例图标：方块底图 + 加载器角标。
///
/// 为什么单独做一个控件：
///   「装了 Fabric 的实例看起来还是纯原版」这个问题的根源不是数据错，而是**渲染不统一**——
///   实例库总览卡片自己叠了加载器徽标，侧边栏快捷入口却只画了方块图标，
///   于是同一个实例在两处长得不一样。
///
/// 现在把「方块 + 角标」的逻辑收敛到这里，任何需要展示实例的地方都用它，
/// 就不可能再出现「这里显示了加载器、那里没显示」。
///
/// 约定（用户指定）：草方块＝纯原版、金块＝愚人节、命令方块＝快照、原石块＝远古版；
/// 只要实例带加载器，就一定在右下角叠一个对应加载器的图标。
/// </summary>
public sealed class InstanceIcon : UserControl
{
    private readonly Grid _root;
    private readonly BlockIcon _block;
    private Control? _badge;

    /// <summary>方块图标边长。</summary>
    public double IconSize { get; }

    /// <param name="iconSize">方块图标边长（逻辑像素）。</param>
    /// <param name="versionId">Minecraft 版本号，用于判定版本性质。</param>
    /// <param name="type">版本类型（release / snapshot / old_beta …）。</param>
    /// <param name="loaders">已安装的加载器（Fabric 0.19.3 等）。</param>
    public InstanceIcon(
        double iconSize,
        string? versionId,
        string? type,
        IReadOnlyList<string>? loaders)
    {
        IconSize = Math.Max(12, iconSize);

        var kind = VersionIcons.ForInstance(versionId, type, loaders);

        _block = new BlockIcon
        {
            Kind = kind,
            IconSize = IconSize,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };

        _root = new Grid { Width = IconSize, Height = IconSize };
        _root.Children.Add(_block);

        // 有加载器就叠角标。角标大小随图标尺寸缩放，小图标下不至于糊成一团。
        if (loaders is { Count: > 0 })
        {
            var badgeBmp = LoaderBadge(loaders);
            if (badgeBmp is not null)
            {
                var badgeSize = Math.Max(10, Math.Round(IconSize * 0.46));
                var ring = new Border
                {
                    Width = badgeSize,
                    Height = badgeSize,
                    CornerRadius = new CornerRadius(badgeSize / 2),
                    Background = Ui.Res("PanelBrush"),
                    BorderBrush = Ui.Res("BorderBrushSoft"),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Child = new Image
                    {
                        Source = badgeBmp,
                        Stretch = Stretch.Uniform,
                        Margin = new Thickness(badgeSize * 0.14),
                    },
                };
                _badge = ring;
                _root.Children.Add(ring);
            }
        }

        Width = IconSize;
        Height = IconSize;
        Content = _root;
        IsHitTestVisible = false;
    }

    /// <summary>加载器 → 角标图片。</summary>
    internal static Bitmap? LoaderBadge(IReadOnlyList<string> loaders)
    {
        foreach (var l in loaders)
        {
            var key = (l ?? "").ToLowerInvariant();
            var asset = key switch
            {
                var s when s.Contains("fabric") => "icons/fabric.png",
                var s when s.Contains("quilt") => "icons/quilt.png",
                var s when s.Contains("neoforge") => "icons/neoforge.png",
                var s when s.Contains("forge") => "icons/forge.png",
                _ => null,
            };
            if (asset is null) continue;
            var img = Ui.Img(asset);
            if (img is not null) return img;
        }
        return null;
    }
}