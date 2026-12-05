using System;
using System.Collections.Generic;

namespace Quartzcraft.Services.World;

/// <summary>
/// 区块剪贴板：复制出来的区块 NBT 放在内存里，粘贴时按相对坐标落回目标位置。
/// 只保存真实存在的区块；Y 段在复制时就被裁掉了，粘贴不会碰目标区块范围外的数据。
/// </summary>
public sealed class ChunkClipboard
{
    /// <summary>复制区域左上角的区块坐标（用于展示，粘贴时以鼠标位置为锚点）。</summary>
    public int MinChunkX { get; init; }
    public int MinChunkZ { get; init; }

    /// <summary>复制区域跨度（区块数）。</summary>
    public int SizeX { get; init; }
    public int SizeZ { get; init; }

    /// <summary>实际复制时使用的 Y 范围（已按 section 对齐）。</summary>
    public int YMin { get; init; }
    public int YMax { get; init; }

    /// <summary>是否覆盖了整列高度；整列粘贴走「整块覆盖」，否则和目区块合并。</summary>
    public bool FullHeight { get; init; }

    public string SourceLabel { get; init; } = "";
    public DateTime Created { get; init; } = DateTime.Now;

    /// <summary>相对坐标 → 未压缩的区块 NBT。</summary>
    public Dictionary<(int DX, int DZ), byte[]> Chunks { get; init; } = new();

    public string? Error { get; init; }
    public bool Ok => Error is null && Chunks.Count > 0;

    public int Count => Chunks.Count;

    public long ByteCount
    {
        get
        {
            long total = 0;
            foreach (var payload in Chunks.Values) total += payload.Length;
            return total;
        }
    }
}
