using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Quartzcraft.Services.Skin;

/// <summary>
/// 皮肤 PNG 的像素级访问。
///
/// Avalonia 的 Bitmap 只给出 BGRA（而且常常是预乘 alpha），到处直接用会算错颜色，
/// 所以这里统一转成非预乘的 RGBA 数组，后续头像裁切和 3D 采样都只跟这个数组打交道。
/// </summary>
public sealed class SkinImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Rgba { get; }

    private SkinImage(int w, int h, byte[] rgba)
    {
        Width = w;
        Height = h;
        Rgba = rgba;
    }

    public bool IsLegacy => Height <= 32;
    public bool HasOverlay => Height >= 64;

    public (byte r, byte g, byte b, byte a) At(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return (0, 0, 0, 0);
        var i = (y * Width + x) * 4;
        return (Rgba[i], Rgba[i + 1], Rgba[i + 2], Rgba[i + 3]);
    }

    public static SkinImage? Load(byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            using var bmp = new Bitmap(ms);
            return FromBitmap(bmp);
        }
        catch { return null; }
    }

    public static SkinImage? LoadFile(string path)
    {
        try { return Load(File.ReadAllBytes(path)); }
        catch { return null; }
    }

    public static SkinImage? FromBitmap(Bitmap bmp)
    {
        var w = bmp.PixelSize.Width;
        var h = bmp.PixelSize.Height;
        if (w <= 0 || h <= 0 || w > 1024 || h > 1024) return null;

        var stride = w * 4;
        var buf = new byte[stride * h];
        var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
        try
        {
            bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), buf.Length, stride);
        }
        finally { handle.Free(); }

        // BGRA(premultiplied) -> RGBA(straight)
        for (var i = 0; i < buf.Length; i += 4)
        {
            var b = buf[i];
            var g = buf[i + 1];
            var r = buf[i + 2];
            var a = buf[i + 3];
            if (a is > 0 and < 255)
            {
                r = (byte)Math.Min(255, r * 255 / a);
                g = (byte)Math.Min(255, g * 255 / a);
                b = (byte)Math.Min(255, b * 255 / a);
            }
            buf[i] = r;
            buf[i + 1] = g;
            buf[i + 2] = b;
            buf[i + 3] = a;
        }
        return new SkinImage(w, h, buf);
    }

    /// <summary>合法皮肤：64x64、64x32 或 128x128 之类的大图（按比例缩放）。</summary>
    public static bool LooksLikeSkin(SkinImage img) =>
        (img.Width == 64 && (img.Height == 64 || img.Height == 32)) ||
        (img.Width == 128 && img.Height == 128);
}

/// <summary>把皮肤头部裁成 2D 头像（含帽子层），以及导出成 Avalonia 位图。</summary>
public static class SkinAvatar
{
    /// <summary>裁 8x8 头部 + 帽子层，放大到 size。返回 BGRA 预乘数据。</summary>
    public static (int Size, byte[] Bgra) BuildHead(SkinImage skin, int size)
    {
        size = Math.Clamp(size, 16, 256);
        var px = new byte[size * size * 4];

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                // 8x8 映射到目标尺寸
                var sx = x * 8 / size;
                var sy = y * 8 / size;

                var (r, g, b, a) = skin.At(8 + sx, 8 + sy);          // 头部正面
                if (a == 0) (r, g, b, a) = (0, 0, 0, 0);

                if (skin.HasOverlay)
                {
                    var (hr, hg, hb, ha) = skin.At(40 + sx, 8 + sy);  // 帽子层
                    if (ha > 0)
                    {
                        // over 混合，让帽子/耳机这类第二层按皮肤原意盖上去
                        var na = ha + a * (255 - ha) / 255;
                        if (na > 0)
                        {
                            r = (byte)((hr * ha + r * a * (255 - ha) / 255) / na);
                            g = (byte)((hg * ha + g * a * (255 - ha) / 255) / na);
                            b = (byte)((hb * ha + b * a * (255 - ha) / 255) / na);
                            a = (byte)na;
                        }
                    }
                }

                var i = (y * size + x) * 4;
                // 存回 BGRA 预乘
                var pre = a == 255 ? 1.0 : a / 255.0;
                px[i] = (byte)(b * pre);
                px[i + 1] = (byte)(g * pre);
                px[i + 2] = (byte)(r * pre);
                px[i + 3] = a;
            }
        }
        return (size, px);
    }

    public static Bitmap? ToBitmap(int size, byte[] bgra)
    {
        try
        {
            var wb = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = wb.Lock())
            {
                var stride = fb.RowBytes;
                var row = size * 4;
                for (var y = 0; y < size; y++)
                    Marshal.Copy(bgra, y * row, fb.Address + y * stride, row);
            }
            return wb;
        }
        catch { return null; }
    }

    public static Bitmap? Avatar(SkinImage skin, int size = 64) => ToBitmap(size, BuildHead(skin, size).Bgra);

    /// <summary>整张皮肤按整数倍放大，用于预览平铺图。</summary>
    public static Bitmap? SkinSheet(SkinImage skin, int scale = 4)
    {
        var w = skin.Width * scale;
        var h = skin.Height * scale;
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var (r, g, b, a) = skin.At(x / scale, y / scale);
                var i = (y * w + x) * 4;
                var pre = a / 255.0;
                px[i] = (byte)(b * pre);
                px[i + 1] = (byte)(g * pre);
                px[i + 2] = (byte)(r * pre);
                px[i + 3] = a;
            }
        }
        return ToBitmap(w, px);
    }
}
