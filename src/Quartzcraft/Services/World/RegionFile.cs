using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// Anvil 区域文件（<c>r.X.Z.mca</c>）的读写。
///
/// 格式（每个区块 32×32 一格，一个 region 覆盖 512×512 方块）：
/// <list type="bullet">
///   <item>0 ~ 4095：1024 个位置项，每项 4 字节 = 3 字节扇区偏移 + 1 字节扇区数</item>
///   <item>4096 ~ 8191：1024 个时间戳，每项 4 字节（Unix 秒）</item>
///   <item>数据区：每个区块 = 4 字节长度（大端，含压缩类型字节）+ 1 字节压缩类型 + 压缩后的 NBT</item>
/// </list>
/// 索引 <c>i = (x &amp; 31) + (z &amp; 31) * 32</c>，区域坐标是 <c>chunk &gt;&gt; 5</c>。
///
/// 写入策略：不原地打补丁，而是把「还留着的区块」按扇区重新紧凑排一遍再整体替换。
/// 原地改位置表看起来更省事，但扇区空洞会越积越多，而且一旦中途写失败，
/// 位置表和实际数据就对不上了 —— 存档直接报废。整文件重写配合临时文件 + 原子替换，
/// 最坏情况只是这次修改没生效，存档还是好的。
/// </summary>
public sealed class RegionFile
{
    public const int SectorSize = 4096;
    public const int HeaderSize = 8192;
    private const int ChunksPerSide = 32;
    private const int SlotCount = ChunksPerSide * ChunksPerSide;

    // 压缩类型
    private const byte CompressionGzip = 1;
    private const byte CompressionZlib = 2;
    private const byte CompressionNone = 3;
    private const byte CompressionExternal = 0x80;

    public string FilePath { get; }
    public int RegionX { get; }
    public int RegionZ { get; }

    /// <summary>索引 → 该区块的原始压缩数据（保留原压缩方式，写回时不做二次压缩）。</summary>
    private readonly Dictionary<int, (byte Compression, byte[] Payload)> _chunks = new();
    private readonly Dictionary<int, uint> _timestamps = new();
    private readonly string _regionBaseName;

    /// <summary>出现过外部 .mcc 区块：这种文件只读不写，避免把数据写丢。</summary>
    public bool HasExternalChunks { get; private set; }

    private RegionFile(string path, int rx, int rz, string baseName)
    {
        FilePath = path;
        RegionX = rx;
        RegionZ = rz;
        _regionBaseName = baseName;
    }

    public static int IndexOf(int chunkX, int chunkZ) =>
        (chunkX & (ChunksPerSide - 1)) + (chunkZ & (ChunksPerSide - 1)) * ChunksPerSide;

    /// <summary>新建一个空的区域文件模型（自检 / 造测试存档用，落盘要自己调 <see cref="Save"/>）。</summary>
    public static RegionFile Create(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('.');
        var rx = parts.Length > 1 && int.TryParse(parts[1], out var x) ? x : 0;
        var rz = parts.Length > 2 && int.TryParse(parts[2], out var z) ? z : 0;
        return new RegionFile(path, rx, rz, name);
    }

    /// <summary>读取一个 region 文件；文件不存在或太小（只有表头）时返回 null。</summary>
    public static RegionFile? Open(string path)
    {
        if (!File.Exists(path)) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        // r.0.-1 拆开是 3 段：前缀 + 两个坐标。写成 < 4 会把所有区域文件都当成非法名跳过，
        // 表现就是「存档明明有区块，编辑器里一片空白」。
        var parts = name.Split('.');
        if (parts.Length < 3 || !int.TryParse(parts[1], out var rx) || !int.TryParse(parts[2], out var rz)) return null;

        var file = new RegionFile(path, rx, rz, name);
        try
        {
            file.Load();
        }
        catch (Exception ex)
        {
            Log.Warn("Region", $"读取 {Path.GetFileName(path)} 失败：{ex.Message}");
            return null;
        }
        return file;
    }

    private void Load()
    {
        using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < HeaderSize)
        {
            // 只有表头的空 region 是合法状态（游戏会创建它但还没写区块）
            if (fs.Length > 0) return;
            return;
        }

        var header = new byte[HeaderSize];
        fs.ReadExactly(header);

        // 长度字段要用 1024 次；放在循环外，避免每轮都在栈上留一块
        var lenBuf = new byte[4];
        for (var i = 0; i < SlotCount; i++)
        {
            var p = i * 4;
            int offset = (header[p] << 16) | (header[p + 1] << 8) | header[p + 2];
            int sectors = header[p + 3];
            if (offset == 0 || sectors == 0) continue;

            var byteOffset = (long)offset * SectorSize;
            if (byteOffset + 5 > fs.Length)
            {
                Log.Warn("Region", $"{Path.GetFileName(FilePath)} 第 {i} 项偏移越界（{byteOffset}），跳过");
                continue;
            }

            fs.Position = byteOffset;
            fs.ReadExactly(lenBuf);
            var length = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
            if (length <= 1 || byteOffset + 4 + length > fs.Length)
            {
                Log.Warn("Region", $"{Path.GetFileName(FilePath)} 第 {i} 项长度异常（{length}），跳过");
                continue;
            }

            var compression = (byte)fs.ReadByte();
            if ((compression & CompressionExternal) != 0)
            {
                HasExternalChunks = true;
                continue;
            }

            var payload = new byte[length - 1];
            fs.ReadExactly(payload);
            _chunks[i] = (compression, payload);

            var tp = SectorSize + i * 4;
            _timestamps[i] = ((uint)header[tp] << 24) | ((uint)header[tp + 1] << 16) |
                             ((uint)header[tp + 2] << 8) | header[tp + 3];
        }
    }

    /// <summary>该 region 里实际存在区块的索引。</summary>
    public IReadOnlyCollection<int> Indices => _chunks.Keys;

    public bool HasChunk(int index) => _chunks.ContainsKey(index);

    public int ChunkCount => _chunks.Count;

    /// <summary>解压出区块 NBT 原始字节；失败返回 null（损坏的区块不该让整张图崩掉）。</summary>
    public byte[]? ReadNbt(int index)
    {
        if (!_chunks.TryGetValue(index, out var entry)) return null;
        try
        {
            return Decompress(entry.Compression, entry.Payload);
        }
        catch (Exception ex)
        {
            Log.Warn("Region", $"{_regionBaseName} 区块 {index} 解压失败：{ex.Message}");
            return null;
        }
    }

    private static byte[]? Decompress(byte compression, byte[] payload)
    {
        switch (compression)
        {
            case CompressionNone:
                return payload;
            case CompressionZlib:
            {
                using var input = new MemoryStream(payload, writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream(payload.Length * 3);
                zlib.CopyTo(output);
                return output.ToArray();
            }
            case CompressionGzip:
            {
                using var input = new MemoryStream(payload, writable: false);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream(payload.Length * 3);
                gzip.CopyTo(output);
                return output.ToArray();
            }
            default:
                // LZ4（类型 4）在存档里几乎见不到，见到就当损坏处理，别猜
                return null;
        }
    }

    /// <summary>删掉一个区块：只从内存模型里移除，<see cref="Save"/> 时才落盘。</summary>
    public bool Remove(int index)
    {
        var removed = _chunks.Remove(index);
        _timestamps.Remove(index);
        return removed;
    }

    /// <summary>把一个区块整块拷出来（压缩态），复制 / 粘贴用。</summary>
    public (byte Compression, byte[] Payload, uint Timestamp)? Copy(int index) =>
        _chunks.TryGetValue(index, out var entry)
            ? (entry.Compression, entry.Payload, _timestamps.TryGetValue(index, out var ts) ? ts : 0u)
            : null;

    public void Put(int index, byte compression, byte[] payload, uint timestamp)
    {
        _chunks[index] = (compression, payload);
        _timestamps[index] = timestamp;
    }

    /// <summary>
    /// 写入一份未压缩的区块 NBT。统一用 zlib（类型 2）压缩，和原版存档一致。
    /// 粘贴 / 局部重新生成时需要改写 NBT，走这个入口，避免调用方自己碰压缩格式。
    /// </summary>
    public void PutNbt(int index, byte[] nbt, uint timestamp)
    {
        using var ms = new MemoryStream(nbt.Length + 512);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(nbt, 0, nbt.Length);
        Put(index, CompressionZlib, ms.ToArray(), timestamp);
    }

    /// <summary>时间戳（Unix 秒）。</summary>
    public uint TimestampOf(int index) => _timestamps.TryGetValue(index, out var ts) ? ts : 0;

    /// <summary>
    /// 把当前内存模型写成文件。先写 <c>.tmp</c> 再原子替换，中途断电最多丢掉这次修改。
    /// </summary>
    public void Save()
    {
        if (HasExternalChunks)
            throw new InvalidOperationException("该区域含外部 .mcc 区块，为安全起见不支持写回。");

        var tmp = FilePath + ".qctmp";
        var header = new byte[HeaderSize];
        var cursor = HeaderSize / SectorSize;   // 数据从第 2 个扇区开始

        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(header, 0, HeaderSize);

                // 顺序与索引一致，写出来的文件布局稳定，便于对比与排查
                var ordered = new List<int>(_chunks.Keys);
                ordered.Sort();

                var lenBuf = new byte[4];
                var zeros = new byte[512];
                foreach (var index in ordered)
                {
                    var (compression, payload) = _chunks[index];
                    var length = payload.Length + 1;
                    var sectors = (length + 4 + SectorSize - 1) / SectorSize;
                    if (sectors > 255)
                    {
                        Log.Warn("Region", $"{_regionBaseName} 区块 {index} 压缩后仍有 {payload.Length} 字节，超过单区块 255 扇区上限，跳过");
                        continue;
                    }

                    var p = index * 4;
                    header[p] = (byte)(cursor >> 16);
                    header[p + 1] = (byte)(cursor >> 8);
                    header[p + 2] = (byte)cursor;
                    header[p + 3] = (byte)sectors;

                    var tp = SectorSize + index * 4;
                    var ts = _timestamps.TryGetValue(index, out var stamp) ? stamp : (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    header[tp] = (byte)(ts >> 24);
                    header[tp + 1] = (byte)(ts >> 16);
                    header[tp + 2] = (byte)(ts >> 8);
                    header[tp + 3] = (byte)ts;

                    lenBuf[0] = (byte)(length >> 24);
                    lenBuf[1] = (byte)(length >> 16);
                    lenBuf[2] = (byte)(length >> 8);
                    lenBuf[3] = (byte)length;
                    fs.Write(lenBuf, 0, 4);
                    fs.WriteByte(compression);
                    fs.Write(payload, 0, payload.Length);

                    var padding = sectors * SectorSize - (length + 4);
                    if (padding > 0)
                    {
                        var left = padding;
                        while (left > 0)
                        {
                            var chunk = Math.Min(left, zeros.Length);
                            fs.Write(zeros, 0, chunk);
                            left -= chunk;
                        }
                    }
                    cursor += sectors;
                }

                // 表头最后回填：先把数据和偏移全部算完，再一次性写表头
                fs.Position = 0;
                fs.Write(header, 0, HeaderSize);
                fs.Flush(true);
            }

            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 临时文件清不掉不影响结果 */ }
            throw;
        }
    }

    /// <summary>扇区总数（估算文件大小用）。</summary>
    public int SectorCount
    {
        get
        {
            var total = HeaderSize / SectorSize;
            foreach (var (_, payload) in _chunks.Values)
                total += (payload.Length + 1 + 4 + SectorSize - 1) / SectorSize;
            return total;
        }
    }
}
