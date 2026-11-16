using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Quartzcraft.Services;

/// <summary>
/// 极简 tar 解包器。
///
/// 为什么不用 <c>System.Formats.Tar</c>：它对头部数字字段的要求比现实里的 tar 严格得多，
/// 陶瓦联机官方发行包（GoReleaser 打的 tar.gz）就会被它以
/// <c>TarHelpers.ThrowInvalidNumber</c> 判死。这里只实现我们真正需要的部分：
/// ustar 前缀、GNU 长文件名（typeflag L）、PAX 路径（typeflag x 的 path=）。
/// 目录穿越也在这里挡掉，不会把文件写到目标目录以外。
/// </summary>
public static class TarExtractor
{
    public static void ExtractToDirectory(string archivePath, string destDir)
    {
        using var file = File.OpenRead(archivePath);

        Span<byte> magic = stackalloc byte[2];
        var read = file.Read(magic);
        file.Seek(0, SeekOrigin.Begin);

        if (read == 2 && magic[0] == 0x1F && magic[1] == 0x8B)
        {
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            Extract(gz, destDir);
        }
        else
        {
            Extract(file, destDir);
        }
    }

    /// <summary>gzip 压缩的 tar（内存流），用于从网络直接解。</summary>
    public static void ExtractGzip(byte[] data, string destDir)
    {
        using var ms = new MemoryStream(data, false);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        Extract(gz, destDir);
    }

    private static void Extract(Stream stream, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var root = Path.GetFullPath(destDir);
        var header = new byte[512];

        string? pendingLongName = null;
        string? pendingPaxPath = null;

        while (true)
        {
            if (!ReadExact(stream, header, 512)) break;
            if (IsZero(header, 0, 512)) break;              // 两个空块 = 结束

            var type = (char)header[156];
            var size = ParseNumber(header, 124, 12);
            if (size < 0) size = 0;

            // 扩展头：内容本身就是数据，读出来后继续下一块
            if (type is 'L' or 'K' or 'x' or 'g')
            {
                var body = new byte[size];
                ReadExact(stream, body, (int)Math.Min(size, int.MaxValue));
                SkipPadding(stream, size);

                var text = type == 'L' || type == 'K'
                    ? Encoding.UTF8.GetString(body).TrimEnd('\0')
                    : Encoding.UTF8.GetString(body);

                if (type is 'L' or 'K')
                {
                    pendingLongName = text;
                }
                else
                {
                    // PAX: "len key=value\n"
                    foreach (var line in text.Split('\n'))
                    {
                        var idx = line.IndexOf('=');
                        if (idx <= 0) continue;
                        var key = line[..idx];
                        var value = line[(idx + 1)..].TrimEnd('\r');
                        if (key == "path") pendingPaxPath = value;
                    }
                }
                continue;
            }

            var name = ReadStr(header, 0, 100);
            var prefix = ReadStr(header, 345, 155);
            if (pendingPaxPath is not null) name = pendingPaxPath;
            else if (pendingLongName is not null) name = pendingLongName;
            else if (prefix.Length > 0) name = prefix + "/" + name;

            pendingLongName = null;
            pendingPaxPath = null;

            var target = SafeJoin(root, name);
            var isDir = type == '5' || name.EndsWith("/", StringComparison.Ordinal);

            if (type is '2' or '1')
            {
                // 符号链接/硬链接：陶瓦包里没有，跳过内容即可
                SkipPadding(stream, size);
                continue;
            }

            if (target is null)
            {
                SkipPadding(stream, size);
                continue;
            }

            if (isDir)
            {
                Directory.CreateDirectory(target);
                SkipPadding(stream, size);
                continue;
            }

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (size > 0)
            {
                using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[64 * 1024];
                var left = size;
                while (left > 0)
                {
                    var want = (int)Math.Min(left, buffer.Length);
                    var n = stream.Read(buffer, 0, want);
                    if (n <= 0) throw new InvalidDataException("tar 数据提前结束");
                    output.Write(buffer, 0, n);
                    left -= n;
                }
            }
            else
            {
                File.WriteAllBytes(target, Array.Empty<byte>());
            }

            SkipPadding(stream, size);
        }
    }

    private static string? SafeJoin(string root, string name)
    {
        name = name.Replace('\\', '/').TrimStart('/');
        if (name.Length == 0) return null;
        var full = Path.GetFullPath(Path.Combine(root, name));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;   // 目录穿越
        return full;
    }

    private static void SkipPadding(Stream stream, long size)
    {
        var rem = size % 512;
        if (rem == 0) return;
        var skip = 512 - rem;
        var buf = new byte[skip];
        ReadExact(stream, buf, (int)skip);
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        var got = 0;
        while (got < count)
        {
            var n = stream.Read(buffer, got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    private static string ReadStr(byte[] header, int offset, int length)
    {
        var end = offset;
        var max = offset + length;
        while (end < max && header[end] != 0) end++;
        return Encoding.UTF8.GetString(header, offset, end - offset).Trim();
    }

    private static long ParseNumber(byte[] header, int offset, int length)
    {
        // GNU base-256：首字节最高位为 1，其余位是二进制补码
        if ((header[offset] & 0x80) != 0)
        {
            long value = header[offset] & 0x7F;
            for (var i = 1; i < length; i++) value = (value << 8) | header[offset + i];
            return value;
        }

        var text = ReadStr(header, offset, length).Trim(' ', '\0');
        if (text.Length == 0) return 0;

        try
        {
            var firstSpace = text.IndexOf(' ');
            if (firstSpace > 0) text = text[..firstSpace];
            return Convert.ToInt64(text, 8);
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsZero(byte[] buffer, int offset, int length)
    {
        for (var i = offset; i < offset + length; i++)
            if (buffer[i] != 0) return false;
        return true;
    }

    /// <summary>列出包内文件名（调试 / 自检用）。</summary>
    public static List<string> List(string archivePath)
    {
        var result = new List<string>();
        using var file = File.OpenRead(archivePath);
        Span<byte> magic = stackalloc byte[2];
        var read = file.Read(magic);
        file.Seek(0, SeekOrigin.Begin);
        // 解压流必须自己释放：GZipStream 有自己的 zlib 缓冲，只关底层 FileStream 不会回收它
        using var gz = read == 2 && magic[0] == 0x1F && magic[1] == 0x8B
            ? new GZipStream(file, CompressionMode.Decompress)
            : null;
        Stream stream = (Stream?)gz ?? file;
        var header = new byte[512];
        string? longName = null;
        while (true)
        {
            if (!ReadExact(stream, header, 512)) break;
            if (IsZero(header, 0, 512)) break;
            var type = (char)header[156];
            var size = ParseNumber(header, 124, 12);
            if (size < 0) size = 0;

            if (type == 'L')
            {
                var body = new byte[size];
                ReadExact(stream, body, (int)size);
                longName = Encoding.UTF8.GetString(body).TrimEnd('\0');
                SkipPadding(stream, size);
                continue;
            }

            var name = longName ?? ReadStr(header, 0, 100);
            longName = null;
            if (type is '0' or '\0' or '5') result.Add(name);
            SkipPadding(stream, size);
        }

        if (!ReferenceEquals(stream, file)) stream.Dispose();
        return result;
    }
}
