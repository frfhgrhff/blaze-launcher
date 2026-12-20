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

    [DllImport(Lib, EntryPoint = "bsm_approx_heights")]
    private static extern int NativeApproxHeights(int mc, ulong seed, int dim, int largeBiomes,
        int x4, int z4, int w, int h, [Out] float[] output);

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
        var (id, _, _) = ResolveVersionWithWarning(mcVersion);
        return id;
    }

    /// <summary>
    /// 把版本号映射到 cubiomes 枚举。
    ///
    /// 背景：cubiomes 的版本表最高只到 1.21.4（Winter Drop，MC_1_21_WD），
    /// 上游源码停更于 2024-11，之后没再加新枚举。
    ///
    /// 但这不代表 1.21.5+ 算不准：Minecraft 从 1.21.4 到 1.21.11 之间
    /// **没有改动生物群系生成算法**（新增的都是萤火虫、落叶、野花这类植被/生物，
    /// 以及结构、UI、性能方面的改动，地形生成器本身没动）。
    /// 所以这些版本统一按 MC_1_21_WD 算，结果是**准确的**，不是近似。
    ///
    /// 只有当未来某个版本真的改了地形生成，才需要在 VERSIONS[] 里补新枚举。
    /// </summary>
    public static (int Version, bool Exceeded, string? Warning) ResolveVersionWithWarning(string? mcVersion)
    {
        var versions = Versions;
        if (versions.Count == 0) return (0, false, null);

        var target = ParseVersion(mcVersion);
        if (target is null) return (versions[^1].Mc, false, null);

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

        if (best is null) return (versions[0].Mc, false, null);

        // 不报警：1.21.4 之后生物群系生成未变，取最高版本即为准确值。
        return (best.Value.Mc, false, null);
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
        // 补丁号解析失败（"1.21-Fabric" 这种）按 0 处理，属于正常情况；
        // 前两段必须能解析，否则这个版本号根本没法比较。
        if (parts.Length > 2 && !int.TryParse(parts[2], out patch)) patch = 0;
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
    /// <summary>
    /// 基于 cubiomes 地表密度噪声的近似高度场（mapApproxHeight）：输入左上角的 1:4 坐标（x4,z4）与采样宽高，
    /// 返回按行优先、方块单位的 float 高度（每点 4×4 方块）。主世界 / 末地可用；下界没有高度场，返回 null。
    /// 这不是逐方块的世界生成，但山峰 / 河谷 / 海沟都是真实地形噪声算出来的，不是按群系查表。
    /// </summary>
    public static float[]? ApproxHeights(int mc, long seed, int dim, bool largeBiomes,
        int x4, int z4, int w, int h)
    {
        if (!Available || w <= 0 || h <= 0 || w > 512 || h > 512) return null;
        if (dim != 0 && dim != 1) return null;
        try
        {
            var buf = new float[w * h];
            var err = NativeApproxHeights(mc, unchecked((ulong)seed), dim, largeBiomes ? 1 : 0, x4, z4, w, h, buf);
            if (err == 0) return buf;
            Error = "bsm_approx_heights 返回错误 " + err;
            return null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return null;
        }
    }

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

    public static string BiomeName(int id)
    {
        _biomeNames ??= BiomeNames();
        return _biomeNames.TryGetValue(id, out var name) ? name : $"群系 #{id}";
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
}
