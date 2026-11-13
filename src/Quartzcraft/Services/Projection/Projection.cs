using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Projection;

public enum ProjectionFormat { Litematica, Sponge, Structure, Mcedit, Unknown }

/// <summary>
/// 一份投影文件解析后的结果。
///
/// 方块用 <see cref="ushort"/> 存调色板索引（0 = 空气），比字典省内存也快得多：
/// 一个 200×100×200 的建筑就是 400 万格 × 2 字节 = 8 MB，完全扛得住。
/// </summary>
public sealed class Projection
{
    public string Name { get; set; } = "未命名投影";
    public string? Author { get; set; }
    public string? SourcePath { get; set; }
    public ProjectionFormat Format { get; set; }

    public int SizeX { get; set; }
    public int SizeY { get; set; }
    public int SizeZ { get; set; }

    /// <summary>原文件的数据版本（写回 .schem 时用；拿不到就按 1.21 估一个）。</summary>
    public int DataVersion { get; set; } = 3955;

    /// <summary>0 表示空气，其余为 <see cref="Palette"/> 下标 + 1。</summary>
    public ushort[] Blocks { get; set; } = Array.Empty<ushort>();
    public string[] Palette { get; set; } = Array.Empty<string>();

    public long NonAirCount { get; private set; }
    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public int Index(int x, int y, int z) => (y * SizeZ + z) * SizeX + x;

    public ushort At(int x, int y, int z)
    {
        if (x < 0 || y < 0 || z < 0 || x >= SizeX || y >= SizeY || z >= SizeZ) return 0;
        return Blocks[(y * SizeZ + z) * SizeX + x];
    }

    public string? BlockName(int x, int y, int z)
    {
        var v = At(x, y, z);
        return v == 0 ? null : Palette[v - 1];
    }

    /// <summary>把方块名加进调色板（已存在就直接返回），返回 0 起始的调色板下标。</summary>
    public int AddPalette(string name)
    {
        for (var i = 0; i < Palette.Length; i++)
            if (string.Equals(Palette[i], name, StringComparison.Ordinal)) return i;
        var arr = new string[Palette.Length + 1];
        Array.Copy(Palette, arr, Palette.Length);
        arr[^1] = name;
        Palette = arr;
        return Palette.Length - 1;
    }

    public void RebuildCounts()
    {
        Counts.Clear();
        long nonAir = 0;
        var display = new string[Palette.Length];
        for (var i = 0; i < Palette.Length; i++) display[i] = BlockShape.BaseName(Palette[i]);

        foreach (var v in Blocks)
        {
            if (v == 0) continue;
            nonAir++;
            var name = v - 1 < display.Length ? display[v - 1] : "unknown";
            // 材料列表按方块种类合并，别让 [facing=north] 这种状态把同一种方块拆成好几行
            Counts[name] = Counts.TryGetValue(name, out var n) ? n + 1 : 1;
        }
        NonAirCount = nonAir;
    }
}

public static class ProjectionLoader
{
    /// <summary>上限：再大就是整张地图了，软件光栅化扛不住。</summary>
    private const long MaxVolume = 48L * 1024 * 1024;

    public static Projection Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到投影文件", path);
        var head = Peek(path);
        if (!head) throw new InvalidDataException("这个文件不是 NBT 格式（可能不是投影，或者是压缩过的压缩包）");

        var root = NbtIO.ReadFile(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var format = Detect(root, path);

        var proj = format switch
        {
            ProjectionFormat.Litematica => ReadLitematica(root, path),
            ProjectionFormat.Sponge => ReadSponge(root, path),
            ProjectionFormat.Structure => ReadStructure(root, path),
            ProjectionFormat.Mcedit => ReadMcedit(root, path),
            _ => throw new InvalidDataException("认不出这个投影格式，目前支持 .litematic / .schem / .nbt / .schematic"),
        };

        proj.Name = string.IsNullOrWhiteSpace(name) ? proj.Name : name;
        proj.SourcePath = path;
        proj.Format = format;
        proj.RebuildCounts();

        if (Environment.GetEnvironmentVariable("QC_PROJ_DEBUG") == "1")
        {
            Core.Log.Info("Proj", $"palette {proj.Palette.Length} 种 / {proj.NonAirCount} 方块");
            foreach (var kv in proj.Counts.OrderByDescending(kv => kv.Value))
                Core.Log.Info("Proj", $"  {kv.Value,6}  {kv.Key}");
        }
        return proj;
    }

    private static bool Peek(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var a = fs.ReadByte();
            var b = fs.ReadByte();
            // gzip
            if (a == 0x1F && b == 0x8B) return true;
            // 未压缩 NBT：第一个字节是 TAG_Compound(10)，随后是 2 字节名字长度
            if (a == 0x0A) return true;
            // zlib
            if (a == 0x78) return true;
            return false;
        }
        catch { return false; }
    }

    private static ProjectionFormat Detect(NbtCompound root, string path)
    {
        if (root["Regions"] is NbtCompound) return ProjectionFormat.Litematica;
        if (root["BlockData"] is NbtByteArray || root["Blocks"] is NbtByteArray && root["Palette"] is NbtCompound) return ProjectionFormat.Sponge;
        if (root["palette"] is NbtList && root["blocks"] is NbtList) return ProjectionFormat.Structure;
        if (root["Blocks"] is NbtByteArray) return ProjectionFormat.Mcedit;
        if (root["Schematic"] is NbtCompound) return Detect((NbtCompound)root["Schematic"]!, path);

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".litematic" => ProjectionFormat.Litematica,
            ".schem" => ProjectionFormat.Sponge,
            _ => ProjectionFormat.Unknown,
        };
    }

    // ------------------------------------------------------------ Litematica

    private sealed class Region
    {
        public int X, Y, Z, SX, SY, SZ;
        public string[] Palette = Array.Empty<string>();
        public long[] States = Array.Empty<long>();
        public int Bits;
    }

    private static Projection ReadLitematica(NbtCompound root, string path)
    {
        var regionsRoot = root.GetCompound("Regions");
        var parsed = new List<Region>();

        foreach (var (_, tag) in regionsRoot.Children)
        {
            if (tag is not NbtCompound region) continue;
            var pos = region.GetCompound("Position");
            var size = region.GetCompound("Size");
            pos.TryGetInt("x", out var px); pos.TryGetInt("y", out var py); pos.TryGetInt("z", out var pz);
            size.TryGetInt("x", out var sx); size.TryGetInt("y", out var sy); size.TryGetInt("z", out var sz);

            var ax = Math.Abs(sx); var ay = Math.Abs(sy); var az = Math.Abs(sz);
            if (ax == 0 || ay == 0 || az == 0) continue;

            // 负尺寸表示方向反了，起点要跟着挪
            var x0 = sx >= 0 ? px : px + sx + 1;
            var y0 = sy >= 0 ? py : py + sy + 1;
            var z0 = sz >= 0 ? pz : pz + sz + 1;

            var paletteList = region["BlockStatePalette"] as NbtList;
            var palette = new string[paletteList?.Items.Count ?? 1];
            if (paletteList is not null)
            {
                for (var i = 0; i < paletteList.Items.Count; i++)
                {
                    var entry = paletteList.Items[i] as NbtCompound;
                    palette[i] = entry is not null && entry.TryGetString("Name", out var n) ? n : "minecraft:air";
                }
            }
            else palette[0] = "minecraft:air";

            var states = (region["BlockStates"] as NbtLongArray)?.Value ?? Array.Empty<long>();
            var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(Math.Max(2, palette.Length))));

            parsed.Add(new Region
            {
                X = x0, Y = y0, Z = z0,
                SX = ax, SY = ay, SZ = az,
                Palette = palette, States = states, Bits = bits,
            });
        }

        if (parsed.Count == 0) throw new InvalidDataException("这个投影里没有任何区域，可能是空文件");

        var minX = parsed.Min(r => r.X);
        var minY = parsed.Min(r => r.Y);
        var minZ = parsed.Min(r => r.Z);
        var maxX = parsed.Max(r => r.X + r.SX);
        var maxY = parsed.Max(r => r.Y + r.SY);
        var maxZ = parsed.Max(r => r.Z + r.SZ);

        var sizeX = maxX - minX;
        var sizeY = maxY - minY;
        var sizeZ = maxZ - minZ;
        if ((long)sizeX * sizeY * sizeZ > MaxVolume)
            throw new InvalidDataException($"投影太大（{sizeX}×{sizeY}×{sizeZ}），软件渲染撑不住");

        var proj = new Projection { SizeX = sizeX, SizeY = sizeY, SizeZ = sizeZ };
        var paletteIndex = new Dictionary<string, ushort>(StringComparer.Ordinal) { ["minecraft:air"] = 0 };
        var names = new List<string>();

        ushort Intern(string name)
        {
            if (name is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air") return 0;
            if (paletteIndex.TryGetValue(name, out var id)) return id;
            names.Add(name);
            id = (ushort)names.Count;
            paletteIndex[name] = id;
            return id;
        }

        proj.Blocks = new ushort[(long)sizeX * sizeY * sizeZ];

        foreach (var r in parsed)
        {
            var total = (long)r.SX * r.SY * r.SZ;
            var mask = (1L << r.Bits) - 1;
            var ox = r.X - minX;
            var oy = r.Y - minY;
            var oz = r.Z - minZ;

            for (long i = 0; i < total && i * r.Bits / 64 + 1 <= r.States.Length + 1; i++)
            {
                var bit = i * r.Bits;
                var idx = (int)(bit >> 6);
                var off = (int)(bit & 63);
                if (idx >= r.States.Length) break;
                long value = (long)((ulong)r.States[idx] >> off);
                if (off + r.Bits > 64 && idx + 1 < r.States.Length)
                    value |= r.States[idx + 1] << (64 - off);
                var stateId = (int)(value & mask);
                if (stateId <= 0 || stateId >= r.Palette.Length) continue;

                var lx = (int)(i % r.SX);
                var rest = i / r.SX;
                var lz = (int)(rest % r.SZ);
                var ly = (int)(rest / r.SZ);

                var id = Intern(r.Palette[stateId]);
                if (id == 0) continue;
                var gx = ox + lx;
                var gy = oy + ly;
                var gz = oz + lz;
                if (gx < 0 || gy < 0 || gz < 0 || gx >= sizeX || gy >= sizeY || gz >= sizeZ) continue;
                proj.Blocks[(gy * sizeZ + gz) * sizeX + gx] = id;
            }
        }

        proj.Palette = names.ToArray();

        var meta = root.GetCompound("Metadata");
        if (meta.TryGetString("Name", out var metaName) && !string.IsNullOrWhiteSpace(metaName)) proj.Name = metaName;
        if (meta.TryGetString("Author", out var author)) proj.Author = author;
        return proj;
    }

    // ------------------------------------------------------------ Sponge .schem

    private static Projection ReadSponge(NbtCompound root, string path)
    {
        root.TryGetInt("Width", out var w);
        root.TryGetInt("Height", out var h);
        root.TryGetInt("Length", out var l);
        if (w <= 0 || h <= 0 || l <= 0) throw new InvalidDataException("投影尺寸不合法");

        var paletteCompound = root.GetCompound("Palette");
        var byId = new Dictionary<int, string>();
        var names = new List<string>();
        var ids = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var maxId = 0;

        foreach (var (name, tag) in paletteCompound.Children)
        {
            if (tag is not NbtInt num) continue;
            byId[num.Value] = name;
            if (name is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air") continue;
            if (ids.ContainsKey(name)) continue;
            names.Add(name);
            ids[name] = (ushort)names.Count;
            if (num.Value > maxId) maxId = num.Value;
        }

        var data = (root["BlockData"] as NbtByteArray)?.Value;
        if (data is null) data = (root["Blocks"] as NbtByteArray)?.Value;
        if (data is null) throw new InvalidDataException("投影里没有方块数据");

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l };
        if ((long)w * h * l > MaxVolume) throw new InvalidDataException($"投影太大（{w}×{h}×{l}）");
        proj.Blocks = new ushort[(long)w * h * l];

        var pos = 0;
        var total = (long)w * h * l;
        for (long i = 0; i < total; i++)
        {
            if (pos >= data.Length) break;
            var value = 0;
            var shift = 0;
            while (pos < data.Length)
            {
                var b = data[pos++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 35) break;
            }

            if (!byId.TryGetValue(value, out var blockName)) continue;
            if (!ids.TryGetValue(blockName, out var id) || id == 0) continue;

            var x = (int)(i % w);
            var rest = i / w;
            var z = (int)(rest % l);
            var y = (int)(rest / l);
            proj.Blocks[(y * l + z) * w + x] = id;
        }

        proj.Palette = names.ToArray();
        return proj;
    }

    // ------------------------------------------------------------ 结构方块 .nbt

    private static Projection ReadStructure(NbtCompound root, string path)
    {
        var sizeList = root["size"] as NbtList;
        if (sizeList is null || sizeList.Items.Count < 3) throw new InvalidDataException("结构文件缺少尺寸信息");
        var w = (sizeList.Items[0] as NbtInt)?.Value ?? 0;
        var h = (sizeList.Items[1] as NbtInt)?.Value ?? 0;
        var l = (sizeList.Items[2] as NbtInt)?.Value ?? 0;
        if (w <= 0 || h <= 0 || l <= 0) throw new InvalidDataException("结构尺寸不合法");

        var paletteList = root["palette"] as NbtList;
        var palette = new string[paletteList?.Items.Count ?? 0];
        var names = new List<string>();
        var ids = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (var i = 0; i < palette.Length; i++)
        {
            var entry = paletteList!.Items[i] as NbtCompound;
            palette[i] = entry is not null && entry.TryGetString("Name", out var n) ? n : "minecraft:air";
            if (palette[i] is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air") continue;
            if (ids.ContainsKey(palette[i])) continue;
            names.Add(palette[i]);
            ids[palette[i]] = (ushort)names.Count;
        }

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l };
        if ((long)w * h * l > MaxVolume) throw new InvalidDataException($"结构太大（{w}×{h}×{l}）");
        proj.Blocks = new ushort[(long)w * h * l];

        foreach (var item in (root["blocks"] as NbtList)?.Items ?? new List<NbtTag>())
        {
            if (item is not NbtCompound block) continue;
            var posList = block["pos"] as NbtList;
            if (posList is null || posList.Items.Count < 3) continue;
            var x = (posList.Items[0] as NbtInt)?.Value ?? 0;
            var y = (posList.Items[1] as NbtInt)?.Value ?? 0;
            var z = (posList.Items[2] as NbtInt)?.Value ?? 0;
            var state = (block["state"] as NbtInt)?.Value ?? -1;
            if (state < 0 || state >= palette.Length) continue;
            if (!ids.TryGetValue(palette[state], out var id) || id == 0) continue;
            if (x < 0 || y < 0 || z < 0 || x >= w || y >= h || z >= l) continue;
            proj.Blocks[(y * l + z) * w + x] = id;
        }

        proj.Palette = names.ToArray();
        return proj;
    }

    // ------------------------------------------------------------ MCEdit .schematic

    /// <summary>老 schematic 用数字 ID，这里只映射最常见的几十种，其余当石头处理。</summary>
    private static readonly Dictionary<int, string> LegacyIds = new()
    {
        [1] = "minecraft:stone", [2] = "minecraft:grass_block", [3] = "minecraft:dirt",
        [4] = "minecraft:cobblestone", [5] = "minecraft:oak_planks", [7] = "minecraft:bedrock",
        [8] = "minecraft:water", [9] = "minecraft:water", [12] = "minecraft:sand",
        [13] = "minecraft:gravel", [14] = "minecraft:gold_ore", [15] = "minecraft:iron_ore",
        [16] = "minecraft:coal_ore", [17] = "minecraft:oak_log", [18] = "minecraft:oak_leaves",
        [20] = "minecraft:glass", [24] = "minecraft:sandstone", [35] = "minecraft:white_wool",
        [41] = "minecraft:gold_block", [42] = "minecraft:iron_block", [43] = "minecraft:smooth_stone",
        [45] = "minecraft:bricks", [49] = "minecraft:obsidian", [53] = "minecraft:oak_stairs",
        [54] = "minecraft:chest", [57] = "minecraft:diamond_block", [58] = "minecraft:crafting_table",
        [61] = "minecraft:furnace", [67] = "minecraft:cobblestone_stairs", [73] = "minecraft:redstone_ore",
        [79] = "minecraft:ice", [80] = "minecraft:snow_block", [82] = "minecraft:clay",
        [87] = "minecraft:netherrack", [89] = "minecraft:glowstone", [98] = "minecraft:stone_bricks",
        [121] = "minecraft:end_stone", [133] = "minecraft:emerald_block",
        [155] = "minecraft:quartz_block", [159] = "minecraft:white_terracotta",
        [162] = "minecraft:oak_log", [172] = "minecraft:terracotta", [179] = "minecraft:red_sandstone",
        [251] = "minecraft:white_concrete", [252] = "minecraft:white_concrete_powder",
    };

    private static Projection ReadMcedit(NbtCompound root, string path)
    {
        root.TryGetInt("Width", out var w);
        root.TryGetInt("Height", out var h);
        root.TryGetInt("Length", out var l);
        if (w <= 0 || h <= 0 || l <= 0) throw new InvalidDataException("投影尺寸不合法");

        var blocks = (root["Blocks"] as NbtByteArray)?.Value;
        if (blocks is null) throw new InvalidDataException("投影里没有方块数据");
        var add = (root["AddBlocks"] as NbtByteArray)?.Value;

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l };
        if ((long)w * h * l > MaxVolume) throw new InvalidDataException($"投影太大（{w}×{h}×{l}）");
        proj.Blocks = new ushort[(long)w * h * l];

        var names = new List<string>();
        var ids = new Dictionary<string, ushort>(StringComparer.Ordinal);

        ushort Intern(string name)
        {
            if (ids.TryGetValue(name, out var id)) return id;
            names.Add(name);
            id = (ushort)names.Count;
            ids[name] = id;
            return id;
        }

        for (var i = 0; i < blocks.Length && i < proj.Blocks.Length; i++)
        {
            int blockId = blocks[i] & 0xFF;
            if (add is not null && i / 2 < add.Length)
            {
                var extra = add[i / 2];
                blockId |= (i % 2 == 0 ? (extra & 0x0F) : (extra >> 4) & 0x0F) << 8;
            }
            if (blockId == 0) continue;
            var name = LegacyIds.TryGetValue(blockId, out var n) ? n : "minecraft:stone";
            proj.Blocks[i] = Intern(name);
        }

        proj.Palette = names.ToArray();
        return proj;
    }
}
