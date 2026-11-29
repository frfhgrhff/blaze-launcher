using System;
using System.Collections.Generic;

namespace Quartzcraft.Services.Projection;

/// <summary>1/16 单位下的轴对齐盒子：最小角 + 尺寸。</summary>
public readonly struct BlockBox
{
    public readonly byte X, Y, Z, W, H, D;

    public BlockBox(int x, int y, int z, int w, int h, int d)
    {
        X = (byte)Math.Clamp(x, 0, 16);
        Y = (byte)Math.Clamp(y, 0, 16);
        Z = (byte)Math.Clamp(z, 0, 16);
        W = (byte)Math.Clamp(w, 0, 16);
        H = (byte)Math.Clamp(h, 0, 16);
        D = (byte)Math.Clamp(d, 0, 16);
    }
}

/// <summary>
/// 一个盒子六个面该取贴图的哪一块（0..16 的纹理坐标，和原版模型里的 uv 一个意思）。
///
/// 台阶、楼梯、整方块用 Auto（贴合几何，正好是原版的做法：半砖侧面只取贴图下半）；
/// 栅栏立柱、玻璃板、铁栏杆这种「细杆」必须用中间一条（原版 uv 就是 6..10 / 7..9），
/// 否则会把整张 16×16 贴图横向压扁，看起来就是用户说的「整块拉伸」。
/// </summary>
public readonly struct BlockUv
{
    public readonly byte Mode;                 // 0 = 按几何自动，1 = 显式
    public readonly byte SU0, SV0, SU1, SV1;   // 四个竖直面（u 沿水平、v 沿竖直）
    public readonly byte HU0, HV0, HU1, HV1;   // 顶面 / 底面

    private BlockUv(byte mode, byte su0, byte sv0, byte su1, byte sv1, byte hu0, byte hv0, byte hu1, byte hv1)
    {
        Mode = mode; SU0 = su0; SV0 = sv0; SU1 = su1; SV1 = sv1; HU0 = hu0; HV0 = hv0; HU1 = hu1; HV1 = hv1;
    }

    /// <summary>跟着几何走（整方块、台阶、楼梯、地毯…）。</summary>
    public static readonly BlockUv Auto = default;

    /// <summary>细杆：侧面取 u0..u1 的竖条，顶面取对应的小方块。</summary>
    public static BlockUv Post(byte u0, byte u1)
        => new(1, u0, 0, u1, 16, u0, u0, u1, u1);

    /// <summary>竖直薄板（玻璃板 / 铁栏杆 / 梯子）：中间一条 + 顶面小方块。</summary>
    public static BlockUv Slat(byte u0, byte u1) => Post(u0, u1);

    /// <summary>整面都用整张贴图（门、活板门、火把这类原版就是拉伸的）。</summary>
    public static readonly BlockUv Full = new(1, 0, 0, 16, 16, 0, 0, 16, 16);
}

public enum BlockKind
{
    Cube,      // 整方块
    Surface,   // 15/16 高（耕地、泥土路径、草径）
    Slab,      // 台阶
    Stairs,    // 楼梯
    Fence,     // 栅栏
    Wall,      // 墙
    Pane,      // 玻璃板 / 铁栏杆
    Door,      // 门 / 活板门 / 栅栏门
    Plate,     // 压力板 / 地毯 / 雪层
    Small,     // 箱子 / 花盆 之类的小体积方块
    Flat,      // 红石粉 / 铁轨 / 睡莲：贴地的一片
    Cross,     // 植物：两片交叉面
    Fluid,     // 水 / 岩浆 / 气泡柱：顶面比整块低 2/16，半透明
    Empty,     // 纯装饰、不画（藤蔓、蜘蛛网…）
}

/// <summary>
/// 把「方块名 + 方块状态」翻译成真实的几何体积。
///
/// 投影只存方块 id，没有邻居连接信息，所以栅栏/玻璃板的横杆要现算：
/// 调用方把四周是否连通的位掩码传进来（1=+X 2=-X 4=+Z 8=-Z）。
/// </summary>
public static class BlockShape
{
    public const int LinkPosX = 1;
    public const int LinkNegX = 2;
    public const int LinkPosZ = 4;
    public const int LinkNegZ = 8;
    public const int LinkUp = 16;
    public const int LinkDown = 32;

    /// <summary>去掉命名空间与 [] 里的方块状态。</summary>
    public static string BaseName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var s = raw;
        var bracket = s.IndexOf('[');
        if (bracket > 0) s = s[..bracket];
        return s.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase) ? s[10..] : s;
    }

    /// <summary>直接找 [key=value] 里 value 是否等于期望值；找不到返回 false。</summary>
    public static bool HasProp(string raw, string key, string value)
    {
        var open = raw.IndexOf('[');
        if (open < 0) return false;
        var close = raw.IndexOf(']', open);
        var inner = close > open ? raw[(open + 1)..close] : raw[(open + 1)..];
        foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq].Trim();
            var v = part[(eq + 1)..].Trim();
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase) && v.Equals(value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>读一个整数型的方块状态，比如 age=5 / layers=3。</summary>
    public static int PropInt(string raw, string key, int fallback = 0)
    {
        var open = raw.IndexOf('[');
        if (open < 0) return fallback;
        var close = raw.IndexOf(']', open);
        var inner = close > open ? raw[(open + 1)..close] : raw[(open + 1)..];
        foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!part[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(part[(eq + 1)..].Trim(), out var v) ? v : fallback;
        }
        return fallback;
    }

    private static readonly HashSet<string> Plants = new(StringComparer.Ordinal)
    {
        "grass", "short_grass", "tall_grass", "fern", "large_fern", "dead_bush", "bush",
        "dandelion", "poppy", "blue_orchid", "allium", "azure_bluet", "red_tulip", "orange_tulip",
        "white_tulip", "pink_tulip", "oxeye_daisy", "cornflower", "lily_of_the_valley", "wither_rose",
        "torchflower", "sunflower", "lilac", "rose_bush", "peony", "sweet_berry_bush",
        "oak_sapling", "spruce_sapling", "birch_sapling", "jungle_sapling", "acacia_sapling",
        "dark_oak_sapling", "cherry_sapling", "mangrove_propagule", "bamboo_sapling",
        "red_mushroom", "brown_mushroom", "crimson_fungus", "warped_fungus",
        "wheat", "carrots", "potatoes", "beetroots", "sugar_cane", "kelp", "seagrass",
        "tall_seagrass", "nether_wart", "crimson_roots", "warped_roots", "nether_sprouts",
        "pink_petals", "torchflower_crop", "pitcher_crop", "pitcher_plant", "cactus_flower",
        "open_eyeblossom", "closed_eyeblossom", "leaf_litter", "wildflowers", "firefly_bush",
        "dripleaf", "small_dripleaf", "big_dripleaf_stem", "big_dripleaf",
        "azalea_bush", "flowering_azalea_bush",
        "fire", "soul_fire",
    };

    private static readonly HashSet<string> Flats = new(StringComparer.Ordinal)
    {
        "redstone_wire", "rail", "powered_rail", "detector_rail", "activator_rail",
        "lily_pad", "tripwire", "string", "scaffolding",
    };

    private static readonly HashSet<string> Skip = new(StringComparer.Ordinal)
    {
        "air", "cave_air", "void_air", "structure_void", "light", "barrier",
        "moving_piston", "cobweb",
    };

    private static readonly HashSet<string> SmallBlocks = new(StringComparer.Ordinal)
    {
        "chest", "trapped_chest", "ender_chest", "crafting_table", "cartography_table",
        "fletching_table", "smithing_table", "loom", "stonecutter", "grindstone", "barrel",
        "lectern", "composter", "cauldron", "water_cauldron", "powder_snow_cauldron",
        "lava_cauldron", "hopper", "enchanting_table", "brewing_stand", "beacon",
        "beacon_beam", "conduit", "bell", "anvil", "chipped_anvil", "damaged_anvil",
        "piston_head", "sea_pickle", "cocoa", "cake", "candle", "candle_cake",
        "soul_fire", "campfire", "soul_campfire", "decorated_pot",
    };

    public static BlockKind Classify(string raw)
    {
        var name = BaseName(raw);
        if (name.Length == 0) return BlockKind.Empty;
        if (Skip.Contains(name)) return BlockKind.Empty;
        if (Plants.Contains(name) || name.EndsWith("_sapling", StringComparison.Ordinal)
            || name.EndsWith("_flower", StringComparison.Ordinal)) return BlockKind.Cross;
        if (Flats.Contains(name)) return BlockKind.Flat;

        if (name is "torch" or "wall_torch" or "soul_torch" or "soul_wall_torch"
            or "redstone_torch" or "redstone_wall_torch") return BlockKind.Small;
        if (name is "lantern" or "soul_lantern" or "candle" or "flower_pot" or "chain"
            or "lever" or "end_rod" or "lightning_rod") return BlockKind.Small;
        if (name is "snow") return BlockKind.Plate;
        if (name is "farmland" or "dirt_path" or "grass_path") return BlockKind.Surface;
        if (name is "ladder" or "vine") return BlockKind.Flat;

        if (name.EndsWith("_slab", StringComparison.Ordinal)) return BlockKind.Slab;
        if (name is "repeater" or "comparator") return BlockKind.Plate;   // 2/16 厚的石板，不是整方块
        if (name.EndsWith("_stairs", StringComparison.Ordinal)) return BlockKind.Stairs;
        if (name.EndsWith("_fence", StringComparison.Ordinal)) return BlockKind.Fence;
        if (name.EndsWith("_fence_gate", StringComparison.Ordinal)) return BlockKind.Door;
        if (name.EndsWith("_wall", StringComparison.Ordinal)) return BlockKind.Wall;
        if (name.EndsWith("_pane", StringComparison.Ordinal) || name.EndsWith("_bars", StringComparison.Ordinal))
            return BlockKind.Pane;
        if (name.EndsWith("_door", StringComparison.Ordinal) || name.EndsWith("_trapdoor", StringComparison.Ordinal))
            return BlockKind.Door;
        if (name.EndsWith("_pressure_plate", StringComparison.Ordinal)) return BlockKind.Plate;
        if (name.EndsWith("_carpet", StringComparison.Ordinal)) return BlockKind.Plate;
        if (name is "water" or "flowing_water" or "bubble_column" or "lava" or "flowing_lava")
            return BlockKind.Fluid;
        if (name.EndsWith("_button", StringComparison.Ordinal)) return BlockKind.Small;
        if (name.EndsWith("_sign", StringComparison.Ordinal) || name.EndsWith("_banner", StringComparison.Ordinal))
            return BlockKind.Door;
        if (name.EndsWith("_bed", StringComparison.Ordinal)) return BlockKind.Plate;
        if (name.EndsWith("_head", StringComparison.Ordinal) || name.EndsWith("_skull", StringComparison.Ordinal))
            return BlockKind.Small;
        if (SmallBlocks.Contains(name)) return BlockKind.Small;

        return BlockKind.Cube;
    }

    /// <summary>整方块且不透光 —— 只有这种方块才会挡住邻居的面。</summary>
    public static bool IsOpaqueCube(string raw)    {
        if (Classify(raw) != BlockKind.Cube) return false;
        var name = BaseName(raw);
        return name is not ("glass" or "tinted_glass" or "ice" or "frosted_ice" or "slime_block"
            or "honey_block" or "water" or "lava" or "light") && !IsCutout(name);
    }

    /// <summary>叶子和玻璃这类「看着实心、其实有空」的方块，不当遮挡体。</summary>
    private static bool IsCutout(string name)
        => name.EndsWith("_leaves", StringComparison.Ordinal)
           || name.EndsWith("_glass", StringComparison.Ordinal)
           || name.StartsWith("glass", StringComparison.Ordinal)
           || name.Contains("_glass_", StringComparison.Ordinal)
           || name.EndsWith("_shulker_box", StringComparison.Ordinal)
           || name.EndsWith("_concrete_powder", StringComparison.Ordinal);

    private static readonly Dictionary<string, int> HeightCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 这个方块实际占多高（1/16 格，1..16）。交叉植物按满格算，空气算 0。
    /// 「实心柱」类视图必须用它逐块累加，不能统一按包围盒高度画。
    /// </summary>
    public static int MaxHeight16(string raw)
    {
        lock (HeightCache)
            if (HeightCache.TryGetValue(raw, out var cached)) return cached;

        var boxes = new List<BlockBox>(8);
        Build(raw, 0, boxes, out var cross);
        var h = cross ? 16 : 0;
        foreach (var b in boxes)
        {
            var top = b.Y + b.H;
            if (top > h) h = top;
        }
        h = Math.Clamp(h, 0, 16);
        lock (HeightCache) HeightCache[raw] = h;
        return h;
    }

    /// <summary>兼容旧调用：只要几何，不要 UV。</summary>
    public static void Build(string raw, int links, List<BlockBox> boxes, out bool cross)
        => Build(raw, links, boxes, null, out cross);

    /// <summary>
    /// 生成方块几何 + 每个盒子的贴图 uv。返回盒子列表；交叉植物会返回 <c>cross = true</c>（不生成盒子）。
    /// </summary>
    public static void Build(string raw, int links, List<BlockBox> boxes, List<BlockUv>? uvs, out bool cross)
    {
        cross = false;
        var kind = Classify(raw);
        var name = BaseName(raw);

        void Add(int x, int y, int z, int w, int h, int d, BlockUv uv = default)
        {
            boxes.Add(new BlockBox(x, y, z, w, h, d));
            uvs?.Add(uv);
        }

        switch (kind)
        {
            case BlockKind.Empty:
                return;

            case BlockKind.Cross:
                cross = true;
                return;

            case BlockKind.Cube:
                Add(0, 0, 0, 16, 16, 16);
                return;

            case BlockKind.Surface:
                // 耕地 / 泥土路径 / 草径：整体 15/16，顶面低一格（原版模型就是 0..15）
                Add(0, 0, 0, 16, 15, 16);
                return;

            case BlockKind.Flat:
            {
                if (name == "ladder")
                {
                    // 梯子：贴在 facing 那一侧的竖板，2/16 厚
                    if (HasProp(raw, "facing", "east")) Add(14, 0, 0, 2, 16, 16);
                    else if (HasProp(raw, "facing", "west")) Add(0, 0, 0, 2, 16, 16);
                    else if (HasProp(raw, "facing", "south")) Add(0, 0, 14, 16, 16, 2);
                    else Add(0, 0, 0, 16, 16, 2);
                    return;
                }
                if (name == "vine")
                {
                    // 藤蔓：贴在墙面上的一片，不占整格
                    if (HasProp(raw, "east", "true")) Add(15, 0, 0, 1, 16, 16);
                    if (HasProp(raw, "west", "true")) Add(0, 0, 0, 1, 16, 16);
                    if (HasProp(raw, "south", "true")) Add(0, 0, 15, 16, 16, 1);
                    if (HasProp(raw, "north", "true")) Add(0, 0, 0, 16, 16, 1);
                    if (HasProp(raw, "up", "true")) Add(0, 15, 0, 16, 1, 16);
                    return;
                }
                Add(0, 0, 0, 16, 1, 16);
                return;
            }

            case BlockKind.Small:
                switch (name)
                {
                    case "hopper":
                        Add(0, 10, 0, 16, 6, 16);
                        Add(2, 4, 2, 12, 6, 12);
                        return;
                    case "cauldron":
                    case "water_cauldron":
                    case "powder_snow_cauldron":
                    case "lava_cauldron":
                        Add(2, 0, 2, 12, 16, 12);
                        return;
                    case "composter":
                        Add(0, 0, 0, 16, 15, 16);
                        return;
                    case "piston_head":
                        // 4/16 厚的推板 + 中间的活塞臂
                        Add(0, 12, 0, 16, 4, 16);
                        Add(4, 0, 4, 8, 12, 8);
                        return;
                    case "anvil":
                    case "chipped_anvil":
                    case "damaged_anvil":
                        Add(2, 0, 2, 12, 16, 12);
                        return;
                    case "chest":
                    case "trapped_chest":
                    case "ender_chest":
                    case "barrel":
                        Add(1, 0, 1, 14, 14, 14);
                        return;
                    case "crafting_table":
                    case "cartography_table":
                    case "fletching_table":
                    case "smithing_table":
                    case "loom":
                    case "stonecutter":
                    case "grindstone":
                    case "lectern":
                    case "beacon":
                        Add(0, 0, 0, 16, 16, 16, BlockUv.Full);
                        return;
                    case "torch":
                    case "soul_torch":
                    case "redstone_torch":
                        Add(7, 0, 7, 2, 10, 2, BlockUv.Post(7, 9));
                        return;
                    case "wall_torch":
                    case "soul_wall_torch":
                    case "redstone_wall_torch":
                        Add(7, 3, 7, 2, 10, 2, BlockUv.Post(7, 9));
                        return;
                    case "chain":
                        Add(7, 0, 7, 2, 16, 2, BlockUv.Post(7, 9));
                        return;
                    case "lantern":
                    case "soul_lantern":
                        Add(5, 0, 5, 6, 7, 6, BlockUv.Full);
                        return;
                    case "candle":
                    case "candle_cake":
                        Add(6, 0, 6, 4, 6, 4, BlockUv.Full);
                        return;
                    case "flower_pot":
                        Add(5, 0, 5, 6, 6, 6, BlockUv.Full);
                        return;
                    case "lever":
                        Add(5, 0, 5, 6, 8, 6);
                        return;
                    case "sea_pickle":
                        Add(6, 0, 6, 4, 6, 4);
                        return;
                    case "cocoa":
                        Add(5, 0, 5, 6, 8, 6);
                        return;
                    case "campfire":
                    case "soul_campfire":
                        Add(0, 0, 0, 16, 7, 16);
                        return;
                    case "decorated_pot":
                        Add(3, 0, 3, 10, 16, 10);
                        return;
                    default:
                        if (name.EndsWith("_button", StringComparison.Ordinal))
                            Add(5, 0, 5, 6, 2, 6);
                        else if (name.EndsWith("_head", StringComparison.Ordinal) || name.EndsWith("_skull", StringComparison.Ordinal))
                            Add(4, 0, 4, 8, 8, 8);
                        else
                            Add(3, 0, 3, 10, 10, 10);
                        return;
                }

            case BlockKind.Plate:
            {
                // 中继器 / 比较器：2/16 厚的石板
                if (name is "repeater" or "comparator")
                {
                    Add(0, 0, 0, 16, 2, 16, BlockUv.Full);
                    return;
                }
                if (name is "snow")
                {
                    // 雪层：每层 2/16，8 层就是整块
                    var layers = Math.Clamp(PropInt(raw, "layers", 1), 1, 8);
                    Add(0, 0, 0, 16, layers * 2, 16);
                    return;
                }
                if (name.EndsWith("_bed", StringComparison.Ordinal))
                {
                    Add(0, 0, 0, 16, 9, 16);
                    return;
                }
                if (name.EndsWith("_pressure_plate", StringComparison.Ordinal))
                {
                    Add(1, 0, 1, 14, 1, 14, BlockUv.Full);
                    return;
                }
                Add(0, 0, 0, 16, 1, 16);   // 地毯 / 苔藓毯
                return;
            }

            case BlockKind.Fluid:
            {
                // 上面还是同种流体 → 整块；否则顶面在 14/16（和原版一致的水位线）
                if ((links & LinkUp) != 0)
                    Add(0, 0, 0, 16, 16, 16);
                else
                    Add(0, 0, 0, 16, 14, 16);
                return;
            }

            case BlockKind.Slab:
            {
                if (HasProp(raw, "type", "double"))
                {
                    Add(0, 0, 0, 16, 16, 16);
                    return;
                }
                if (HasProp(raw, "type", "top"))
                    Add(0, 8, 0, 16, 8, 16);
                else
                    Add(0, 0, 0, 16, 8, 16);
                return;
            }

            case BlockKind.Stairs:
            {
                var top = HasProp(raw, "half", "top");
                if (top)
                {
                    Add(0, 8, 0, 16, 8, 16);
                    AddStairStep(Add, raw, 0, 8);
                }
                else
                {
                    Add(0, 0, 0, 16, 8, 16);
                    AddStairStep(Add, raw, 8, 8);
                }
                return;
            }

            case BlockKind.Fence:
            {
                Add(6, 0, 6, 4, 16, 4, BlockUv.Post(6, 10));
                // 两道横杆，朝相邻方块伸出（原版 uv 也只用中间那条 6..10）
                AddRail(Add, links, LinkPosX, 10, 6, 6, 6, 4, BlockUv.Post(6, 10));
                AddRail(Add, links, LinkNegX, 0, 6, 6, 6, 4, BlockUv.Post(6, 10));
                AddRail(Add, links, LinkPosZ, 6, 6, 10, 4, 6, BlockUv.Post(6, 10));
                AddRail(Add, links, LinkNegZ, 6, 6, 0, 4, 6, BlockUv.Post(6, 10));
                return;
            }

            case BlockKind.Wall:
            {
                var up = !HasProp(raw, "up", "false");
                Add(4, 0, 4, 8, up ? 16 : 14, 8, BlockUv.Post(4, 12));
                AddRail(Add, links, LinkPosX, 11, 5, 4, 5, 8, BlockUv.Post(4, 12));
                AddRail(Add, links, LinkNegX, 0, 5, 4, 5, 8, BlockUv.Post(4, 12));
                AddRail(Add, links, LinkPosZ, 4, 5, 11, 8, 5, BlockUv.Post(4, 12));
                AddRail(Add, links, LinkNegZ, 4, 5, 0, 8, 5, BlockUv.Post(4, 12));
                return;
            }

            case BlockKind.Pane:
            {
                var uv = BlockUv.Slat(7, 9);
                Add(7, 0, 7, 2, 16, 2, uv);
                if ((links & LinkPosX) != 0) Add(9, 0, 7, 7, 16, 2, uv);
                if ((links & LinkNegX) != 0) Add(0, 0, 7, 7, 16, 2, uv);
                if ((links & LinkPosZ) != 0) Add(7, 0, 9, 2, 16, 7, uv);
                if ((links & LinkNegZ) != 0) Add(7, 0, 0, 2, 16, 7, uv);
                return;
            }

            case BlockKind.Door:
            {
                if (name.EndsWith("_trapdoor", StringComparison.Ordinal))
                {
                    var open = HasProp(raw, "open", "true");
                    var top = HasProp(raw, "half", "top");
                    if (open)
                    {
                        // 打开 = 竖起来的一块板，贴在 facing 那一侧
                        if (HasProp(raw, "facing", "east")) Add(13, 0, 0, 3, 16, 16, BlockUv.Full);
                        else if (HasProp(raw, "facing", "west")) Add(0, 0, 0, 3, 16, 16, BlockUv.Full);
                        else if (HasProp(raw, "facing", "south")) Add(0, 0, 13, 16, 16, 3, BlockUv.Full);
                        else Add(0, 0, 0, 16, 16, 3, BlockUv.Full);
                    }
                    else if (top) Add(0, 13, 0, 16, 3, 16, BlockUv.Full);
                    else Add(0, 0, 0, 16, 3, 16, BlockUv.Full);
                    return;
                }
                if (name.EndsWith("_fence_gate", StringComparison.Ordinal))
                {
                    var open = HasProp(raw, "open", "true");
                    if (open)
                    {
                        // 开门后栅栏门转到侧面，只剩贴着门轴的那一条
                        if (HasProp(raw, "facing", "east") || HasProp(raw, "facing", "west"))
                            Add(0, 0, 0, 4, 16, 16, BlockUv.Post(6, 10));
                        else
                            Add(0, 0, 0, 16, 16, 4, BlockUv.Post(6, 10));
                        return;
                    }
                    Add(0, 0, 6, 16, 16, 4, BlockUv.Post(6, 10));
                    Add(0, 0, 0, 3, 16, 16, BlockUv.Post(6, 10));
                    Add(13, 0, 0, 3, 16, 16, BlockUv.Post(6, 10));
                    return;
                }
                if (name.EndsWith("_sign", StringComparison.Ordinal) || name.EndsWith("_banner", StringComparison.Ordinal))
                {
                    if (HasProp(raw, "rotation", "8") || HasProp(raw, "facing", "east")) Add(13, 0, 0, 3, 16, 16, BlockUv.Full);
                    else if (HasProp(raw, "rotation", "0") || HasProp(raw, "facing", "south")) Add(0, 0, 13, 16, 16, 3, BlockUv.Full);
                    else Add(0, 0, 0, 16, 16, 3, BlockUv.Full);
                    return;
                }
                // 门：按 facing 摆在对应的那一边；开着的时候转到门的另一侧
                var doorOpen = HasProp(raw, "open", "true");
                var hingeRight = HasProp(raw, "hinge", "right");
                if (doorOpen)
                {
                    if (HasProp(raw, "facing", "east") || HasProp(raw, "facing", "west"))
                        Add(hingeRight ? 13 : 0, 0, 0, 3, 16, 16, BlockUv.Full);
                    else
                        Add(0, 0, hingeRight ? 13 : 0, 16, 16, 3, BlockUv.Full);
                    return;
                }
                if (HasProp(raw, "facing", "east")) Add(13, 0, 0, 3, 16, 16, BlockUv.Full);
                else if (HasProp(raw, "facing", "west")) Add(0, 0, 0, 3, 16, 16, BlockUv.Full);
                else if (HasProp(raw, "facing", "south")) Add(0, 0, 13, 16, 16, 3, BlockUv.Full);
                else Add(0, 0, 0, 16, 16, 3, BlockUv.Full);
                return;
            }

            default:
                Add(0, 0, 0, 16, 16, 16);
                return;
        }
    }

    private delegate void BoxSink(int x, int y, int z, int w, int h, int d, BlockUv uv = default);

    /// <summary>楼梯的上半截：按 facing 决定贴在哪一侧。</summary>
    private static void AddStairStep(BoxSink add, string raw, int y, int h)
    {
        if (HasProp(raw, "facing", "east")) add(8, y, 0, 8, h, 16);
        else if (HasProp(raw, "facing", "west")) add(0, y, 0, 8, h, 16);
        else if (HasProp(raw, "facing", "south")) add(0, y, 8, 16, h, 8);
        else add(0, y, 0, 16, h, 8);
    }

    /// <summary>栅栏/墙朝某一侧的两道横杆（6/16 与 12/16 处，各 3/16 高）。</summary>
    private static void AddRail(BoxSink add, int links, int bit, int x, int y, int z, int w, int d,
        BlockUv uv = default)
    {
        if ((links & bit) == 0) return;
        add(x, y, z, w, 3, d, uv);
        add(x, y + 6, z, w, 3, d, uv);
    }
}
