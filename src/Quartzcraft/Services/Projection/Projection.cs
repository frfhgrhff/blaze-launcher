using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Projection;

public enum ProjectionFormat { Litematica, Sponge, Structure, Mcedit, Unknown }

/// <summary>
/// 本程序自己的投影格式版本（和外部 Sponge / Litematica 的版本号分开算）。
///
/// v1：早期版本，写成 Sponge v1/v2（方块数据在平铺的 BlockData 里）。
/// v2：当前版本，写成 Sponge v3（方块数据挪进 Blocks 复合标签），
///     并保留 Metadata / DataVersion，旧版读进来都走「升级到 v2」这条路。
/// </summary>
public static class ProjectionFormatVersion
{
    /// <summary>当前最新格式版本。</summary>
    public const int Current = 2;
    /// <summary>能识别的最老格式版本。</summary>
    public const int Oldest = 1;

    /// <summary>判断一份投影属于哪个「本程序格式版本」。</summary>
    public static int Detect(Projection proj) => proj.Format switch
    {
        // Sponge v3 的方块数据在 Blocks 复合标签里，就是本程序的 v2
        ProjectionFormat.Sponge when proj.FormatVersion >= 3 => 2,
        // Sponge v1/v2、Litematica、结构方块、MCEdit 都按 v1 处理，可升级
        _ => 1,
    };

    /// <summary>本程序版本 → 落盘时用的 Sponge 版本。</summary>
    public static int WireVersion(int appVersion) => appVersion >= Current ? 3 : 2;

    /// <summary>给人看的版本描述，例如「Breeze 投影 v2（Sponge v3）」。</summary>
    public static string Describe(Projection proj)
    {
        var app = Detect(proj);
        var wire = proj.Format switch
        {
            ProjectionFormat.Sponge => $"Sponge v{proj.FormatVersion}",
            ProjectionFormat.Litematica => $"Litematica v{proj.FormatVersion}",
            ProjectionFormat.Structure => "结构方块 v1",
            ProjectionFormat.Mcedit => "MCEdit",
            _ => "未知格式",
        };
        return $"Breeze 投影 v{app}（{wire}）";
    }

    /// <summary>外部格式名 + 版本，例如「Sponge v3」。</summary>
    public static string FormatName(ProjectionFormat format) => format switch
    {
        ProjectionFormat.Litematica => "Litematica",
        ProjectionFormat.Sponge => "Sponge",
        ProjectionFormat.Structure => "结构方块",
        ProjectionFormat.Mcedit => "MCEdit",
        _ => "未知",
    };
}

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

    /// <summary>源文件的格式版本：Sponge 1/2/3、Litematica 5/6、MCEdit（无版本记 0）。</summary>
    public int FormatVersion { get; set; }

    /// <summary>读文件时遇到、但没映射出来的方块（名字 → 出现次数）。用来出转换报告，绝不静默丢。</summary>
    public Dictionary<string, int> Unsupported { get; } = new(StringComparer.Ordinal);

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

    /// <summary>该列最高一个非空气方块所在的 Y；整列是空气返回 -1。</summary>
    public int ColumnTop(int x, int z)
    {
        if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return -1;
        for (var y = SizeY - 1; y >= 0; y--)
            if (Blocks[(y * SizeZ + z) * SizeX + x] != 0) return y;
        return -1;
    }

    /// <summary>该列实际有多少个非空气方块（柱子高度不能统一按包围盒算）。</summary>
    public int ColumnBlocks(int x, int z)
    {
        if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return 0;
        var n = 0;
        for (var y = 0; y < SizeY; y++)
            if (Blocks[(y * SizeZ + z) * SizeX + x] != 0) n++;
        return n;
    }

    /// <summary>
    /// 该列的实际「实心高度」（1/16 格）。整方块算 16，半砖算 8，雪层按层数算，
    /// 这样即使做「实心柱」视图，柱子也不会比真实方块高。
    /// </summary>
    public int ColumnFill16(int x, int z)
    {
        if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return 0;
        var h = 0;
        for (var y = 0; y < SizeY; y++)
        {
            var v = Blocks[(y * SizeZ + z) * SizeX + x];
            if (v == 0) continue;
            var name = v - 1 < Palette.Length ? Palette[v - 1] : "minecraft:stone";
            h += BlockShape.MaxHeight16(name);
        }
        return h;
    }

    /// <summary>该列有方块、且最高点在这个 Y 范围内 → true（分层查看用）。</summary>
    public bool ColumnHasBlockIn(int x, int z, int yFrom, int yTo)
    {
        if (x < 0 || z < 0 || x >= SizeX || z >= SizeZ) return false;
        var from = Math.Max(0, yFrom);
        var to = Math.Min(SizeY - 1, yTo);
        for (var y = from; y <= to; y++)
            if (Blocks[(y * SizeZ + z) * SizeX + x] != 0) return true;
        return false;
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
            ProjectionFormat.Litematica => ReadLitematica(root),
            ProjectionFormat.Sponge => ReadSponge(root),
            ProjectionFormat.Structure => ReadStructure(root),
            ProjectionFormat.Mcedit => ReadMcedit(root),
            _ => throw new InvalidDataException("认不出这个投影格式，目前支持 .litematic / .schem / .nbt / .schematic"),
        };

        proj.Name = string.IsNullOrWhiteSpace(name) ? proj.Name : name;
        proj.SourcePath = path;
        proj.Format = format;
        proj.RebuildCounts();

        if (Environment.GetEnvironmentVariable("QC_PROJ_DEBUG") == "1")
        {
            Core.Log.Info("Proj", $"格式 {format} v{proj.FormatVersion} / 调色板 {proj.Palette.Length} 种 / {proj.NonAirCount} 方块");
            if (proj.Unsupported.Count > 0)
                Core.Log.Info("Proj", "未识别：" + string.Join("、", proj.Unsupported.Select(kv => $"{kv.Key}×{kv.Value}")));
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
        // Sponge v3：方块数据挪进了 Blocks 复合标签（Palette + Data）
        if (root["Blocks"] is NbtCompound) return ProjectionFormat.Sponge;
        if (root["BlockData"] is NbtByteArray || root["Blocks"] is NbtByteArray && root["Palette"] is NbtCompound) return ProjectionFormat.Sponge;
        if (root["palette"] is NbtList && root["blocks"] is NbtList) return ProjectionFormat.Structure;
        if (root["Blocks"] is NbtByteArray) return ProjectionFormat.Mcedit;
        if (root["Schematic"] is NbtCompound) return Detect((NbtCompound)root["Schematic"]!, path);

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".litematic" => ProjectionFormat.Litematica,
            ".schem" => ProjectionFormat.Sponge,
            ".schematic" => ProjectionFormat.Mcedit,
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

    private static Projection ReadLitematica(NbtCompound root)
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
                    palette[i] = StateName(paletteList.Items[i] as NbtCompound);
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
        root.TryGetInt("Version", out var liteVersion);
        proj.FormatVersion = liteVersion;
        root.TryGetInt("MinecraftDataVersion", out var dataVersion);
        if (dataVersion > 0) proj.DataVersion = dataVersion;
        return proj;
    }

    /// <summary>
    /// 把调色板里的 {Name, Properties} 还原成 "minecraft:oak_stairs[facing=east,half=bottom]"。
    /// 不带上属性的话，所有楼梯都会朝北、所有半砖都会落在下半 —— 形状就全错了。
    /// </summary>
    private static string StateName(NbtCompound? entry)
    {
        if (entry is null || !entry.TryGetString("Name", out var n) || string.IsNullOrWhiteSpace(n))
            return "minecraft:air";
        if (entry["Properties"] is not NbtCompound props || props.Children.Count == 0) return n;

        var sb = new StringBuilder(n).Append('[');
        var first = true;
        foreach (var (key, tag) in props.Children)
        {
            if (tag is not NbtString s) continue;
            if (!first) sb.Append(',');
            sb.Append(key).Append('=').Append(s.Value);
            first = false;
        }
        return sb.Append(']').ToString();
    }

    // ------------------------------------------------------------ Sponge .schem

    private static Projection ReadSponge(NbtCompound root)
    {
        root.TryGetInt("Width", out var w);
        root.TryGetInt("Height", out var h);
        root.TryGetInt("Length", out var l);
        if (w <= 0 || h <= 0 || l <= 0) throw new InvalidDataException("投影尺寸不合法");

        // v3 把方块数据放进了 Blocks 复合标签；v1 没有 Version 字段
        var blocksTag = root["Blocks"] as NbtCompound;
        var paletteCompound = (blocksTag?["Palette"] as NbtCompound) ?? root.GetCompound("Palette");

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

        var data = (blocksTag?["Data"] as NbtByteArray)?.Value
                   ?? (root["BlockData"] as NbtByteArray)?.Value
                   ?? (root["Blocks"] as NbtByteArray)?.Value;
        if (data is null) throw new InvalidDataException("投影里没有方块数据");

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l };
        if (blocksTag is not null) proj.FormatVersion = 3;
        else if (root.TryGetInt("Version", out var ver)) proj.FormatVersion = ver;
        else proj.FormatVersion = 1;
        root.TryGetInt("DataVersion", out var dataVersion);
        if (dataVersion > 0) proj.DataVersion = dataVersion;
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

    private static Projection ReadStructure(NbtCompound root)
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
            palette[i] = StateName(paletteList!.Items[i] as NbtCompound);
            if (palette[i] is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air") continue;
            if (ids.ContainsKey(palette[i])) continue;
            names.Add(palette[i]);
            ids[palette[i]] = (ushort)names.Count;
        }

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l, FormatVersion = 1 };
        root.TryGetInt("DataVersion", out var dataVersion);
        if (dataVersion > 0) proj.DataVersion = dataVersion;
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

    private static Projection ReadMcedit(NbtCompound root)
    {
        root.TryGetInt("Width", out var w);
        root.TryGetInt("Height", out var h);
        root.TryGetInt("Length", out var l);
        if (w <= 0 || h <= 0 || l <= 0) throw new InvalidDataException("投影尺寸不合法");

        var blocks = (root["Blocks"] as NbtByteArray)?.Value;
        if (blocks is null) throw new InvalidDataException("投影里没有方块数据");
        var add = (root["AddBlocks"] as NbtByteArray)?.Value;
        var meta = (root["Data"] as NbtByteArray)?.Value;

        var proj = new Projection { SizeX = w, SizeY = h, SizeZ = l, FormatVersion = 0 };
        if ((long)w * h * l > MaxVolume) throw new InvalidDataException($"投影太大（{w}×{h}×{l}）");
        proj.Blocks = new ushort[(long)w * h * l];

        var names = new List<string>();
        var ids = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var unknown = new Dictionary<int, int>();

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

            var data = meta is not null && i < meta.Length ? meta[i] & 0x0F : 0;
            var name = LegacyState(blockId, data);
            if (name is null)
            {
                // 不认识的数字 ID：留成可辨认的名字并记进报告，绝不悄悄当成石头
                name = $"minecraft:unknown_legacy_{blockId}";
                unknown[blockId] = unknown.TryGetValue(blockId, out var n) ? n + 1 : 1;
            }
            proj.Blocks[i] = Intern(name);
        }

        proj.Palette = names.ToArray();
        foreach (var (id, count) in unknown)
            proj.Unsupported[$"minecraft:unknown_legacy_{id}（旧版数字 ID {id}，元数据 {0}）"] = count;
        return proj;
    }

    private static readonly Dictionary<int, string> LegacyStairs = new()
    {
        [53] = "minecraft:oak_stairs", [67] = "minecraft:cobblestone_stairs",
        [108] = "minecraft:brick_stairs", [109] = "minecraft:stone_brick_stairs",
        [114] = "minecraft:nether_brick_stairs", [128] = "minecraft:sandstone_stairs",
        [134] = "minecraft:spruce_stairs", [135] = "minecraft:birch_stairs",
        [136] = "minecraft:jungle_stairs", [156] = "minecraft:quartz_stairs",
        [163] = "minecraft:acacia_stairs", [164] = "minecraft:dark_oak_stairs",
        [180] = "minecraft:red_sandstone_stairs", [203] = "minecraft:purpur_stairs",
    };

    private static readonly Dictionary<int, string> LegacySlabs = new()
    {
        [44] = "minecraft:stone_slab", [126] = "minecraft:oak_slab",
        [182] = "minecraft:red_sandstone_slab", [205] = "minecraft:purpur_slab",
    };

    private static readonly Dictionary<int, string> LegacyDoors = new()
    {
        [64] = "minecraft:oak_door", [71] = "minecraft:iron_door",
        [193] = "minecraft:spruce_door", [194] = "minecraft:birch_door",
        [195] = "minecraft:jungle_door", [196] = "minecraft:acacia_door",
        [197] = "minecraft:dark_oak_door",
    };

    /// <summary>旧版（1.12 及以前）数字 ID + 元数据 → 现代方块状态。认不出来返回 null。</summary>
    private static string? LegacyState(int id, int data)
    {
        if (LegacyStairs.TryGetValue(id, out var stairs))
        {
            var facing = (data & 3) switch { 0 => "east", 1 => "west", 2 => "south", _ => "north" };
            var half = (data & 4) != 0 ? "top" : "bottom";
            return $"{stairs}[facing={facing},half={half},shape=straight,waterlogged=false]";
        }
        if (LegacySlabs.TryGetValue(id, out var slab))
        {
            if (id == 126) slab = "minecraft:oak_slab";
            var type = data is 8 or 9 ? "top" : data == 0 ? "bottom" : "double";
            return $"{slab}[type={type},waterlogged=false]";
        }
        if (LegacyDoors.TryGetValue(id, out var door))
        {
            var facing = (data & 3) switch { 0 => "east", 1 => "south", 2 => "west", _ => "north" };
            var half = (data & 8) != 0 ? "upper" : "lower";
            var open = (data & 4) != 0 ? "true" : "false";
            return $"{door}[facing={facing},half={half},hinge=left,open={open},powered=false]";
        }

        switch (id)
        {
            case 96: // 活板门
            {
                var facing = (data & 3) switch { 0 => "north", 1 => "south", 2 => "west", _ => "east" };
                var half = (data & 8) != 0 ? "top" : "bottom";
                var open = (data & 4) != 0 ? "true" : "false";
                return $"minecraft:oak_trapdoor[facing={facing},half={half},open={open},powered=false,waterlogged=false]";
            }
            case 85: return "minecraft:oak_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 188: return "minecraft:spruce_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 189: return "minecraft:birch_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 190: return "minecraft:jungle_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 191: return "minecraft:dark_oak_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 192: return "minecraft:acacia_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 113: return "minecraft:nether_brick_fence[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 139: return "minecraft:cobblestone_wall[east=false,north=false,south=false,up=true,west=false,waterlogged=false]";
            case 102: return "minecraft:glass_pane[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 101: return "minecraft:iron_bars[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 160: return "minecraft:white_stained_glass_pane[east=false,north=false,south=false,west=false,waterlogged=false]";
            case 17: // 原木（树皮方向）
            {
                var axis = data == 4 ? "x" : data == 8 ? "z" : "y";
                return $"minecraft:oak_log[axis={axis}]";
            }
            case 35: // 羊毛颜色
            {
                string[] colors = { "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray",
                    "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black" };
                return $"minecraft:{colors[Math.Clamp(data, 0, 15)]}_wool";
            }
            case 18: // 树叶种类
            {
                string[] kinds = { "oak", "spruce", "birch", "jungle" };
                return $"minecraft:{kinds[Math.Clamp(data & 3, 0, 3)]}_leaves[distance=7,persistent=true,waterlogged=false]";
            }
        }

        return LegacyIds.TryGetValue(id, out var n) ? n : null;
    }
}
