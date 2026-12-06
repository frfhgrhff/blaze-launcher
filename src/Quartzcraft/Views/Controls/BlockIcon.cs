using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Quartzcraft.Views.Controls;

/// <summary>方块图标种类。</summary>
public enum BlockIconKind
{
    /// <summary>纯原版（草方块）。只有「没有加载器」的正式版实例才是这个图标。</summary>
    Grass,
    /// <summary>快照（命令方块）。</summary>
    Command,
    /// <summary>远古版（原石块）。</summary>
    Cobble,
    /// <summary>金块：愚人节版本 / 下载列表里的快照。</summary>
    Gold,
    /// <summary>装了 Fabric / Forge / NeoForge / Quilt 等加载器（界面会叠加加载器图标）。</summary>
    Modded,
    Emerald,
    Diamond,
    Redstone,
}

/// <summary>
/// 方块图标。
///
/// 历史：最早手涂三块纯色（一眼假）；后来改成把 16×16 原始材质做仿射变换贴三面，
/// 但草方块的顶面/侧面接缝、明暗比例都不对，观感仍然别扭。
///
/// 现在直接用 Minecraft Wiki 的官方等轴测渲染图（300×300 PNG，Assets/icons/ver-*.png）：
///   · 光影、透视、边缘都是官方渲染，与游戏内一致；
///   · 高质量插值缩放，16~64px 都清晰；
///   · 不再自己算仿射矩阵，也就不会出现「草方块贴图不正常」。
///
/// 图片缺失时才回落到几何绘制，避免离线时整块空白。
/// </summary>
public sealed class BlockIcon : Control
{
    public static readonly StyledProperty<BlockIconKind> KindProperty =
        AvaloniaProperty.Register<BlockIcon, BlockIconKind>(nameof(Kind), BlockIconKind.Grass);

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<BlockIcon, double>(nameof(IconSize), 24.0);

    public BlockIconKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    static BlockIcon()
    {
        AffectsRender<BlockIcon>(KindProperty, IconSizeProperty);
        AffectsMeasure<BlockIcon>(IconSizeProperty);
    }

    public BlockIcon()
    {
        IsHitTestVisible = false;
        Width = Height = 24;
        // 素材本身是高分辨率渲染图，用高质量插值缩放（最近邻会毛边）。
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Math.Max(8, IconSize);
        return new Size(s, s);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IconSizeProperty)
        {
            var s = Math.Max(8, IconSize);
            Width = s;
            Height = s;
        }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        var s = Math.Min(w, h);
        if (s <= 2) return;

        var (asset, fallbackColor) = AssetFor(Kind);
        if (asset is not null)
        {
            // 官方渲染图是正方形，等比铺满控件
            var dest = new Rect((w - s) / 2, (h - s) / 2, s, s);
            context.DrawImage(asset, new Rect(asset.Size), dest);
            return;
        }

        DrawFallback(context, s, fallbackColor);
    }

    /// <summary>图标对应的等轴测渲染图。</summary>
    private static (Bitmap? Asset, Color Fallback) AssetFor(BlockIconKind kind) => kind switch
    {
        BlockIconKind.Grass => (Ui.Img("icons/ver-vanilla.png"), Color.Parse("#7CB342")),
        BlockIconKind.Command => (Ui.Img("icons/ver-snapshot.png"), Color.Parse("#C98A4B")),
        BlockIconKind.Cobble => (Ui.Img("icons/ver-old.png"), Color.Parse("#8C8C8C")),
        BlockIconKind.Gold => (Ui.Img("icons/ver-april.png"), Color.Parse("#E8C33A")),
        // 装了加载器的实例：草方块打底，调用方在右侧叠加加载器图标
        BlockIconKind.Modded => (Ui.Img("icons/ver-vanilla.png"), Color.Parse("#7CB342")),
        BlockIconKind.Emerald => (null, Color.Parse("#3FA96B")),
        BlockIconKind.Diamond => (null, Color.Parse("#4FC7C9")),
        BlockIconKind.Redstone => (null, Color.Parse("#B8402F")),
        _ => (null, Color.Parse("#8B5E34")),
    };

    /// <summary>图片不可用时的几何兜底。只在资源缺失时出现。</summary>
    private static void DrawFallback(DrawingContext ctx, double s, Color baseColor)
    {
        var k = s / 24.0;
        double ox = 0, oy = 0;
        Point P(double x, double y) => new(ox + x * k, oy + y * k);

        var top = Polygon(new[] { P(12, 2.2), P(21.8, 7.2), P(12, 12.2), P(2.2, 7.2) });
        var left = Polygon(new[] { P(2.2, 7.2), P(12, 12.2), P(12, 21.8), P(2.2, 16.8) });
        var right = Polygon(new[] { P(12, 12.2), P(21.8, 7.2), P(21.8, 16.8), P(12, 21.8) });

        var pen = new Pen(new SolidColorBrush(Darken(baseColor, 0.5), 0.6), Math.Max(0.6, k * 0.4));
        ctx.DrawGeometry(new SolidColorBrush(Lighten(baseColor, 0.18)), pen, top);
        ctx.DrawGeometry(new SolidColorBrush(Darken(baseColor, 0.34)), pen, left);
        ctx.DrawGeometry(new SolidColorBrush(Darken(baseColor, 0.16)), pen, right);
    }

    private static Geometry Polygon(IReadOnlyList<Point> pts)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(pts[0], true);
            for (var i = 1; i < pts.Count; i++) c.LineTo(pts[i]);
            c.EndFigure(true);
        }
        return g;
    }

    private static Color Lighten(Color c, double amount) => Color.FromArgb(c.A,
        (byte)Math.Min(255, c.R + (255 - c.R) * amount),
        (byte)Math.Min(255, c.G + (255 - c.G) * amount),
        (byte)Math.Min(255, c.B + (255 - c.B) * amount));

    private static Color Darken(Color c, double amount) => Color.FromArgb(c.A,
        (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));
}

/// <summary>
/// 版本 → 方块图标的判定。
///
/// 约定（用户指定）：
///   · 草方块   = 纯原版（**必须没有任何加载器**）
///   · 金块     = 愚人节版本
///   · 命令方块 = 快照
///   · 原石块   = 远古版
///
/// 历史 bug：原来的 ForInstance 完全不看 loaders 参数，装了 Fabric 的实例也被判成
/// 「纯原版」贴上草方块。现在只要有加载器就不走草方块分支。
/// </summary>
public static class VersionIcons
{
    /// <summary>已安装实例的图标。</summary>
    public static BlockIconKind ForInstance(string? versionId, string? type, IReadOnlyList<string>? loaders)
    {
        var id = (versionId ?? "").Trim().ToLowerInvariant();
        var t = (type ?? "").Trim().ToLowerInvariant();

        // 1) 版本性质优先：远古 / 快照 / 愚人节
        if (t is "old_alpha" or "old_beta") return BlockIconKind.Cobble;
        if (IsAncient(id)) return BlockIconKind.Cobble;
        if (IsAprilFools(id)) return BlockIconKind.Gold;
        if (t == "snapshot" || IsSnapshot(id)) return BlockIconKind.Command;

        // 2) 有加载器 → 不是「纯原版」
        if (loaders is { Count: > 0 }) return BlockIconKind.Modded;

        // 3) 剩下的才是纯原版
        return BlockIconKind.Grass;
    }

    /// <summary>下载列表的图标：正式版草方块、快照/愚人节金块、远古圆石。</summary>
    public static BlockIconKind ForDownload(string? versionId, string? type)
    {
        var id = (versionId ?? "").Trim().ToLowerInvariant();
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t is "old_alpha" or "old_beta" || IsAncient(id)) return BlockIconKind.Cobble;
        if (IsAprilFools(id)) return BlockIconKind.Gold;
        if (t == "snapshot" || IsSnapshot(id)) return BlockIconKind.Gold;
        return BlockIconKind.Grass;
    }

    public static BlockIconKind ForDownloadKind(Services.VersionKind kind) => kind switch
    {
        Services.VersionKind.Snapshot => BlockIconKind.Gold,
        Services.VersionKind.AprilFools => BlockIconKind.Gold,
        Services.VersionKind.Ancient => BlockIconKind.Cobble,
        _ => BlockIconKind.Grass,
    };

    public static BlockIconKind ForInstanceKind(Services.VersionKind kind) => kind switch
    {
        Services.VersionKind.Snapshot => BlockIconKind.Command,
        Services.VersionKind.AprilFools => BlockIconKind.Gold,
        Services.VersionKind.Ancient => BlockIconKind.Cobble,
        _ => BlockIconKind.Grass,
    };

    private static bool IsSnapshot(string id) =>
        id.Contains("snapshot") || id.Contains("weekly") ||
        id.StartsWith("pre") || id.StartsWith("rc") ||
        (id.Length >= 5 && char.IsDigit(id[0]) && char.IsDigit(id[1]) && id[2] == 'w');

    private static bool IsAprilFools(string id)
    {
        string[] known =
        {
            "2.0", "15w14a", "1.rv-pre1", "3d shareware v1.34", "20w14infinite",
            "22w13oneblockatatime", "23w13a_or_b", "24w14potato", "25w14craftmine",
        };
        foreach (var k in known)
            if (id.Equals(k, StringComparison.OrdinalIgnoreCase)) return true;
        return id.Contains("oneblockatatime") || id.Contains("potato")
               || id.Contains("craftmine") || id.Contains("shareware");
    }

    private static bool IsAncient(string id)
    {
        if (id.Length == 0) return false;
        if (id.StartsWith("a1.") || id.StartsWith("b1.") || id.StartsWith("alpha") || id.StartsWith("beta")) return true;
        if (id.StartsWith("rd-") || id.StartsWith("inf-") || id.StartsWith("c0.") || id.StartsWith("pre-classic")) return true;
        return id.StartsWith("0.");
    }
}