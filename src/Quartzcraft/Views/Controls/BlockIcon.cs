using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Quartzcraft.Views.Controls;

/// <summary>方块图标种类。用等轴测立方体绘制，避免「扁平色块」——三面明暗差让图标有正常体积比例。</summary>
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
/// 小型等轴测方块图标（草方块 / 命令方块 / 圆石 / 金块…）。
///
/// 之所以自己用 DrawingContext 画而不塞 PNG：图标要在 16~40px 之间任意缩放，
/// 位图会糊；而且版本类型（原版 / 快照 / 远古）需要换配色，矢量只要换一组颜色。
/// 每个面按固定比例明暗着色（顶面最亮、左面最暗、右面居中），再加一层确定性的
/// 像素噪点，观感接近游戏里的方块而不是纯色六边形。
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

        // 24 单位坐标系 → 实际像素；留一点边距，描边不会被裁掉。
        var k = (s - 2) / 24.0;
        var ox = (Bounds.Width - 24 * k) / 2;
        var oy = (Bounds.Height - 24 * k) / 2;

        Point P(double x, double y) => new(ox + x * k, oy + y * k);

        var top = new[]
        {
            P(12, 2.2), P(21.8, 7.2), P(12, 12.2), P(2.2, 7.2),
        };
        var left = new[]
        {
            P(2.2, 7.2), P(12, 12.2), P(12, 21.8), P(2.2, 16.8),
        };
        var right = new[]
        {
            P(12, 12.2), P(21.8, 7.2), P(21.8, 16.8), P(12, 21.8),
        };

        var (baseColor, hasGrassStrip) = Palette(Kind);
        var topColor = Lighten(baseColor, 0.18);
        var leftColor = Darken(baseColor, 0.34);
        var rightColor = Darken(baseColor, 0.18);

        var pen = new Pen(new SolidColorBrush(Darken(baseColor, 0.55), 0.55), Math.Max(0.7, k * 0.55));

        var gTop = Polygon(top);
        var gLeft = Polygon(left);
        var gRight = Polygon(right);

        context.DrawGeometry(new SolidColorBrush(topColor), pen, gTop);
        context.DrawGeometry(new SolidColorBrush(leftColor), pen, gLeft);
        context.DrawGeometry(new SolidColorBrush(rightColor), pen, gRight);

        // 草方块的侧面顶部有一条草色，纯土色会看起来像「泥块」。
        if (hasGrassStrip)
        {
            using (context.PushGeometryClip(gLeft))
            {
                context.DrawGeometry(new SolidColorBrush(Color.Parse("#5FA845")), null,
                    Polygon(new[] { P(2.2, 7.2), P(12, 12.2), P(12, 14.6), P(2.2, 9.6) }));
            }
            using (context.PushGeometryClip(gRight))
            {
                context.DrawGeometry(new SolidColorBrush(Color.Parse("#52953B")), null,
                    Polygon(new[] { P(12, 12.2), P(21.8, 7.2), P(21.8, 9.6), P(12, 14.6) }));
            }
        }

        // 确定性噪点：同一种方块每次画出来完全一致，不会闪。
        DrawSpeckles(context, gTop, top, k, 11, Darken(topColor, 0.16));
        DrawSpeckles(context, gLeft, left, k, 17, Darken(leftColor, 0.14));
        DrawSpeckles(context, gRight, right, k, 23, Darken(rightColor, 0.14));
    }

    private static void DrawSpeckles(DrawingContext ctx, Geometry clip, Point[] face, double k, int seed, Color color)
    {
        using (ctx.PushGeometryClip(clip))
        {
            var brush = new SolidColorBrush(color, 0.55);
            var rnd = seed * 2654435761u;
            for (var i = 0; i < 7; i++)
            {
                rnd = rnd * 1664525u + 1013904223u;
                var u = (rnd >> 8) % 1000 / 1000.0;
                rnd = rnd * 1664525u + 1013904223u;
                var v = (rnd >> 8) % 1000 / 1000.0;

                // 在面的大致包围盒里取点，再靠裁剪保证不越界。
                var minX = double.MaxValue; var maxX = double.MinValue;
                var minY = double.MaxValue; var maxY = double.MinValue;
                foreach (var p in face)
                {
                    minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                    minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
                }
                var x = minX + (maxX - minX) * u;
                var y = minY + (maxY - minY) * v;
                var size = Math.Max(0.8, k * 0.9);
                ctx.FillRectangle(brush, new Rect(x, y, size, size));
            }
        }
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

    private static (Color Base, bool GrassStrip) Palette(BlockIconKind kind) => kind switch
    {
        BlockIconKind.Grass => (Color.Parse("#8B5E34"), true),
        BlockIconKind.Command => (Color.Parse("#C98A4B"), false),
        BlockIconKind.Cobble => (Color.Parse("#8C8C8C"), false),
        BlockIconKind.Gold => (Color.Parse("#E8C33A"), false),
        BlockIconKind.Emerald => (Color.Parse("#3FA96B"), false),
        BlockIconKind.Diamond => (Color.Parse("#4FC7C9"), false),
        BlockIconKind.Redstone => (Color.Parse("#B8402F"), false),
        _ => (Color.Parse("#8B5E34"), true),
    };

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
    public static BlockIconKind ForInstance(string? versionId, string? type, System.Collections.Generic.IReadOnlyList<string>? loaders)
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
        // 13w41a / 24w14a 这种周快照
        (id.Length >= 5 && char.IsDigit(id[0]) && char.IsDigit(id[1]) && id[2] == 'w');

    private static bool IsAncient(string id)
    {
        if (id.Length == 0) return false;
        if (id.StartsWith("a1.") || id.StartsWith("b1.") || id.StartsWith("alpha") || id.StartsWith("beta")) return true;
        if (id.StartsWith("rd-") || id.StartsWith("inf-") || id.StartsWith("c0.") || id.StartsWith("pre-classic")) return true;
        // 1.0 之前的正式版没有这种 id，这里只兜底明显的 0.x
        return id.StartsWith("0.");
    }
}