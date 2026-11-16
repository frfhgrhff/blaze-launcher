using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Quartzcraft.Services.Skin;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 软件光栅化的 3D 皮肤预览。
///
/// 没有引入任何 3D 引擎：皮肤本身就是一张 UV 展开图，模型就是 6 个长方体，
/// 所以这里直接做「顶点变换 → 画家算法排序 → 四边形光栅化 → 采样皮肤」，
/// 结果比贴一张假 3D 图可控得多，而且能跟着鼠标实时转。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "缓存位图在 OnDetachedFromVisualTree 里释放，控件生命周期由 Avalonia 视觉树管理。")]
public sealed class SkinPreview3D : Control
{
    private SkinImage? _skin;
    private double _yaw = 0.5;      // 弧度，0 = 正对镜头
    private double _pitch = 0.18;
    private bool _dragging;
    private Point _last;

    private WriteableBitmap? _cache;
    private PixelSize _cacheSize;
    private byte[] _buf = Array.Empty<byte>();

    public SkinPreview3D()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    public double Yaw { get => _yaw; set { _yaw = value; InvalidateVisual(); } }
    public double Pitch { get => _pitch; set { _pitch = Math.Clamp(value, -1.1, 1.1); InvalidateVisual(); } }

    public void SetSkin(SkinImage? skin)
    {
        _skin = skin;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _dragging = true;
        _last = e.GetPosition(this);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var p = e.GetPosition(this);
        _yaw += (p.X - _last.X) * 0.012;
        _pitch = Math.Clamp(_pitch + (p.Y - _last.Y) * 0.008, -0.9, 0.9);
        _last = p;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        _zoom = Math.Clamp(_zoom + e.Delta.Y * 0.06, 0.6, 2.2);
        InvalidateVisual();
        e.Handled = true;
    }

    private double _zoom = 1.0;

    // ---------------------------------------------------------------- 模型

    private readonly record struct Part(
        double W, double H, double D, int U0, int V0,
        double Cx, double Cy, double Cz, bool Overlay);

    /// <summary>标准 64x64 皮肤的身体部件（单位 = 皮肤像素）。</summary>
    private static readonly Part[] Parts =
    {
        // 头 8x8x8
        new(8, 8, 8, 0, 0,   0, 24, 0, false),
        new(8, 8, 8, 32, 0,  0, 24, 0, true),    // 帽子层
        // 身体 8x12x4
        new(8, 12, 4, 16, 16, 0, 12, 0, false),
        new(8, 12, 4, 16, 32, 0, 12, 0, true),   // 外套
        // 右臂 4x12x4（角色右手在 -x）
        new(4, 12, 4, 40, 16, -6, 12, 0, false),
        new(4, 12, 4, 40, 32, -6, 12, 0, true),
        // 左臂
        new(4, 12, 4, 32, 48, 6, 12, 0, false),
        new(4, 12, 4, 48, 48, 6, 12, 0, true),
        // 右腿
        new(4, 12, 4, 0, 16, -2, 0, 0, false),
        new(4, 12, 4, 0, 32, -2, 0, 0, true),
        // 左腿
        new(4, 12, 4, 16, 48, 2, 0, 0, false),
        new(4, 12, 4, 0, 48, 2, 0, 0, true),
    };

    private readonly struct Face
    {
        public readonly Vec3[] P;
        public readonly double U0, V0, U1, V1;
        public readonly double Shade;
        public readonly bool Overlay;
        public Face(Vec3[] p, double u0, double v0, double u1, double v1, double shade, bool overlay)
        {
            P = p; U0 = u0; V0 = v0; U1 = u1; V1 = v1; Shade = shade; Overlay = overlay;
        }
    }

    private readonly record struct Vec3(double X, double Y, double Z);

    private static List<Face> BuildFaces(SkinImage skin)
    {
        var list = new List<Face>(Parts.Length * 6);
        foreach (var part in Parts)
        {
            // 旧版 64x32 没有第二层，跳过
            if (part.Overlay && !skin.HasOverlay) continue;

            // overlay 稍微外扩，避免和本体共面打架
            var grow = part.Overlay ? 0.25 : 0.0;
            var hw = part.W / 2 + grow;
            var hd = part.D / 2 + grow;

            var x0 = part.Cx - hw; var x1 = part.Cx + hw;
            var y0 = part.Cy; var y1 = part.Cy + part.H + grow * 2;
            var z0 = part.Cz - hd; var z1 = part.Cz + hd;

            // UV 布局：顶 | 底 在上一行，右 | 前 | 左 | 后 在下一行
            double U0 = part.U0, V0 = part.V0, W = part.W, H = part.H, D = part.D;

            // 前（+z）
            list.Add(new Face(new[]
            {
                new Vec3(x0, y1, z1), new Vec3(x1, y1, z1), new Vec3(x1, y0, z1), new Vec3(x0, y0, z1),
            }, U0 + D, V0 + D, U0 + D + W, V0 + D + H, 1.00, part.Overlay));

            // 后（-z）
            list.Add(new Face(new[]
            {
                new Vec3(x1, y1, z0), new Vec3(x0, y1, z0), new Vec3(x0, y0, z0), new Vec3(x1, y0, z0),
            }, U0 + D + W + D, V0 + D, U0 + D + W + D + W, V0 + D + H, 0.62, part.Overlay));

            // 左（+x，角色左侧）
            list.Add(new Face(new[]
            {
                new Vec3(x1, y1, z1), new Vec3(x1, y1, z0), new Vec3(x1, y0, z0), new Vec3(x1, y0, z1),
            }, U0 + D + W, V0 + D, U0 + D + W + D, V0 + D + H, 0.84, part.Overlay));

            // 右（-x，角色右侧）
            list.Add(new Face(new[]
            {
                new Vec3(x0, y1, z0), new Vec3(x0, y1, z1), new Vec3(x0, y0, z1), new Vec3(x0, y0, z0),
            }, U0, V0 + D, U0 + D, V0 + D + H, 0.84, part.Overlay));

            // 顶（+y）
            list.Add(new Face(new[]
            {
                new Vec3(x0, y1, z0), new Vec3(x1, y1, z0), new Vec3(x1, y1, z1), new Vec3(x0, y1, z1),
            }, U0 + D, V0, U0 + D + W, V0 + D, 0.96, part.Overlay));

            // 底（-y）
            list.Add(new Face(new[]
            {
                new Vec3(x0, y0, z1), new Vec3(x1, y0, z1), new Vec3(x1, y0, z0), new Vec3(x0, y0, z0),
            }, U0 + D + W, V0, U0 + D + W + W, V0 + D, 0.52, part.Overlay));
        }
        return list;
    }

    // ---------------------------------------------------------------- 渲染

    public override void Render(DrawingContext ctx)
    {
        var w = (int)Bounds.Width;
        var h = (int)Bounds.Height;
        if (w < 8 || h < 8) return;

        if (_skin is null)
        {
            DrawPlaceholder(ctx, w, h);
            return;
        }

        var bmp = Rasterize(_skin, w, h);
        if (bmp is not null) ctx.DrawImage(bmp, new Rect(0, 0, w, h));
    }

    private void DrawPlaceholder(DrawingContext ctx, int w, int h)
    {
        ctx.DrawRectangle(Ui.Res("Panel2Brush"), null, new Rect(0, 0, w, h), 12, 12);
    }

    private WriteableBitmap? Rasterize(SkinImage skin, int w, int h)
    {
        var need = w * h * 4;
        if (_buf.Length != need) _buf = new byte[need];
        Array.Clear(_buf);

        if (_cache is null || _cacheSize.Width != w || _cacheSize.Height != h)
        {
            // 换尺寸必须先释放旧的：WriteableBitmap 占的是非托管内存，
            // 拖窗口大小 / 改缩放比例时每次都换一张，不释放就是一路漏。
            _cache?.Dispose();
            _cache = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            _cacheSize = new PixelSize(w, h);
        }

        var cy = Math.Cos(_yaw); var sy = Math.Sin(_yaw);
        var cp = Math.Cos(_pitch); var sp = Math.Sin(_pitch);

        var scale = Math.Min(w / 21.0, h / 36.0) * _zoom;
        var ox = w / 2.0;
        var oy = h / 2.0 + 15.0 * scale;

        var faces = BuildFaces(skin);
        var projected = new List<(double Depth, Vec3[] P, double U0, double V0, double U1, double V1, double Shade, bool Overlay, double Area)>(faces.Count);

        foreach (var f in faces)
        {
            var pts = new Vec3[4];
            var depth = 0.0;
            for (var i = 0; i < 4; i++)
            {
                var p = f.P[i];
                // 绕 Y
                var x1 = p.X * cy + p.Z * sy;
                var z1 = -p.X * sy + p.Z * cy;
                // 绕 X
                var y1 = p.Y * cp - z1 * sp;
                var z2 = p.Y * sp + z1 * cp;

                pts[i] = new Vec3(ox + x1 * scale, oy - y1 * scale, z2);
                depth += z2;
            }

            // 背面剔除：屏幕空间有向面积
            var area = (pts[1].X - pts[0].X) * (pts[2].Y - pts[0].Y) - (pts[2].X - pts[0].X) * (pts[1].Y - pts[0].Y);
            projected.Add((depth / 4, pts, f.U0, f.V0, f.U1, f.V1, f.Shade, f.Overlay, area));
        }

        // 远的先画
        projected.Sort((a, b) => a.Depth.CompareTo(b.Depth));

        foreach (var t in projected)
        {
            // 面积为 0 说明侧面完全看不到
            if (Math.Abs(t.Area) < 0.01) continue;
            DrawFace(t.P, t.U0, t.V0, t.U1, t.V1, t.Shade, skin, w, h);
        }

        using (var fb = _cache.Lock())
        {
            var stride = fb.RowBytes;
            var row = w * 4;
            for (var y = 0; y < h; y++)
                Marshal.Copy(_buf, y * row, fb.Address + y * stride, row);
        }
        return _cache;
    }

    private void DrawFace(Vec3[] p, double u0, double v0, double u1, double v1, double shade,
        SkinImage skin, int w, int h)
    {
        var minX = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(p[0].X, p[1].X), Math.Min(p[2].X, p[3].X))));
        var maxX = Math.Min(w - 1, (int)Math.Ceiling(Math.Max(Math.Max(p[0].X, p[1].X), Math.Max(p[2].X, p[3].X))));
        var minY = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(p[0].Y, p[1].Y), Math.Min(p[2].Y, p[3].Y))));
        var maxY = Math.Min(h - 1, (int)Math.Ceiling(Math.Max(Math.Max(p[0].Y, p[1].Y), Math.Max(p[2].Y, p[3].Y))));
        if (maxX < minX || maxY < minY) return;

        // 拆成两个三角形，各自做仿射反解
        int[][] tris = { new[] { 0, 1, 2 }, new[] { 0, 2, 3 } };
        double[] tu = { 0, 1, 1, 0 };
        double[] tv = { 0, 0, 1, 1 };

        foreach (var tri in tris)
        {
            var ax = p[tri[0]].X; var ay = p[tri[0]].Y;
            var bx = p[tri[1]].X; var by = p[tri[1]].Y;
            var cx = p[tri[2]].X; var cy = p[tri[2]].Y;

            var den = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
            if (Math.Abs(den) < 1e-9) continue;

            var tx0 = minX; var tx1 = maxX; var ty0 = minY; var ty1 = maxY;

            for (var y = ty0; y <= ty1; y++)
            {
                for (var x = tx0; x <= tx1; x++)
                {
                    var l1 = ((by - cy) * (x - cx) + (cx - bx) * (y - cy)) / den;
                    var l2 = ((cy - ay) * (x - cx) + (ax - cx) * (y - cy)) / den;
                    var l3 = 1.0 - l1 - l2;
                    if (l1 < -0.001 || l2 < -0.001 || l3 < -0.001) continue;

                    var uu = l1 * tu[tri[0]] + l2 * tu[tri[1]] + l3 * tu[tri[2]];
                    var vv = l1 * tv[tri[0]] + l2 * tv[tri[1]] + l3 * tv[tri[2]];

                    var su = (int)(u0 + (u1 - u0) * uu);
                    var sv = (int)(v0 + (v1 - v0) * vv);
                    var (r, g, b, a) = skin.At(su, sv);
                    if (a == 0) continue;

                    r = (byte)(r * shade);
                    g = (byte)(g * shade);
                    b = (byte)(b * shade);

                    var i = (y * w + x) * 4;
                    // 目标缓冲是 BGRA 预乘；这里做 over 混合，让半透明的第二层能透出下层
                    var sa = a / 255.0;
                    var dr = _buf[i + 2] / 255.0;
                    var dg = _buf[i + 1] / 255.0;
                    var db = _buf[i] / 255.0;
                    var da = _buf[i + 3] / 255.0;

                    var na = sa + da * (1 - sa);
                    if (na <= 0) continue;
                    var nr = (r / 255.0 * sa + dr * da * (1 - sa)) / na;
                    var ng = (g / 255.0 * sa + dg * da * (1 - sa)) / na;
                    var nb = (b / 255.0 * sa + db * da * (1 - sa)) / na;

                    _buf[i] = (byte)(Math.Clamp(nb, 0, 1) * na * 255);
                    _buf[i + 1] = (byte)(Math.Clamp(ng, 0, 1) * na * 255);
                    _buf[i + 2] = (byte)(Math.Clamp(nr, 0, 1) * na * 255);
                    _buf[i + 3] = (byte)(Math.Clamp(na, 0, 1) * 255);
                }
            }
        }
    }

    /// <summary>控件离开可视树时释放位图缓存：换页面之后没人再引用它，但非托管内存不会自己回收。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _cache?.Dispose();
        _cache = null;
    }
}
