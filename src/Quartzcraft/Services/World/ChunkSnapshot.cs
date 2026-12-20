using System;
using System.Collections.Generic;
using Quartzcraft.Core;
using Quartzcraft.Services.Projection;

namespace Quartzcraft.Services.World;

/// <summary>
/// 从区块 NBT 里提炼出「地图上看得见的那点信息」。
///
/// 完整的区块 NBT 几十上百 KB，画一张 256×256 区块的图要读几万个 —— 全留着内存会炸，
/// 所以每个区块只留：地表代表色、方块名、生成状态、玩家活动时长。
/// </summary>
public sealed class ChunkSnapshot
{
    /// <summary>区块坐标（不是方块坐标，方块 = 区块 × 16）。</summary>
    public int X { get; init; }
    public int Z { get; init; }

    /// <summary>生成状态，新版本形如 <c>minecraft:full</c>，旧版本是 <c>full</c>。</summary>
    public string Status { get; init; } = "";

    /// <summary>玩家在这个区块里待过的总 tick。&gt; 0 说明这里被真正访问过。</summary>
    public long InhabitedTime { get; init; }

    /// <summary>最后一次更新的游戏时间。</summary>
    public long LastUpdate { get; init; }

    /// <summary>地表代表色（ARGB）。</summary>
    public uint SurfaceArgb { get; init; } = 0xFF606060;

    /// <summary>取样点里出现最多的地表方块。</summary>
    public string SurfaceBlock { get; init; } = "";

    public int DataVersion { get; init; }

    /// <summary>区块里的实体数量 / 方块实体数量（地图叠加层与筛选会用到）。</summary>
    public int EntityCount { get; init; }
    public int BlockEntityCount { get; init; }

    /// <summary>地图上标记「已改动」用的位。</summary>
    public bool IsFull => Status.Length == 0 || Status is "full" or "minecraft:full";
    public bool Inhabited => InhabitedTime > 0;

    public static ChunkSnapshot Parse(byte[] nbt, int chunkX, int chunkZ)
    {
        var root = NbtIO.ReadBytes(nbt);
        return Parse(root, chunkX, chunkZ);
    }

    public static ChunkSnapshot Parse(NbtCompound root, int chunkX, int chunkZ)
    {
        // 1.18 起 section 直接挂在根上；1.17 及更早包了一层 Level
        var body = root["Level"] as NbtCompound ?? root;

        var status = "";
        if (root.TryGetString("Status", out var s)) status = s;
        else if (body.TryGetString("Status", out var s2)) status = s2;

        var inhabited = body.TryGetLong("InhabitedTime", out var it) ? it : 0;
        var lastUpdate = body.TryGetLong("LastUpdate", out var lu) ? lu : 0;
        var dataVersion = root.TryGetInt("DataVersion", out var dv) ? dv : 0;
        var entityCount = (root["entities"] as NbtList ?? body["entities"] as NbtList ?? body["Entities"] as NbtList)?.Items.Count ?? 0;
        var blockEntityCount = (root["block_entities"] as NbtList ?? body["block_entities"] as NbtList ?? body["TileEntities"] as NbtList)?.Items.Count ?? 0;

        var sections = ReadSections(root, body);
        var heights = ReadHeightmap(root, body);

        // 取样 5 个点（四角 + 中心）：16 列取平均已经能代表这个区块的「地表长相」，
        // 再多也不会让 1 像素的格子更好看，只会拖慢全图刷新。
        int[] sampleX = { 4, 12, 4, 12, 8 };
        int[] sampleZ = { 4, 4, 12, 12, 8 };

        long ar = 0, ag = 0, ab = 0;
        var counted = 0;
        var names = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < sampleX.Length; i++)
        {
            var (block, _) = ResolveSurface(sections, heights, sampleX[i], sampleZ[i]);
            if (block is null) continue;
            var argb = BlockTextures.FallbackColor(block);
            ar += (argb >> 16) & 0xFF;
            ag += (argb >> 8) & 0xFF;
            ab += argb & 0xFF;
            counted++;
            names.TryGetValue(block, out var n);
            names[block] = n + 1;
        }

        uint color = 0xFF606060;
        var topBlock = "";
        if (counted > 0)
        {
            var r = (byte)(ar / counted);
            var g = (byte)(ag / counted);
            var b = (byte)(ab / counted);
            color = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        var best = 0;
        foreach (var (name, n) in names)
        {
            if (n <= best) continue;
            best = n;
            topBlock = name;
        }

        return new ChunkSnapshot
        {
            X = chunkX,
            Z = chunkZ,
            Status = status,
            InhabitedTime = inhabited,
            LastUpdate = lastUpdate,
            SurfaceArgb = color,
            SurfaceBlock = topBlock,
            DataVersion = dataVersion,
            EntityCount = entityCount,
            BlockEntityCount = blockEntityCount,
        };
    }

    /// <summary>取地表方块：优先用高度图，取不到就从上往下扫 section。</summary>
    private static (string? Block, int Y) ResolveSurface(
        Dictionary<int, Section> sections, int[]? heights, int x, int z)
    {
        var heightIndex = z * 16 + x;
        if (heights is not null && heights.Length > heightIndex)
        {
            for (var y = heights[heightIndex] - 1; y >= heights[heightIndex] - 4; y--)
            {
                var block = BlockAt(sections, x, y, z);
                if (block is null) continue;
                if (IsAir(block)) continue;
                return (block, y);
            }
        }

        // 高度图缺失、数值不可信或那段全是空气：从最高的 section 顶逐格往下扫。
        // 以前只看最高 section 的 5 格 —— 超平坦世界 / 方块都在地板附近时永远落空，
        // 整张地图会变成默认灰。
        var top = int.MinValue;
        var bottom = int.MaxValue;
        foreach (var sectionY in sections.Keys)
        {
            if (sectionY > top) top = sectionY;
            if (sectionY < bottom) bottom = sectionY;
        }
        if (top == int.MinValue) return (null, 0);

        for (var y = (top << 4) + 15; y >= bottom << 4; y--)
        {
            var block = BlockAt(sections, x, y, z);
            if (block is null || IsAir(block)) continue;
            return (block, y);
        }
        return (null, 0);
    }

    private static bool IsAir(string block) =>
        block is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air" or "air" or "cave_air" or "void_air";

    private sealed class Section
    {
        public int Y;
        public string[] Palette = Array.Empty<string>();
        public long[]? Data;
    }

    private static Dictionary<int, Section> ReadSections(NbtCompound root, NbtCompound body)
    {
        var result = new Dictionary<int, Section>();
        var list = root["sections"] as NbtList ?? body["Sections"] as NbtList;
        if (list is null) return result;

        foreach (var item in list.Items)
        {
            if (item is not NbtCompound section) continue;
            if (!section.TryGetByte("Y", out var yByte)) continue;
            var y = (sbyte)yByte;

            // 现代格式：block_states { palette, data }；旧格式：Palette / BlockStates
            var states = section["block_states"] as NbtCompound;
            var paletteList = (states?["palette"] as NbtList) ?? (section["Palette"] as NbtList);
            if (paletteList is null || paletteList.Items.Count == 0) continue;

            var palette = new string[paletteList.Items.Count];
            for (var i = 0; i < palette.Length; i++)
            {
                palette[i] = paletteList.Items[i] is NbtCompound pc && pc.TryGetString("Name", out var name)
                    ? name
                    : "minecraft:air";
            }

            var data = (states?["data"] as NbtLongArray)?.Value
                       ?? (section["BlockStates"] as NbtLongArray)?.Value;

            result[y] = new Section { Y = y, Palette = palette, Data = data };
        }
        return result;
    }

    private static string? BlockAt(Dictionary<int, Section> sections, int x, int y, int z)
    {
        var sectionY = y >> 4;
        if (!sections.TryGetValue(sectionY, out var section)) return null;

        var index = (y & 15) * 256 + (z & 15) * 16 + (x & 15);
        if (section.Data is null || section.Palette.Length == 1) return section.Palette[0];

        // 每个条目占 bits 位，且不跨 long 边界（1.16 起的规则）
        var bits = Math.Max(4, BitsNeeded(section.Palette.Length));
        var perLong = 64 / bits;
        var longIndex = index / perLong;
        if (longIndex >= section.Data.Length) return null;
        var offset = (index % perLong) * bits;
        var mask = (1L << bits) - 1;
        var value = (int)((section.Data[longIndex] >> offset) & mask);
        return value >= 0 && value < section.Palette.Length ? section.Palette[value] : null;
    }

    private static int BitsNeeded(int count)
    {
        var bits = 0;
        while ((1 << bits) < count) bits++;
        return bits;
    }

    /// <summary>
    /// 高度图：256 项、每项 9 位、允许跨 long。MODERN 版本给的是「地表上方第一个空气的 Y」。
    /// </summary>
    private static int[]? ReadHeightmap(NbtCompound root, NbtCompound body)
    {
        var maps = root["Heightmaps"] as NbtCompound ?? body["Heightmaps"] as NbtCompound;
        if (maps is null) return null;

        var data = (maps["WORLD_SURFACE"] as NbtLongArray)?.Value
                   ?? (maps["MOTION_BLOCKING"] as NbtLongArray)?.Value;
        if (data is null || data.Length == 0) return null;

        var heights = new int[256];
        for (var i = 0; i < 256; i++)
        {
            var bit = i * 9;
            var startLong = bit >> 6;
            var startOffset = bit & 63;
            if (startLong >= data.Length) { heights[i] = 0; continue; }

            long value = (long)((ulong)data[startLong] >> startOffset);
            if (startOffset > 55 && startLong + 1 < data.Length)
                value |= data[startLong + 1] << (64 - startOffset);
            heights[i] = (int)(value & 0x1FF);
        }
        return heights;
    }
}
