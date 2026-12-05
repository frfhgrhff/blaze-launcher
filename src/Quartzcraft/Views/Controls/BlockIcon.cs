using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Quartzcraft.Views.Controls;

/// <summary>方块图标种类。用真实 16×16 材质贴到等轴测立方体上，而不是手涂三块纯色。</summary>
public enum BlockIconKind
{
    Grass,
    Command,
    Cobble,
    Gold,
    Emerald,
    Diamond,
    Redstone,
}

/// <summary>
/// 小型等轴测方块图标。
///
/// 之前的实现是用三块纯色多边形「画」出来的，用户一眼就看出是手绘。
/// 现在改成把游戏里的真实 16×16 材质（Assets/tex/*.png）通过仿射变换贴到
/// 顶面 / 左面 / 右面三个平行四边形上，再叠一层固定比例的明暗，观感与游戏内方块一致。
///
/// 材质由 <see cref="Quartzcraft.Views.Ui.Img"/> 读取并缓存（同一张图只解码一次），
/// 图标可以在 16~48px 之间任意缩放。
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
        // 材质是 16×16 像素画，放大时用最近邻才不会有糊边。
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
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
        var s = Math.Min(Bounds.Width, Bounds.Height);
        if (s <= 2) return;

        var k = (s - 2) / 24.0;
        var ox = (Bounds.Width - 24 * k) / 2;
        var oy = (Bounds.Height - 24 * k) / 2;

        Point P(double x, double y) => new(ox + x * k, oy + y * k);

        // 三个面的四个角（24 单位坐标系）
        var topPoly = new[] { P(12, 2.2), P(21.8, 7.2), P(12, 12.2), P(2.2, 7.2) };
        var leftPoly = new[] { P(2.2, 7.2), P(12, 12.2), P(12, 21.8), P(2.2, 16.8) };
        var rightPoly = new[] { P(12, 12.2), P(21.8, 7.2), P(21.8, 16.8), P(12, 21.8) };

        var gTop = Polygon(topPoly);
        var gLeft = Polygon(leftPoly);
        var gRight = Polygon(rightPoly);

        var (topTex, sideTex, fallback) = Textures(Kind);
        var pen = new Pen(new SolidColorBrush(Darken(fallback, 0.55), 0.5), Math.Max(0.6, k * 0.5));

        // 顶面：单位方块 → 菱形。u=(20,0)/16, v=(10,5)/16
        DrawFace(context, topTex, fallback, Lighten(fallback, 0.18), gTop, topPoly,
            new Matrix(20.0 / 16, 0, 10.0 / 16, 5.0 / 16, 2.2, 7.2), k, ox, oy, 0.0, pen);

        // 左面：u=(10,5)/16, v=(0,10)/16
        DrawFace(context, sideTex, Darken(fallback, 0.34), Darken(fallback, 0.34), gLeft, leftPoly,
            new Matrix(10.0 / 16, 5.0 / 16, 0, 10.0 / 16, 2.2, 7.2), k, ox, oy, 0.30, pen);

        // 右面：u=(10,-5)/16, v=(0,10)/16
        DrawFace(context, sideTex, Darken(fallback, 0.18), Darken(fallback, 0.18), gRight, rightPoly,
            new Matrix(10.0 / 16, -5.0 / 16, 0, 10.0 / 16, 12, 12.2), k, ox, oy, 0.15, pen);
    }

    private static void DrawFace(
        DrawingContext ctx, Bitmap? tex, Color fill, Color borderFill, Geometry clip, Point[] poly,
        Matrix unitMap, double k, double ox, double oy, double shade, Pen pen)
    {
        // 先把单位矩阵缩放到实际像素并平移到图标原点
        var m = new Matrix(
            unitMap.M11 * k, unitMap.M12 * k,
            unitMap.M21 * k, unitMap.M22 * k,
            ox + unitMap.M31 * k, oy + unitMap.M32 * k);

        if (tex is not null)
        {
            using (ctx.PushTransform(m))
                ctx.DrawImage(tex, new Rect(0, 0, 16, 16));
        }
        else
        {
            ctx.DrawGeometry(new SolidColorBrush(fill), null, clip);
        }

        if (shade > 0)
        {
            using (ctx.PushGeometryClip(clip))
            {
                var minX = double.MaxValue; var maxX = double.MinValue;
                var minY = double.MaxValue; var maxY = double.MinValue;
                foreach (var p in poly)
                {
                    minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                    minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
                }
                ctx.FillRectangle(new SolidColorBrush(Colors.Black, shade),
                    new Rect(minX, minY, maxX - minX, maxY - minY));
            }
        }

        ctx.DrawGeometry(null, pen, clip);
    }

    private static Geometry Polygon(Point[] pts)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(pts[0], true);
            for (var i = 1; i < pts.Length; i++) c.LineTo(pts[i]);
            c.EndFigure(true);
        }
        return g;
    }

    private static (Bitmap? Top, Bitmap? Side, Color Fallback) Textures(BlockIconKind kind) => kind switch
    {
        BlockIconKind.Grass => (Tex("tex/grass_block_top.png"), Tex("tex/grass_block_side.png"), Color.Parse("#7CB342")),
        BlockIconKind.Command => (Tex("tex/command_block_front.png"), Tex("tex/command_block_side.png"), Color.Parse("#C98A4B")),
        BlockIconKind.Cobble => (Tex("tex/cobblestone.png"), Tex("tex/cobblestone.png"), Color.Parse("#8C8C8C")),
        BlockIconKind.Gold => (Tex("tex/gold_block.png"), Tex("tex/gold_block.png"), Color.Parse("#E8C33A")),
        BlockIconKind.Emerald => (null, null, Color.Parse("#3FA96B")),
        BlockIconKind.Diamond => (null, null, Color.Parse("#4FC7C9")),
        BlockIconKind.Redstone => (null, null, Color.Parse("#B8402F")),
        _ => (null, null, Color.Parse("#8B5E34")),
    };

    private static Bitmap? Tex(string relative)
    {
        try { return Quartzcraft.Views.Ui.Img(relative); }
        catch { return null; }
    }

    private static Color Lighten(Color c, double amount) => Color.FromArgb(c.A,
        (byte)Math.Min(255, c.R + (255 - c.R) * amount),
        (byte)Math.Min(255, c.G + (255 - c.G) * amount),
        (byte)Math.Min(255, c.B + (255 - c.B) * amount));

    private static Color Darken(Color c, double amount) => Color.FromArgb(c.A,
        (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));
}

/// <summary>版本 → 方块图标的判定。原版=草方块，快照=命令方块，远古=圆石；下载列表 release=草方块 / snapshot=金块。</summary>
public static class VersionIcons
{
    public static BlockIconKind ForInstance(string? versionId, string? type, IReadOnlyList<string>? loaders)
    {
        var id = (versionId ?? "").Trim().ToLowerInvariant();
        var t = (type ?? "").Trim().ToLowerInvariant();

        if (t is "old_alpha" or "old_beta") return BlockIconKind.Cobble;
        if (IsAncient(id)) return BlockIconKind.Cobble;
        if (t == "snapshot" || IsSnapshot(id)) return BlockIconKind.Command;
        return BlockIconKind.Grass;
    }

    public static BlockIconKind ForDownload(string? versionId, string? type)
    {
        var id = (versionId ?? "").Trim().ToLowerInvariant();
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t == "snapshot" || IsSnapshot(id)) return BlockIconKind.Gold;
        if (t is "old_alpha" or "old_beta" || IsAncient(id)) return BlockIconKind.Cobble;
        return BlockIconKind.Grass;
    }

    /// <summary>版本分类 → 下载列表图标：正式版草方块、快照金块、远古圆石。</summary>
    public static BlockIconKind ForDownloadKind(Services.VersionKind kind) => kind switch
    {
        Services.VersionKind.Snapshot => BlockIconKind.Gold,
        Services.VersionKind.AprilFools => BlockIconKind.Gold,
        Services.VersionKind.Ancient => BlockIconKind.Cobble,
        _ => BlockIconKind.Grass,
    };

    /// <summary>已安装实例 → 方块图标：正式版草方块、快照命令方块、远古圆石。</summary>
    public static BlockIconKind ForInstanceKind(Services.VersionKind kind) => kind switch
    {
        Services.VersionKind.Snapshot => BlockIconKind.Command,
        Services.VersionKind.AprilFools => BlockIconKind.Command,
        Services.VersionKind.Ancient => BlockIconKind.Cobble,
        _ => BlockIconKind.Grass,
    };

    private static bool IsSnapshot(string id) =>
        id.Contains("snapshot") || id.Contains("weekly") ||
        id.StartsWith("pre") || id.StartsWith("rc") ||
        (id.Length >= 5 && char.IsDigit(id[0]) && char.IsDigit(id[1]) && id[2] == 'w');

    private static bool IsAncient(string id)
    {
        if (id.Length == 0) return false;
        if (id.StartsWith("a1.") || id.StartsWith("b1.") || id.StartsWith("alpha") || id.StartsWith("beta")) return true;
        if (id.StartsWith("rd-") || id.StartsWith("inf-") || id.StartsWith("c0.") || id.StartsWith("pre-classic")) return true;
        return id.StartsWith("0.");
    }
}