using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 实例图标。
///
/// 渲染规则（用户指定）：
///   · 装了加载器 → **整个图标就是该加载器的官方 logo**（Fabric 纺锤 / Forge 铁砧 /
///     NeoForge 火狐 / Quilt 拼布），不再在草方块角上叠一个小图标；
///   · 没有加载器 → 纯原版用草方块、愚人节用金块、快照用命令方块、远古用原石块。
///
/// 历史：最早是「草方块 + 右下角小徽标」，观感上像「原版打了补丁」，
/// 而不是「这是一个 Fabric 实例」。用户明确要求用加载器 logo 当整个图标。
/// </summary>
public sealed class InstanceIcon : UserControl
{
    /// <summary>图标边长。</summary>
    public double IconSize { get; }

    /// <param name="iconSize">图标边长（逻辑像素）。</param>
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

        // 有加载器 → 整个图标用加载器 logo
        var loaderLogo = loaders is { Count: > 0 } ? LoaderLogo(loaders) : null;
        if (loaderLogo is not null)
        {
            Content = new Image
            {
                Source = loaderLogo,
                Width = IconSize,
                Height = IconSize,
                Stretch = Stretch.Uniform,
            };
        }
        else
        {
            // 无加载器 → 按版本性质用方块图标
            Content = new BlockIcon
            {
                Kind = VersionIcons.ForInstance(versionId, type, loaders),
                IconSize = IconSize,
            };
        }

        Width = IconSize;
        Height = IconSize;
        IsHitTestVisible = false;
    }

    /// <summary>加载器 → 官方 logo 图片。</summary>
    internal static Bitmap? LoaderLogo(IReadOnlyList<string> loaders)
    {
        foreach (var l in loaders)
        {
            var key = (l ?? "").ToLowerInvariant();
            var asset = key switch
            {
                var s when s.Contains("neoforge") => "icons/neoforge.png",
                var s when s.Contains("quilt") => "icons/quilt.png",
                var s when s.Contains("forge") => "icons/forge.png",
                var s when s.Contains("fabric") => "icons/fabric.png",
                _ => null,
            };
            if (asset is null) continue;
            var img = Ui.Img(asset);
            if (img is not null) return img;
        }
        return null;
    }

    /// <summary>兼容旧调用点（角标版已不再使用，保留以少改代码）。</summary>
    internal static Bitmap? LoaderBadge(IReadOnlyList<string> loaders) => LoaderLogo(loaders);
}
