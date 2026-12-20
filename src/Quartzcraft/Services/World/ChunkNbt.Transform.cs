using System;
using System.Collections.Generic;
using System.Globalization;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// 剪贴板的旋转 / 镜像粘贴（MCA Selector 的招牌能力）以及实体坐标随区块位置平移。
///
/// 变换在「复制出来的 NBT」上做：section 的 block_states.data 按 16×16 的 (z,x) 平面重新排列，
/// 方块实体与实体的坐标做连续坐标变换，区块坐标先归到 0 起的虚拟坐标；之后粘贴走原来的
/// WithPosition / Merge，再把实体位置平移到目标区块（原先直接覆盖 xPos/zPos 而不动实体位置，
/// 粘贴远处的区块时实体会留在原地，这里一并修正）。
///
/// 限制：只支持 1.16+ 的现代 section 格式（block_states.palette / data）；旧版（Palette / BlockStates）
/// 会抛 NotSupportedException，界面提示改回原样粘贴。方块状态属性（如楼梯朝向）不旋转，光照与高度图丢弃由游戏重算。
/// </summary>
public static partial class ChunkNbt
{
    public static readonly string[] TransformModes = { "none", "rot90", "rot180", "rot270", "mirrorX", "mirrorZ" };

    public static string TransformLabel(string? mode) => (mode ?? "none").Trim().ToLowerInvariant() switch
    {
        "rot90" => "顺时针旋转 90°",
        "rot180" => "旋转 180°",
        "rot270" => "顺时针旋转 270°",
        "mirrorx" => "水平镜像（左右翻转）",
        "mirrorz" => "垂直镜像（上下翻转）",
        _ => "原样",
    };

    private static int ModeId(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "rot90" => 1,
        "rot180" => 2,
        "rot270" => 3,
        "mirrorx" => 4,
        "mirrorz" => 5,
        _ => 0,
    };

    private static int BitsNeededLocal(int count)
    {
        var bits = 0;
        while ((1 << bits) < count) bits++;
        return bits;
    }

    private static int ReadPacked(long[] data, int bits, int index)
    {
        var perLong = 64 / bits;
        var longIndex = index / perLong;
        if (longIndex < 0 || longIndex >= data.Length) return 0;
        var offset = (index % perLong) * bits;
        var mask = (1UL << bits) - 1;
        return (int)(((ulong)data[longIndex] >> offset) & mask);
    }

    private static void WritePacked(long[] data, int bits, int index, int value)
    {
        var perLong = 64 / bits;
        var longIndex = index / perLong;
        if (longIndex < 0 || longIndex >= data.Length) return;
        var offset = (index % perLong) * bits;
        var mask = (1UL << bits) - 1;
        var cur = (ulong)data[longIndex];
        cur = (cur & ~(mask << offset)) | (((ulong)(uint)value & mask) << offset);
        data[longIndex] = unchecked((long)cur);
    }

    /// <summary>方块格坐标 (x,z) 在 16×16 区块内的变换（与连续坐标变换一致）。</summary>
    private static (int X, int Z) MapCell(int mode, int x, int z) => mode switch
    {
        1 => (15 - z, x),
        2 => (15 - x, 15 - z),
        3 => (z, 15 - x),
        4 => (15 - x, z),
        5 => (x, 15 - z),
        _ => (x, z),
    };

    /// <summary>连续坐标（0..16 的区块内坐标）变换。</summary>
    private static (double X, double Z) MapPoint(int mode, double x, double z) => mode switch
    {
        1 => (16 - z, x),
        2 => (16 - x, 16 - z),
        3 => (z, 16 - x),
        4 => (16 - x, z),
        5 => (x, 16 - z),
        _ => (x, z),
    };

    private static (int X, int Z) ChunkPosOf(NbtCompound root, NbtCompound body)
    {
        if (root.TryGetInt("xPos", out var x) && root.TryGetInt("zPos", out var z)) return (x, z);
        if (body.TryGetInt("xPos", out x) && body.TryGetInt("zPos", out z)) return (x, z);
        return (0, 0);
    }

    /// <summary>平移区块里所有实体（Pos[0]/Pos[2]）和方块实体（x/z）的绝对坐标。</summary>
    private static void ShiftAbsolute(NbtCompound root, NbtCompound body, double dx, double dz)
    {
        if (dx == 0 && dz == 0) return;
        var holders = ReferenceEquals(root, body) ? new[] { root } : new[] { root, body };
        foreach (var holder in holders)
        {
            if (holder["entities"] is NbtList ents)
            {
                foreach (var item in ents.Items)
                {
                    if (item is not NbtCompound e || e["Pos"] is not NbtList pos || pos.Items.Count < 3) continue;
                    if (pos.Items[0] is NbtDouble px) px.Value += dx; else if (pos.Items[0] is NbtFloat px2) px2.Value += (float)dx;
                    if (pos.Items[2] is NbtDouble pz) pz.Value += dz; else if (pos.Items[2] is NbtFloat pz2) pz2.Value += (float)dz;
                }
            }
            if (holder["block_entities"] is NbtList bes)
            {
                foreach (var item in bes.Items)
                {
                    if (item is not NbtCompound be) continue;
                    if (be.TryGetInt("x", out var bx)) be.SetInt("x", bx + (int)Math.Round(dx));
                    if (be.TryGetInt("z", out var bz)) be.SetInt("z", bz + (int)Math.Round(dz));
                }
            }
        }
    }

    /// <summary>
    /// 把一个区块 NBT 旋转 / 镜像，并把它的区块坐标归到 (newChunkX,newChunkZ)（虚拟坐标，落在剪贴板相对坐标上）。
    /// 实体的连续坐标按区块内局部坐标变换后再加上新的虚拟区块原点。
    /// </summary>
    public static byte[] ApplyClipboardTransform(byte[] nbt, string mode, int newChunkX, int newChunkZ)
    {
        var m = ModeId(mode);
        var root = NbtIO.ReadBytes(nbt);
        var body = Body(root);
        if (m == 0)
        {
            SetPosition(root, body, newChunkX, newChunkZ);
            return NbtIO.Serialize(root, gzip: false);
        }
        var (oldX, oldZ) = ChunkPosOf(root, body);

        // ---- 方块：重排每个 section 的 block_states.data
        var sections = Sections(root);
        if (sections is not null)
        {
            foreach (var item in sections.Items)
            {
                if (item is not NbtCompound section) continue;
                var states = section["block_states"] as NbtCompound;
                var palette = (states?["palette"] as NbtList) ?? (section["Palette"] as NbtList);
                if (palette is null || palette.Items.Count == 0) continue;
                if (states is null)
                    throw new NotSupportedException("旧版区块格式（1.16 以前，Palette/BlockStates）不支持旋转 / 镜像，请改回原样粘贴");
                var data = states["data"] as NbtLongArray;
                if (data is not null && palette.Items.Count > 1)
                {
                    var bits = Math.Max(4, BitsNeededLocal(palette.Items.Count));
                    var arr = data.Value;
                    var oldVals = new int[4096];
                    for (var i = 0; i < 4096; i++) oldVals[i] = ReadPacked(arr, bits, i);
                    var newArr = new long[arr.Length];
                    for (var y = 0; y < 16; y++)
                    for (var z = 0; z < 16; z++)
                    for (var x = 0; x < 16; x++)
                    {
                        var (nx, nz) = MapCell(m, x, z);
                        var oldIdx = y * 256 + z * 16 + x;
                        var newIdx = y * 256 + nz * 16 + nx;
                        WritePacked(newArr, bits, newIdx, oldVals[oldIdx]);
                    }
                    states.Children["data"] = new NbtLongArray { Name = "data", Value = newArr };
                }
                // 光照数组不旋转直接丢弃（游戏会重新照亮）；否则朝向会错
                section.Children.Remove("BlockLight");
                section.Children.Remove("SkyLight");
            }
        }
        if (!ReferenceEquals(root, body))
        {
            body.Children.Remove("Heightmaps");
        }
        root.Children.Remove("Heightmaps");
        root.Children.Remove("isLightOn");

        // ---- 实体 / 方块实体位置
        var holders = ReferenceEquals(root, body) ? new[] { root } : new[] { root, body };
        foreach (var holder in holders)
        {
            if (holder["entities"] is NbtList ents)
            {
                foreach (var item in ents.Items)
                {
                    if (item is not NbtCompound e || e["Pos"] is not NbtList pos || pos.Items.Count < 3) continue;
                    var lx = TagD(pos.Items[0]); var lz = TagD(pos.Items[2]);
                    lx -= oldX * 16.0; lz -= oldZ * 16.0;
                    var (tx, tz) = MapPoint(m, lx, lz);
                    SetD(pos.Items[0], newChunkX * 16.0 + tx);
                    SetD(pos.Items[2], newChunkZ * 16.0 + tz);
                }
            }
            if (holder["block_entities"] is NbtList bes)
            {
                foreach (var item in bes.Items)
                {
                    if (item is not NbtCompound be) continue;
                    var lx = be.TryGetInt("x", out var bx) ? bx - oldX * 16 : 0;
                    var lz = be.TryGetInt("z", out var bz) ? bz - oldZ * 16 : 0;
                    var (tx, tz) = MapCell(m, lx, lz);
                    if (be["x"] is NbtInt || be["x"] is NbtLong || be["x"] is NbtShort) be.SetInt("x", newChunkX * 16 + tx);
                    if (be["z"] is NbtInt || be["z"] is NbtLong || be["z"] is NbtShort) be.SetInt("z", newChunkZ * 16 + tz);
                }
            }
        }

        SetPosition(root, body, newChunkX, newChunkZ);
        return NbtIO.Serialize(root, gzip: false);
    }

    private static double TagD(NbtTag? t) => t switch
    {
        NbtDouble d => d.Value,
        NbtFloat f => f.Value,
        NbtInt i => i.Value,
        NbtLong l => l.Value,
        _ => 0,
    };

    private static void SetD(NbtTag? t, double v)
    {
        if (t is NbtDouble d) d.Value = v;
        else if (t is NbtFloat f) f.Value = (float)v;
    }

    /// <summary>变换整个剪贴板（旋转 / 镜像后每个区块的 NBT 都被改写并重新定位到新的相对坐标）。</summary>
    public static ChunkClipboard TransformClipboard(ChunkClipboard src, string mode)
    {
        var m = ModeId(mode);
        if (m == 0) return src;
        var W = src.SizeX; var H = src.SizeZ;
        var nw = (m == 1 || m == 3) ? H : W;
        var nh = (m == 1 || m == 3) ? W : H;
        var map = new Dictionary<(int DX, int DZ), byte[]>();
        foreach (var (relative, payload) in src.Chunks)
        {
            var dx = relative.DX; var dz = relative.DZ;
            var ndx = m switch { 1 => H - 1 - dz, 2 => W - 1 - dx, 3 => dz, 4 => W - 1 - dx, _ => dx };
            var ndz = m switch { 1 => dx, 2 => H - 1 - dz, 3 => W - 1 - dx, 4 => dz, 5 => H - 1 - dz, _ => dz };
            map[(ndx, ndz)] = ApplyClipboardTransform(payload, mode, ndx, ndz);
        }
        return new ChunkClipboard
        {
            MinChunkX = src.MinChunkX,
            MinChunkZ = src.MinChunkZ,
            SizeX = nw,
            SizeZ = nh,
            YMin = src.YMin,
            YMax = src.YMax,
            FullHeight = src.FullHeight,
            SourceLabel = src.SourceLabel,
            Chunks = map,
        };
    }
}
