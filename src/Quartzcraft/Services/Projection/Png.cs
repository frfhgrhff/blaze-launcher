using System;
using System.IO;
using System.IO.Compression;

namespace Quartzcraft.Services.Projection;

/// <summary>
/// 极简 PNG 解码器：只处理 Minecraft 资源包里会出现的那几种格式
/// （无隔行、1/2/4/8 位，灰度 / RGB / 索引色 / 带 alpha）。
///
/// 自己写是为了不依赖 UI 线程的 Bitmap，解码可以直接在后台线程跑。
/// 注意 <c>tRNS</c> 块必须处理：原版有三百多张方块贴图是「索引色 + tRNS」，
/// 忽略它的话树叶、草、作物会整块变成黑底实心方块。
/// </summary>
public static class Png
{
    public static (int Width, int Height, byte[] Rgba)? Decode(byte[] data)
    {
        try
        {
            if (data.Length < 8 || data[0] != 0x89 || data[1] != 0x50) return null;

            var pos = 8;
            int width = 0, height = 0, bitDepth = 8, colorType = 6;
            byte[]? palette = null;
            byte[]? trns = null;
            var idat = new MemoryStream();

            while (pos + 8 <= data.Length)
            {
                var len = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
                var type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
                pos += 8;
                if (len < 0 || pos + len > data.Length) break;

                switch (type)
                {
                    case "IHDR":
                        width = ReadInt(data, pos);
                        height = ReadInt(data, pos + 4);
                        bitDepth = data[pos + 8];
                        colorType = data[pos + 9];
                        if (data[pos + 12] != 0) return null;   // 隔行暂不支持
                        break;
                    case "PLTE":
                        palette = new byte[len];
                        Array.Copy(data, pos, palette, 0, len);
                        break;
                    case "tRNS":
                        trns = new byte[len];
                        Array.Copy(data, pos, trns, 0, len);
                        break;
                    case "IDAT":
                        idat.Write(data, pos, len);
                        break;
                    case "IEND":
                        pos = data.Length;
                        break;
                }

                pos += len + 4;   // 跳过数据 + CRC
            }

            if (width <= 0 || height <= 0) return null;
            if (bitDepth is not (1 or 2 or 4 or 8)) return null;

            var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (channels == 0) return null;

            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            using var rawStream = new MemoryStream();
            z.CopyTo(rawStream);
            var src = rawStream.ToArray();

            var stride = (width * channels * bitDepth + 7) / 8;
            var bpp = Math.Max(1, (channels * bitDepth + 7) / 8);
            if (src.Length < (long)(stride + 1) * height) return null;

            var pixels = new byte[stride * height];
            var prev = new byte[stride];
            var line = new byte[stride];

            for (var y = 0; y < height; y++)
            {
                var filter = src[y * (stride + 1)];
                Buffer.BlockCopy(src, y * (stride + 1) + 1, line, 0, stride);
                Unfilter(filter, line, prev, bpp);

                Buffer.BlockCopy(line, 0, pixels, y * stride, stride);
                (prev, line) = (line, prev);   // 复用缓冲
            }

            var maxSample = (1 << bitDepth) - 1;
            var scale = bitDepth == 8 ? 1.0 : 255.0 / maxSample;

            // tRNS：灰度 / RGB 是「某个颜色等于完全透明」，索引色是一张 alpha 表
            int trnsGray = -1, trnsR = -1, trnsG = -1, trnsB = -1;
            if (trns is not null)
            {
                if (colorType == 0 && trns.Length >= 2) trnsGray = (trns[0] << 8) | trns[1];
                else if (colorType == 2 && trns.Length >= 6)
                {
                    trnsR = (trns[0] << 8) | trns[1];
                    trnsG = (trns[2] << 8) | trns[3];
                    trnsB = (trns[4] << 8) | trns[5];
                }
            }

            var rgba = new byte[width * height * 4];

            int Sample(int offset, int cx, int c)
            {
                var bit = (cx * channels + c) * bitDepth;
                var bi = offset + (bit >> 3);
                if (bi >= pixels.Length) return 0;
                if (bitDepth == 8) return pixels[bi];
                var shift = 8 - bitDepth - (bit & 7);
                return (pixels[bi] >> shift) & maxSample;
            }

            for (var y = 0; y < height; y++)
            {
                var off = y * stride;
                for (var x = 0; x < width; x++)
                {
                    byte r, g, b, a = 255;
                    switch (colorType)
                    {
                        case 0:
                        {
                            var v = Sample(off, x, 0);
                            r = g = b = (byte)Math.Round(v * scale);
                            if (trnsGray >= 0 && v == trnsGray) a = 0;
                            break;
                        }
                        case 4:
                        {
                            var v = Sample(off, x, 0);
                            r = g = b = (byte)Math.Round(v * scale);
                            a = (byte)Math.Round(Sample(off, x, 1) * scale);
                            break;
                        }
                        case 2:
                        {
                            var rv = Sample(off, x, 0);
                            var gv = Sample(off, x, 1);
                            var bv = Sample(off, x, 2);
                            r = (byte)Math.Round(rv * scale);
                            g = (byte)Math.Round(gv * scale);
                            b = (byte)Math.Round(bv * scale);
                            if (trnsR >= 0 && rv == trnsR && gv == trnsG && bv == trnsB) a = 0;
                            break;
                        }
                        case 6:
                        {
                            r = (byte)Math.Round(Sample(off, x, 0) * scale);
                            g = (byte)Math.Round(Sample(off, x, 1) * scale);
                            b = (byte)Math.Round(Sample(off, x, 2) * scale);
                            a = (byte)Math.Round(Sample(off, x, 3) * scale);
                            break;
                        }
                        default:   // 索引色
                        {
                            var idx = Sample(off, x, 0);
                            var pi = idx * 3;
                            if (palette is null || pi + 2 >= palette.Length) { r = g = b = 128; }
                            else { r = palette[pi]; g = palette[pi + 1]; b = palette[pi + 2]; }
                            if (trns is not null && idx < trns.Length) a = trns[idx];
                            break;
                        }
                    }

                    var o = (y * width + x) * 4;
                    rgba[o] = r;
                    rgba[o + 1] = g;
                    rgba[o + 2] = b;
                    rgba[o + 3] = a;
                }
            }

            return (width, height, rgba);
        }
        catch
        {
            return null;
        }
    }

    private static void Unfilter(byte filter, byte[] line, byte[] prev, int bpp)
    {
        switch (filter)
        {
            case 1:
                for (var i = bpp; i < line.Length; i++) line[i] = (byte)(line[i] + line[i - bpp]);
                break;
            case 2:
                for (var i = 0; i < line.Length; i++) line[i] = (byte)(line[i] + prev[i]);
                break;
            case 3:
                for (var i = 0; i < line.Length; i++)
                {
                    var left = i >= bpp ? line[i - bpp] : 0;
                    line[i] = (byte)(line[i] + ((left + prev[i]) >> 1));
                }
                break;
            case 4:
                for (var i = 0; i < line.Length; i++)
                {
                    var a = i >= bpp ? line[i - bpp] : 0;
                    var b = prev[i];
                    var c = i >= bpp ? prev[i - bpp] : 0;
                    line[i] = (byte)(line[i] + Paeth(a, b, c));
                }
                break;
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static int ReadInt(byte[] d, int i) => (d[i] << 24) | (d[i + 1] << 16) | (d[i + 2] << 8) | d[i + 3];
}
