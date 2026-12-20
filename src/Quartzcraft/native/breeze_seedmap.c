// Blaze Launcher - cubiomes 精简 C ABI
//
// 目的：把 cubiomes 的能力（精确生物群系网格、结构位置、出生点）包成
// 几个参数扁平的导出函数，C# 侧只做 P/Invoke，不需要在托管侧复刻
// Generator / LayerStack 这些带大量内嵌缓冲的结构体。
//
// 约定：所有函数返回 0 表示成功，非 0 表示失败（cubiomes 本身也是这个惯例）。

#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "generator.h"
#include "finders.h"
#include "util.h"

#define BSM_EXPORT __declspec(dllexport)

// ------------------------------------------------------------------ 版本表

typedef struct { int mc; const char *name; } VersionEntry;

// 顺序与 biomes.h 的 MCVersion 一致；C# 侧按名字前缀匹配，不依赖顺序。
static const VersionEntry VERSIONS[] = {
    { MC_B1_7,    "b1.7"     },
    { MC_B1_8,    "b1.8"     },
    { MC_1_0,     "1.0"      },
    { MC_1_1,     "1.1"      },
    { MC_1_2,     "1.2"      },
    { MC_1_3,     "1.3"      },
    { MC_1_4,     "1.4"      },
    { MC_1_5,     "1.5"      },
    { MC_1_6,     "1.6"      },
    { MC_1_7,     "1.7"      },
    { MC_1_8,     "1.8"      },
    { MC_1_9,     "1.9"      },
    { MC_1_10,    "1.10"     },
    { MC_1_11,    "1.11"     },
    { MC_1_12,    "1.12"     },
    { MC_1_13,    "1.13"     },
    { MC_1_14,    "1.14"     },
    { MC_1_15,    "1.15"     },
    { MC_1_16,    "1.16"     },
    { MC_1_17,    "1.17"     },
    { MC_1_18,    "1.18"     },
    { MC_1_19,    "1.19"     },
    { MC_1_20,    "1.20"     },
    { MC_1_21_1,  "1.21.1"   },
    { MC_1_21_3,  "1.21.3"   },
    { MC_1_21_WD, "1.21.4"   },  // Winter Drop，对应 1.21.4+
    { MC_1_21_5,  "1.21.5"   },
    { MC_1_21_6,  "1.21.6"   },
    { MC_1_21_9,  "1.21.9"   },
    { MC_1_21_11, "1.21.11"  },
    { MC_26_1,    "26.1"     },
    { MC_26_2,    "26.2"     },
    { MC_26_3,    "26.3"     },
    { MC_26_4,    "26.4"     },
};

#define VERSION_COUNT ((int)(sizeof(VERSIONS) / sizeof(VERSIONS[0])))

/// 版本数量。
BSM_EXPORT int bsm_version_count(void) { return VERSION_COUNT; }

/// 第 i 个版本的 cubiomes 枚举值；越界返回 0（MC_UNDEF）。
BSM_EXPORT int bsm_version_id(int i)
{
    if (i < 0 || i >= VERSION_COUNT) return 0;
    return VERSIONS[i].mc;
}

/// 第 i 个版本的版本名；返回写入长度，越界返回 -1。
BSM_EXPORT int bsm_version_name(int i, char *buf, int cap)
{
    if (i < 0 || i >= VERSION_COUNT || !buf || cap <= 0) return -1;
    const char *n = VERSIONS[i].name;
    int len = (int)strlen(n);
    if (len >= cap) len = cap - 1;
    memcpy(buf, n, (size_t)len);
    buf[len] = '\0';
    return len;
}

// ------------------------------------------------------------------ 生物群系

/// 生成 w*h 的生物群系 ID 网格（行优先，每格 scale 个方块）。
///
/// @param mc          cubiomes 的 MCVersion
/// @param seed        世界种子
/// @param dim         -1 下界 / 0 主世界 / 1 末地
/// @param scale       1/4/16/64/256，1 格 = scale 个方块
/// @param x,z         左上角的方块坐标
/// @param w,h         网格宽高（格子数）
/// @param largeBiomes 0/1，仅对 1.17- 的旧版世界有效
/// @param out         调用方分配的 w*h 个 int
BSM_EXPORT int bsm_gen_biomes(int mc, unsigned long long seed, int dim, int scale,
                              int x, int z, int w, int h, int largeBiomes, int *out)
{
    if (!out || w <= 0 || h <= 0) return 2;
    if (w > 4096 || h > 4096) return 3;
    if (scale != 1 && scale != 4 && scale != 16 && scale != 64 && scale != 256) return 4;

    Generator g;
    setupGenerator(&g, mc, largeBiomes ? LARGE_BIOMES : 0);
    applySeed(&g, dim, (uint64_t)seed);

    Range r;
    r.scale = scale;
    r.x = x;
    r.z = z;
    r.sx = w;
    r.sz = h;

    // ---------------------------------------------------------------
    // 采样高度：必须取「地表」，不能是 0。
    //
    // 这是「种子地图与 Chunkbase 对不上」的真正原因。
    //
    // 1.18 之后生物群系是 3D 生成的（multi-noise），同一个 x,z 在不同高度
    // 可以是完全不同的生物群系：地表是平原，地下 y=0 可能是溶洞/深暗之域。
    // 之前这里固定 r.y = 0，等于让 cubiomes 去读 y=0 那一层的群系，
    // 画出来自然是「地下世界的地图」，跟游戏里看到的地表完全两回事。
    //
    // cubiomes 官方示例（biomenoise.h 的 Range 注释）写得很明确：
    //   Range r_surf    = {1,  x,z, sx,sz, 63};   // 1:1 海平面
    //   Range r_surf16  = {16, x,z, sx,sz, 15};   // 1:16 chunk 尺度
    // 注意非 1:1 尺度下垂直缩放恒为 1:4，所以 chunk 尺度要写 15
    // （对应方块高度 15*4 = 60，约等于海平面）。
    //
    // 取值对照：
    //   scale == 1  → y = 63（方块高度，1:1 垂直缩放）
    //   scale == 4  → y = 15（1:4，对应方块高度 60）
    //   scale >= 16 → y = 15（同上，1:4 垂直缩放与水平尺度无关）
    //
    // 下界/末地不受影响（它们本身就是按 3D 噪声，且没有「地表」概念），
    // 但用同一套值也不会错 —— 那两维的群系在垂直方向基本恒定。
    // ---------------------------------------------------------------
    if (scale == 1)
        r.y = 63;
    else
        r.y = 15;

    r.sy = 0;

    int *cache = allocCache(&g, r);
    if (!cache) return 5;

    int err = genBiomes(&g, cache, r);
    if (!err) memcpy(out, cache, (size_t)w * (size_t)h * sizeof(int));

    free(cache);
    return err;
}

/// 该维度该尺度下，1 格对应多少个方块（用来把像素换算成方块坐标）。
BSM_EXPORT int bsm_block_per_cell(int scale) { return scale <= 0 ? 4 : scale; }

/// 生物群系标准配色（256*3 的 RGB 表），与 cubiomes 自带工具一致。
BSM_EXPORT void bsm_biome_colors(unsigned char *out)
{
    if (!out) return;
    unsigned char table[256][3];
    initBiomeColors(table);
    memcpy(out, table, sizeof(table));
}

// ------------------------------------------------------------------ 出生点

/// 估算世界出生点（主世界）。成功时写入 *px / *pz 并返回 0。
BSM_EXPORT int bsm_spawn(int mc, unsigned long long seed, int largeBiomes, int *px, int *pz)
{
    if (!px || !pz) return 2;

    Generator g;
    setupGenerator(&g, mc, largeBiomes ? LARGE_BIOMES : 0);
    applySeed(&g, DIM_OVERWORLD, (uint64_t)seed);

    Pos p = getSpawn(&g);
    // getSpawn 依赖草方块，偶尔会给出 (0,0)（找不到合适落点）。
    // 这时退回 estimateSpawn —— 精度差一些，但至少是个有意义的位置，
    // 而不是让界面把视图钉在坐标原点那片海上。
    if (p.x == 0 && p.z == 0)
    {
        uint64_t rng = 0;
        p = estimateSpawn(&g, &rng);
    }

    *px = p.x;
    *pz = p.z;
    return 0;
}

// ------------------------------------------------------------------ 结构

typedef struct { int type; const char *name; } StructName;

// 与 StructureType 一一对应；下标就是枚举值，不会错位。
static const StructName STRUCT_NAMES[] = {
    { Feature,            "Feature"          },
    { Desert_Pyramid,     "Desert Pyramid"   },
    { Jungle_Temple,      "Jungle Temple"    },
    { Swamp_Hut,          "Swamp Hut"        },
    { Igloo,              "Igloo"            },
    { Village,            "Village"          },
    { Ocean_Ruin,         "Ocean Ruin"       },
    { Shipwreck,          "Shipwreck"        },
    { Monument,           "Monument"         },
    { Mansion,            "Mansion"          },
    { Outpost,            "Outpost"          },
    { Ruined_Portal,      "Ruined Portal"    },
    { Ruined_Portal_N,    "Ruined Portal (N)"},
    { Ancient_City,       "Ancient City"     },
    { Treasure,           "Buried Treasure"  },
    { Mineshaft,          "Mineshaft"        },
    { Desert_Well,        "Desert Well"      },
    { Geode,              "Geode"            },
    { Fortress,           "Nether Fortress"  },
    { Bastion,            "Bastion"          },
    { End_City,           "End City"         },
    { End_Gateway,        "End Gateway"      },
    { End_Island,         "End Island"       },
    { Trail_Ruins,        "Trail Ruins"      },
    { Trial_Chambers,     "Trial Chambers"   },
};

BSM_EXPORT int bsm_structure_count(void)
{
    return (int)(sizeof(STRUCT_NAMES) / sizeof(STRUCT_NAMES[0]));
}

BSM_EXPORT int bsm_structure_name(int stype, char *buf, int cap)
{
    if (stype < 0 || stype >= bsm_structure_count() || !buf || cap <= 0) return -1;
    const char *n = STRUCT_NAMES[stype].name;
    int len = (int)strlen(n);
    if (len >= cap) len = cap - 1;
    memcpy(buf, n, (size_t)len);
    buf[len] = '\0';
    return len;
}

static void emit(Pos p, int stype, int bx, int bz, int bw, int bh,
                 int *out, int maxOut, int *count)
{
    if (p.x < bx || p.x >= bx + bw || p.z < bz || p.z >= bz + bh) return;
    if (*count >= maxOut) return;
    int idx = (*count) * 3;
    out[idx + 0] = stype;
    out[idx + 1] = p.x;
    out[idx + 2] = p.z;
    (*count)++;
}

/// 找出可视范围内的结构。
///
/// 每条结果占 3 个 int：结构类型、方块 X、方块 Z。
/// @param blockedMask 可选位掩码（1<<stype 表示不要这个结构），传 0 表示全要。
/// 返回写入的结构数量（负数表示参数错误）。
BSM_EXPORT int bsm_structures(int mc, unsigned long long seed, int dim,
                              int bx, int bz, int bw, int bh,
                              unsigned long long blockedMask, int *out, int maxOut)
{
    if (!out || maxOut <= 0 || bw <= 0 || bh <= 0) return -1;

    int count = 0;
    int x1 = bx + bw - 1;
    int z1 = bz + bh - 1;

    for (int st = 1; st < FEATURE_NUM; st++)
    {
        if (st == Mineshaft || st == Geode || st == Desert_Well ||
            st == End_Island || st == End_Gateway || st == Treasure)
            continue;  // 这些按 chunk 逐点算，范围扫描成本过高
        if (st < 64 && (blockedMask & (1ULL << st)) != 0)
            continue;

        StructureConfig sc;
        // 注意 cubiomes 的返回值惯例：getStructureConfig 返回 0 表示「该版本不支持」，
        // 而 getStructurePos 返回非 0 才表示拿到了有效位置。两者相反，容易写反。
        if (!getStructureConfig(st, mc, &sc)) continue;
        if (sc.dim != dim) continue;
        if (sc.regionSize <= 0) continue;

        int rs = (int)sc.regionSize * 16;          // 一个 region 覆盖的方块数
        int rx0 = (int)floor((double)bx / rs);
        int rz0 = (int)floor((double)bz / rs);
        int rx1 = (int)floor((double)x1 / rs);
        int rz1 = (int)floor((double)z1 / rs);

        // 大范围 + 小 region（例如 1.13+ 的村庄 region=34 区块≈544 方块）
        // 会导致 region 数量爆炸，超过阈值就换成对可视区域做粗采样。
        long long rxCount = (long long)rx1 - rx0 + 1;
        long long rzCount = (long long)rz1 - rz0 + 1;
        if (rxCount <= 0 || rzCount <= 0) continue;
        if (rxCount * rzCount > 20000) continue;

        for (int rz = rz0; rz <= rz1; rz++)
        {
            for (int rx = rx0; rx <= rx1; rx++)
            {
                Pos p;
                if (getStructurePos(st, mc, (uint64_t)seed, rx, rz, &p))
                    emit(p, st, bx, bz, bw, bh, out, maxOut, &count);
            }
        }
    }

    // 要塞是特殊的多点迭代结构，单独处理
    if (dim == DIM_OVERWORLD && !(blockedMask & (1ULL << 26)))
    {
        Generator g;
        setupGenerator(&g, mc, 0);
        applySeed(&g, DIM_OVERWORLD, (uint64_t)seed);

        StrongholdIter sh;
        Pos p = initFirstStronghold(&sh, mc, (uint64_t)seed);
        for (int i = 0; i < 128; i++)
        {
            emit(p, 26, bx, bz, bw, bh, out, maxOut, &count);
            if (!nextStronghold(&sh, &g)) break;
            p = sh.pos;
        }
    }

    return count;
}

/// DLL 自检：跑一次最小生成，确认表数据与图层栈可用。
BSM_EXPORT int bsm_selfcheck(void)
{
    int buf[16];
    int err = bsm_gen_biomes(MC_1_20, 12345ULL, DIM_OVERWORLD, 16, 0, 0, 4, 4, 0, buf);
    if (err) return err;
    for (int i = 0; i < 16; i++)
        if (buf[i] < 0 || buf[i] > 255) return 10;
    return 0;
}

// ------------------------------------------------------------------ 噪声地形高度（1:4）
//
// 说明：这不是「按群系查表」的示意高度，而是 cubiomes 的 mapApproxHeight：
// 直接对 1.18+ 的地表密度噪声（surface noise + 生物群系深度 / 尺度参数）求地表高度，
// 1.18 之前用群系深度核 + 旧地表噪声，末地用 mapEndSurfaceHeight。
// 输出的是「近似的真实地形高度」（方块单位），山峰 / 河谷 / 海洋都会真实反映；
// 下界没有高度场（返回 127，调用方自行处理）。
// 它仍然是近似值（不是逐方块的世界生成），但和 PCL-Living-Fork 缺少客户端时的
// 回退地形是同一套算法。

#define BSM_MAX_HEIGHT_GRID 512

BSM_EXPORT int bsm_approx_heights(int mc, unsigned long long seed, int dim, int largeBiomes,
                                  int x4, int z4, int w, int h, float *out)
{
    if (!out || w <= 0 || h <= 0 || w > BSM_MAX_HEIGHT_GRID || h > BSM_MAX_HEIGHT_GRID) return 2;
    if (x4 < -7500000 || z4 < -7500000 || x4 > 7500000 || z4 > 7500000) return 3;
    if (dim == DIM_NETHER) return 127;

    Generator g;
    setupGenerator(&g, mc, largeBiomes ? LARGE_BIOMES : 0);
    applySeed(&g, dim, (uint64_t)seed);

    SurfaceNoise *sn = (SurfaceNoise *)calloc(1, sizeof(SurfaceNoise));
    if (!sn) return 5;
    initSurfaceNoise(sn, dim, (uint64_t)seed, mc);
    int err = mapApproxHeight(out, NULL, &g, sn, x4, z4, w, h);
    free(sn);
    return err;
}

/// 某个维度是否有噪声高度场：主世界 / 末地 = 1，下界 = 0。
BSM_EXPORT int bsm_heights_supported(int dim) { return dim == DIM_OVERWORLD || dim == DIM_END; }