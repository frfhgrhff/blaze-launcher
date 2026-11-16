using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Quartzcraft.Services;

/// <summary>
/// cubiomes 原生库的托管封装。
///
/// 种子地图的精度问题只有一条正路能解决：用游戏真正的世界生成算法算。
/// cubiomes 就是这个算法的 C 移植，这里通过 <c>cubiomes.dll</c> 直接调用，
/// 而不是像以前那样拿种子哈希去拼一张「看着像地形」的示意图。
///
/// DLL 与 exe 放在同一目录（发布包里必须带上），缺失时 <see cref="Available"/>
/// 为 false，界面会退回只用存档种子的模式。
/// </summary>
public static class SeedMapNative
{
    private const string Lib = "cubiomes";

    // ------------------------------------------------------------------ 原生接口

    [DllImport(Lib, EntryPoint = "bsm_version_count")]
    private static extern int NativeVersionCount();

    [DllImport(Lib, EntryPoint = "bsm_version_id")]
    private static extern int NativeVersionId(int index);

    [DllImport(Lib, EntryPoint = "bsm_version_name")]
    private static extern int NativeVersionName(int index, byte[] buf, int cap);

    [DllImport(Lib, EntryPoint = "bsm_gen_biomes")]
    private static extern int NativeGenBiomes(int mc, ulong seed, int dim, int scale,
        int x, int z, int w, int h, int largeBiomes, int[] output);

    [DllImport(Lib, EntryPoint = "bsm_biome_colors")]
    private static extern void NativeBiomeColors(byte[] output);

    [DllImport(Lib, EntryPoint = "bsm_spawn")]
    private static extern int NativeSpawn(int mc, ulong seed, int largeBiomes, out int x, out int z);

    [DllImport(Lib, EntryPoint = "bsm_structures")]
    private static extern int NativeStructures(int mc, ulong seed, int dim,
        int bx, int bz, int bw, int bh, ulong blockedMask, int[] output, int maxOut);

    [DllImport(Lib, EntryPoint = "bsm_structure_name")]
    private static extern int NativeStructureName(int stype, byte[] buf, int cap);

    [DllImport(Lib, EntryPoint = "bsm_structure_count")]
    private static extern int NativeStructureCount();

    // ------------------------------------------------------------------ 可用性

    /// <summary>原生库是否加载成功。首次访问时探测。</summary>
    public static bool Available { get; } = Probe();

    /// <summary>加载失败的原因（界面提示用）。</summary>
    public static string? Error { get; private set; }

    private static bool Probe()
    {
        try
        {
            return NativeVersionCount() > 0;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------ 版本

    public readonly record struct VersionOption(int Mc, string Name)
    {
        public override string ToString() => Name;
    }

    private static List<VersionOption>? _versions;

    public static IReadOnlyList<VersionOption> Versions => _versions ??= LoadVersions();

    private static List<VersionOption> LoadVersions()
    {
        var list = new List<VersionOption>();
        if (!Available) return list;
        try
        {
            var count = NativeVersionCount();
            var buf = new byte[64];
            for (var i = 0; i < count; i++)
            {
                var len = NativeVersionName(i, buf, buf.Length);
                if (len <= 0) continue;
                list.Add(new VersionOption(NativeVersionId(i), Encoding.ASCII.GetString(buf, 0, len)));
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        return list;
    }

    /// <summary>
    /// 把实例的 Minecraft 版本（如 "1.21.11"、"Fabric 1.20.6"）映射到 cubiomes 枚举。
    /// 取「不超过目标版本的最新已知版本」：cubiomes 只跟踪每个大版本的最新补丁，
    /// 补丁之间的世界生成通常一致，向上取会用到未来版本的表反而更不准。
    /// </summary>
    public static int ResolveVersion(string? mcVersion)
    {
        var versions = Versions;
        if (versions.Count == 0) return 0;

        var target = ParseVersion(mcVersion);
        if (target is null) return versions[^1].Mc;

        VersionOption? best = null;
        foreach (var v in versions)
        {
            var parsed = ParseVersion(v.Name);
            if (parsed is null) continue;
            if (Compare(parsed.Value, target.Value) <= 0)
            {
                if (best is null || Compare(parsed.Value, ParseVersion(best.Value.Name)!.Value) > 0)
                    best = v;
            }
        }
        return best?.Mc ?? versions[0].Mc;
    }

    private static (int Major, int Minor, int Patch)? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // 从任意文本里抠出第一个 x.y 或 x.y.z（"1.21.11-Fabric"、"Fabric 1.20.6" 都能认）
        var i = 0;
        while (i < text.Length && !char.IsDigit(text[i])) i++;
        if (i >= text.Length) return null;
        var start = i;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
        var raw = text[start..i].TrimEnd('.');
        var parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], out var major)) return null;
        if (!int.TryParse(parts[1], out var minor)) return null;
        var patch = 0;
        if (parts.Length > 2) int.TryParse(parts[2], out patch);
        // 1.21.11 → 用两位数字比较会出错（11 > 4），所以按整数逐段比。这里把
        // 补丁号规范成「大版本内序号」，交给 Compare 逐段比较即可。
        return (major, minor, patch);
    }

    private static int Compare((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
    {
        if (a.Major != b.Major) return a.Major.CompareTo(b.Major);
        if (a.Minor != b.Minor) return a.Minor.CompareTo(b.Minor);
        return a.Patch.CompareTo(b.Patch);
    }

    // ------------------------------------------------------------------ 生物群系

    private static byte[]? _colors;

    /// <summary>群系配色表（256 项 RGB）。</summary>
    public static byte[] Colors
    {
        get
        {
            if (_colors is not null) return _colors;
            var buf = new byte[256 * 3];
            if (Available)
            {
                try { NativeBiomeColors(buf); }
                catch { /* 退回默认灰 */ }
            }
            _colors = buf;
            return buf;
        }
    }

    /// <summary>
    /// 生成生物群系网格。返回的数组长度 w*h，行优先，元素是群系 ID。
    /// 失败返回 null（调用方保留上一次的画面，不要清成白板）。
    /// </summary>
    public static int[]? GenerateBiomes(int mc, long seed, int dim, int scale,
        int blockX, int blockZ, int w, int h, bool largeBiomes)
    {
        if (!Available || w <= 0 || h <= 0) return null;
        try
        {
            var buf = new int[w * h];
            var err = NativeGenBiomes(mc, unchecked((ulong)seed), dim, scale,
                blockX, blockZ, w, h, largeBiomes ? 1 : 0, buf);
            return err == 0 ? buf : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>世界出生点；算不出来返回 null。</summary>
    public static (int X, int Z)? Spawn(int mc, long seed, bool largeBiomes)
    {
        if (!Available) return null;
        try
        {
            return NativeSpawn(mc, unchecked((ulong)seed), largeBiomes ? 1 : 0, out var x, out var z) == 0
                ? (x, z)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public readonly record struct StructureHit(int Type, int X, int Z);

    /// <summary>
    /// 找出方块矩形范围内的结构。blockedMask 的位 (1&lt;&lt;type) 表示排除该类型，
    /// 传 0 表示全部都要（但结构越多越慢，界面按需裁剪）。
    /// </summary>
    public static List<StructureHit> Structures(int mc, long seed, int dim,
        int blockX, int blockZ, int blockW, int blockH, ulong blockedMask = 0, int max = 4000)
    {
        var list = new List<StructureHit>();
        if (!Available || blockW <= 0 || blockH <= 0) return list;
        try
        {
            var buf = new int[max * 3];
            var count = NativeStructures(mc, unchecked((ulong)seed), dim,
                blockX, blockZ, blockW, blockH, blockedMask, buf, max);
            for (var i = 0; i < count; i++)
                list.Add(new StructureHit(buf[i * 3], buf[i * 3 + 1], buf[i * 3 + 2]));
        }
        catch
        {
            // 结构算不出来不影响地图本体
        }
        return list;
    }

    // ------------------------------------------------------------------ 名称

    /// <summary>要塞是 C 侧的特殊类型编号（不在 StructureType 枚举里）。</summary>
    public const int StrongholdType = 26;

    private static Dictionary<int, string>? _biomeNames;
    private static Dictionary<int, string>? _structureNames;

    public static string BiomeName(int id)
    {
        _biomeNames ??= BiomeNames();
        return _biomeNames.TryGetValue(id, out var name) ? name : $"群系 #{id}";
    }

    public static string StructureName(int type)
    {
        if (type == StrongholdType) return "要塞";
        _structureNames ??= StructureNames();
        if (_structureNames.TryGetValue(type, out var cached)) return cached;

        var fallback = $"结构 #{type}";
        if (!Available) return fallback;
        try
        {
            var buf = new byte[64];
            var len = NativeStructureName(type, buf, buf.Length);
            if (len > 0) fallback = Encoding.ASCII.GetString(buf, 0, len);
        }
        catch { /* 忽略 */ }
        return fallback;
    }

    /// <summary>结构标记颜色（RGB）。</summary>
    public static (byte R, byte G, byte B) StructureColor(int type) => type switch
    {
        StrongholdType => (110, 190, 255),
        5 => (255, 208, 92),    // 村庄
        9 => (196, 132, 74),    // 林地府邸
        8 => (86, 196, 200),    // 海底神殿
        10 => (214, 92, 92),    // 前哨站
        13 => (128, 108, 200),  // 远古城市
        18 => (206, 86, 74),    // 下界要塞
        19 => (150, 96, 168),   // 堡垒遗迹
        20 => (214, 200, 96),   // 末地城
        1 => (230, 176, 96),    // 沙漠神殿
        2 => (92, 168, 88),     // 丛林神庙
        3 => (110, 132, 96),    // 女巫小屋
        4 => (230, 236, 240),   // 雪屋
        11 or 12 => (150, 108, 190), // 废弃传送门
        23 => (200, 150, 110),  // 古迹废墟
        24 => (170, 140, 210),  // 试炼密室
        _ => (240, 240, 240),
    };

    /// <summary>默认在地图上显示的结构（其余用过滤面板单独开）。</summary>
    public static readonly int[] DefaultShownStructures =
    {
        5, 9, 8, 10, 13, 18, 19, 20, StrongholdType,
    };

    // ------------------------------------------------------------------ 名称表

    private static Dictionary<int, string> BiomeNames() => new()
    {
        [-1] = "未定义",
        [0] = "海洋", [1] = "平原", [2] = "沙漠", [3] = "风袭丘陵", [4] = "森林",
        [5] = "针叶林", [6] = "沼泽", [7] = "河流", [8] = "下界荒地", [9] = "末地",
        [10] = "冻洋", [11] = "冻河", [12] = "雪原", [13] = "雪山", [14] = "蘑菇岛",
        [15] = "蘑菇岛岸", [16] = "沙滩", [17] = "沙漠丘陵", [18] = "疏林丘陵",
        [19] = "针叶林丘陵", [20] = "山地边缘", [21] = "丛林", [22] = "丛林丘陵",
        [23] = "稀疏丛林", [24] = "深海", [25] = "石岸", [26] = "积雪的沙滩",
        [27] = "桦木森林", [28] = "桦木森林丘陵", [29] = "黑森林", [30] = "积雪的针叶林",
        [31] = "积雪的针叶林丘陵", [32] = "原始松木针叶林", [33] = "原始松木针叶林丘陵",
        [34] = "风袭森林", [35] = "热带草原", [36] = "热带高原", [37] = "恶地",
        [38] = "疏林恶地", [39] = "恶地高原", [40] = "末地小型岛屿", [41] = "末地内陆",
        [42] = "末地高地", [43] = "末地荒岛", [44] = "暖水海洋", [45] = "温水海洋",
        [46] = "冷水海洋", [47] = "暖水深海", [48] = "温水深海", [49] = "冷水深海",
        [50] = "冻洋深海", [51] = "繁茂森林", [52] = "雨林", [53] = "灌木丛地",
        [127] = "虚空", [168] = "竹林", [169] = "竹林丘陵", [170] = "灵魂沙峡谷",
        [171] = "绯红森林", [172] = "诡异森林", [173] = "玄武岩三角洲",
        [174] = "滴水石洞", [175] = "繁茂洞穴", [177] = "草甸", [178] = "雪林",
        [179] = "积雪山坡", [180] = "尖峭山峰", [181] = "冰封山峰", [182] = "裸岩山峰",
        [183] = "深暗之域", [184] = "红树林沼泽", [185] = "樱花树林", [186] = "苍白之园",
    };

    private static Dictionary<int, string> StructureNames() => new()
    {
        [1] = "沙漠神殿", [2] = "丛林神庙", [3] = "女巫小屋", [4] = "雪屋",
        [5] = "村庄", [6] = "海底废墟", [7] = "沉船", [8] = "海底神殿",
        [9] = "林地府邸", [10] = "掠夺者前哨站", [11] = "废弃传送门",
        [12] = "废弃传送门（下界）", [13] = "远古城市", [14] = "埋藏的宝藏",
        [15] = "废弃矿井", [16] = "沙漠水井", [17] = "紫水晶洞", [18] = "下界要塞",
        [19] = "堡垒遗迹", [20] = "末地城", [21] = "末地折跃门", [22] = "末地小岛",
        [23] = "古迹废墟", [24] = "试炼密室",
    };

    // ------------------------------------------------------------------ 诊断

    /// <summary>运行一次最小生成，供自检使用；返回 null 表示通过。</summary>
    public static string? SelfCheck()
    {
        if (!Available) return "cubiomes 原生库未加载：" + (Error ?? "找不到 cubiomes.dll");
        if (Versions.Count == 0) return "cubiomes 版本表为空";

        var mc = ResolveVersion("1.20");
        var grid = GenerateBiomes(mc, 12345, 0, 16, 0, 0, 32, 32, false);
        if (grid is null || grid.Length != 1024) return "生物群系生成失败";
        foreach (var id in grid)
            if (id is < 0 or > 255) return "生物群系 ID 越界：" + id;

        var spawn = Spawn(mc, 12345, false);
        if (spawn is null) return "出生点计算失败";

        var st = Structures(mc, 12345, 0, -1024, -1024, 2048, 2048, 0, 200);
        if (st.Count == 0) return "结构查询返回空（可疑）";

        return null;
    }
}
