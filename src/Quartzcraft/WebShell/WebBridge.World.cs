using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.World;
using Quartzcraft.Services.Projection;

namespace Quartzcraft.WebShell;

/// <summary>种子地图、区块编辑相关 action。</summary>
public sealed partial class WebBridge
{
    private readonly Dictionary<string, ChunkMap> _chunkMaps = new(StringComparer.OrdinalIgnoreCase);
    private ChunkClipboard? _clipboard;

    // ================================================================ 种子地图

    /// <summary>
    /// 结构类型表：type 与 cubiomes 的 StructureType 枚举一一对应，
    /// 26 是 SeedMapNative 里专门用来表示要塞的合成类型。
    /// 每个结构带一个 icon key，前端用同名的 SVG 图标画在地图上（不是色点）。
    /// </summary>
    private static readonly (int Type, string Name, string Icon, int Dim)[] Structures =
    {
        (1, "沙漠神殿", "desert_pyramid", 0),
        (2, "丛林神庙", "jungle_temple", 0),
        (3, "沼泽小屋", "swamp_hut", 0),
        (4, "雪屋", "igloo", 0),
        (5, "村庄", "village", 0),
        (6, "海底废墟", "ocean_ruin", 0),
        (7, "沉船", "shipwreck", 0),
        (8, "海底神殿", "monument", 0),
        (9, "林地府邸", "mansion", 0),
        (10, "掠夺者前哨", "outpost", 0),
        (11, "废弃传送门", "ruined_portal", 0),
        (12, "废弃传送门", "ruined_portal", -1),
        (13, "远古城市", "ancient_city", 0),
        (14, "埋藏的宝藏", "treasure", 0),
        (15, "废弃矿井", "mineshaft", 0),
        (16, "沙漠水井", "desert_well", 0),
        (17, "紫水晶洞", "geode", 0),
        (18, "下界要塞", "fortress", -1),
        (19, "堡垒遗迹", "bastion", -1),
        (20, "末地城", "end_city", 1),
        (21, "末地折跃门", "end_gateway", 1),
        (22, "末地浮岛", "end_island", 1),
        (23, "古迹废墟", "trail_ruins", 0),
        (24, "试炼密室", "trial_chambers", 0),
        (26, "要塞", "stronghold", 0),
    };

    private object SeedMapMeta() => new
    {
        available = SeedMapNative.Available,
        error = SeedMapNative.Error,
        versions = SeedMapNative.Versions.Select(v => new { mc = v.Mc, name = v.Name }).ToList(),
        structures = Structures.Select(s => new { type = s.Type, name = s.Name, icon = s.Icon, dim = s.Dim }).ToList(),
        defaultShown = SeedMapNative.DefaultShownStructures,
        dims = new[]
        {
            new { id = 0, name = "主世界" },
            new { id = -1, name = "下界" },
            new { id = 1, name = "末地" },
        },
        scales = new[] { 1, 4, 16, 64, 256 },
    };

    private static int AlignDown(int value, int unit)
    {
        if (value >= 0) return value / unit * unit;
        return -((-value + unit - 1) / unit) * unit;
    }

    private static ulong BlockedMaskFor(int spanBlocks)
    {
        // 大尺度下只找跨度大的结构，避免 256×256 格里塞进上千个点
        int[] shown;
        if (spanBlocks > 16384) shown = new[] { SeedMapNative.StrongholdType };
        else if (spanBlocks > 4096) shown = new[] { 5, 9, 13, 20, SeedMapNative.StrongholdType };
        else shown = SeedMapNative.DefaultShownStructures;

        ulong mask = 0;
        for (var t = 1; t < 32; t++)
        {
            if (Array.IndexOf(shown, t) >= 0) continue;
            mask |= 1UL << t;
        }
        return mask;
    }

    /// <summary>字符串种子 → 稳定 64 位哈希（string.GetHashCode 每个进程随机，重启后同一种子会变）。</summary>
    private static long StableSeed(string text)
    {
        unchecked
        {
            var h = 14695981039346656037UL;   // FNV-1a 64-bit offset basis
            foreach (var ch in text ?? "") { h ^= ch; h *= 1099511628211UL; }
            return (long)h;
        }
    }

    /// <summary>按群系给 3D 示意图估个地表高度（真实高度 cubiomes 这个精简导出没有提供）。主世界海洋 / 河流统一压到海平面 62。</summary>
    private static byte EstimateHeight(int id, int dim)
    {
        if (dim == -1)
        {
            // 下界：cubiomes 没有高度场，按群系给个缓和的示意高度（灵魂沙谷低、玄武岩三角洲高）
            return id switch { 8 => 46, 170 => 40, 171 => 54, 172 => 50, 173 => 60, _ => 48 };
        }
        if (dim == 1)
        {
            // 末地：主岛略高，外岛起伏（示意）
            return id switch { 9 => 62, 40 => 50, 41 => 56, 42 => 60, 43 => 54, _ => 52 };
        }
        return id switch
        {
            // 海洋 / 河流 / 冻洋等水面压到海平面 62（与游戏海平面 62.9 一致），由平滑产生自然海岸
            0 or 7 or 10 or 11 or 24 or 44 or 45 or 46 or 47 or 48 or 49 or 50 => 62,
            1 => 68, 129 => 69, 2 => 69, 17 => 82, 3 => 102, 12 => 67, 13 => 112, 34 => 112, 20 => 96,
            4 => 78, 27 => 78, 28 => 90, 29 => 80, 5 => 86, 19 => 96, 30 => 78, 31 => 94, 32 => 90, 33 => 98,
            21 => 82, 22 => 94, 23 => 80, 35 => 74, 36 => 90, 6 => 64, 37 => 86, 38 => 92, 39 => 100, 14 => 80, 15 => 64,
            16 => 64, 25 => 64, 26 => 64, 127 => 40,
            // 1.18+ 的新群系
            174 => 68, 175 => 68, 177 => 92, 178 => 86, 179 => 100, 180 => 116, 181 => 112, 182 => 108,
            183 => 66, 184 => 64, 185 => 80, 186 => 78,
            _ => 70,
        };
    }

    /// <summary>海洋 / 河流类群系：水面统一压到海平面（62），海底高度不让水面鼓起来。</summary>
    private static bool IsWaterBiome(int id) => id is 0 or 7 or 10 or 11 or 24 or 44 or 45 or 46 or 47 or 48 or 49 or 50;

    /// <summary>
    /// cubiomes 噪声高度场 → cells×cells 的方块高度（byte 0..255）。
    /// mapApproxHeight 的输出点是 1:4 网格（每点代表 4×4 方块）；scale≥4 时输出网格每格正好 4/16/64/256 方块，
    /// 一个输出格采样一次；scale=1 时采样 1:4 网格再按 4×4 展开。做一遍轻度 3×3 平滑让网格起伏自然。
    /// </summary>
    private static byte[]? NoiseHeightGrid(int mc, long seed, int dim, bool large, int left, int top, int cells, int scale, int[] biomes)
    {
        float[]? raw;
        int qW, x4, z4, qStep;
        if (scale >= 4)
        {
            qStep = scale / 4;                  // 每个输出格跨越的 quart 数（1/4/16/64）
            qW = cells;
            var off = qStep >= 2 ? qStep / 2 : 0;   // 采样格中心
            x4 = FloorDiv(left, 4) + off;
            z4 = FloorDiv(top, 4) + off;
            raw = SeedMapNative.ApproxHeights(mc, seed, dim, large, x4, z4, qW, qW);
            if (raw is null) return null;
        }
        else
        {
            // scale == 1：一个输出格 = 1 方块，无法在 1:4 网格上逐格取点；先取 1:4 高度再展开到每 4 格
            qStep = 1;
            qW = (cells + 3) / 4;
            x4 = FloorDiv(left, 4);
            z4 = FloorDiv(top, 4);
            raw = SeedMapNative.ApproxHeights(mc, seed, dim, large, x4, z4, qW, qW);
            if (raw is null) return null;
        }

        var heights = new byte[cells * cells];
        for (var z = 0; z < cells; z++)
        {
            var qz = Math.Min(qW - 1, z / qStep);
            for (var x = 0; x < cells; x++)
            {
                var qx = Math.Min(qW - 1, x / qStep);
                var y = raw[qz * qW + qx];
                if (!float.IsFinite(y)) y = 64;
                var h = (int)MathF.Round(y);
                h = Math.Clamp(h, 0, 255);
                var idx = z * cells + x;
                if (dim == 0 && IsWaterBiome(biomes[idx]) && h < 62) h = 62;
                heights[idx] = (byte)h;
            }
        }

        // 轻度平滑（只一遍，中心权重 2）：去掉栅格感但不抹平山脉
        var sm = new byte[heights.Length];
        for (var z = 0; z < cells; z++)
        {
            for (var x = 0; x < cells; x++)
            {
                int sum = 0, cnt = 0;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = x + dx; var nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= cells || nz >= cells) continue;
                    var w = dx == 0 && dz == 0 ? 2 : 1;
                    sum += heights[nz * cells + nx] * w; cnt += w;
                }
                var v = (byte)(sum / Math.Max(1, cnt));
                var idx = z * cells + x;
                if (dim == 0 && IsWaterBiome(biomes[idx]) && v < 62) v = 62;   // 平滑后水面仍保持在海平面
                sm[idx] = v;
            }
        }
        return sm;
    }

    private static int FloorDiv(int v, int d) => v >= 0 ? v / d : -((-v + d - 1) / d);
    private async Task<object?> SeedMapRenderAsync(JsonElement p)
    {
        var mc = Int(p, "mc", 0);
        var seedText = Str(p, "seed", "0");
        if (!long.TryParse(seedText, out var seed)) seed = StableSeed(seedText);
        var dim = Int(p, "dim", 0);
        var scale = Math.Max(1, Int(p, "scale", 16));
        // cubiomes 只支持 1 / 4 / 16 / 64 / 256 这几档；其它值按最近的一档处理，避免原生层拿到奇怪的步长
        { var allowed = new[] { 1, 4, 16, 64, 256 }; if (Array.IndexOf(allowed, scale) < 0) scale = allowed.OrderBy(s => Math.Abs(s - scale)).First(); }
        var cells = Math.Clamp(Int(p, "cells", 256), 32, 512);
        var centerX = Int(p, "centerX", 0);
        var centerZ = Int(p, "centerZ", 0);
        var large = Bool(p, "largeBiomes");
        var showStructures = Bool(p, "showStructures", true);
        ulong? customMask = null;   // 前端勾选的结构集合（非空时按它过滤，不再用默认集）
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("types", out var typesEl) && typesEl.ValueKind == JsonValueKind.Array)
        {
            // types: 数组表示只显示这些类型（前端复选框）
            var list = new List<int>();
            foreach (var t in typesEl.EnumerateArray()) if (t.TryGetInt32(out var tv)) list.Add(tv);
            if (list.Count == 0) showStructures = false;
            else if (list.Count < 25)
            {
                ulong mask = 0;
                for (var t = 1; t < 32; t++) if (!list.Contains(t)) mask |= 1UL << t;
                customMask = mask;
            }
        }

        var span = cells * scale;
        var left = AlignDown(centerX - span / 2, scale);
        var top = AlignDown(centerZ - span / 2, scale);

        return await Task.Run(() =>
        {
            var grid = SeedMapNative.GenerateBiomes(mc, seed, dim, scale, left, top, cells, cells, large);
            if (grid is null)
                return (object)new { ok = false, error = "当前版本 / 维度组合不受支持，换个版本试试" };

            var palette = SeedMapNative.Colors;
            var argb = new int[cells * cells];
            for (var i = 0; i < grid.Length; i++)
            {
                var id = Math.Clamp(grid[i], 0, 255);
                var o = id * 3;
                argb[i] = unchecked((int)(0xFF000000u | ((uint)palette[o] << 16) | ((uint)palette[o + 1] << 8) | palette[o + 2]));
            }
            var png = PngWriter.Encode(argb, cells, cells);
            // 3D 高度网格：主世界 / 末地优先用 cubiomes 的地表噪声高度（mapApproxHeight，近似真实地形：
            // 山脉、河谷、海岸线都来自密度噪声本身）；算不出来（下界 / 原生库失败）再退回按群系估算。
            byte[]? heights = null;
            var fromNoise = false;
            try
            {
                if (dim == 0 || dim == 1) { heights = NoiseHeightGrid(mc, seed, dim, large, left, top, cells, scale, grid); fromNoise = heights is not null; }
            }
            catch (Exception ex) { Log.Warn("SeedMap", "噪声高度场失败，回退到群系估算：" + ex.Message); }
            if (heights is null)
            {
                heights = new byte[grid.Length];
                for (var i = 0; i < grid.Length; i++) heights[i] = EstimateHeight(grid[i], dim);
                // 按群系逐格取高度会形成方块状断崖：做两遍 3x3 均值平滑，让 3D 起伏自然一些（仍是示意高度）
                if (dim == 0)
                {
                    for (var pass = 0; pass < 2; pass++)
                    {
                        var sm = new byte[heights.Length];
                        for (var z = 0; z < cells; z++)
                        {
                            for (var x = 0; x < cells; x++)
                            {
                                int sum = 0, cnt = 0;
                                for (var dz = -1; dz <= 1; dz++)
                                for (var dx = -1; dx <= 1; dx++)
                                {
                                    var nx = x + dx; var nz = z + dz;
                                    if (nx < 0 || nz < 0 || nx >= cells || nz >= cells) continue;
                                    var w = dx == 0 && dz == 0 ? 2 : 1;
                                    sum += heights[nz * cells + nx] * w; cnt += w;
                                }
                                sm[z * cells + x] = (byte)(sum / Math.Max(1, cnt));
                            }
                        }
                        heights = sm;
                    }
                }
            }

            List<object> structs = new();
            (int X, int Z)? spawn = null;
            if (showStructures)
            {
                var mask = customMask ?? BlockedMaskFor(span);
                var hits = SeedMapNative.Structures(mc, seed, dim, left, top, span, span, mask, 4000);
                structs = hits.Select(h => (object)new
                {
                    type = h.Type,
                    x = h.X,
                    z = h.Z,
                }).ToList();
            }
            if (dim == 0) spawn = SeedMapNative.Spawn(mc, seed, large);

            return (object)new
            {
                ok = true,
                dataUrl = "data:image/png;base64," + Convert.ToBase64String(png),
                heights = Convert.ToBase64String(heights),
                heightsApprox = fromNoise,   // true：噪声高度（近似真实地形）；false：按群系估算的退路
                heightStep = scale >= 4 ? scale : 4,   // 一个高度采样的水平跨度（方块）
                left,
                top,
                span,
                scale,
                cells,
                structures = structs,
                spawn = spawn is { } sp ? new { x = sp.X, z = sp.Z } : null,
            };
        });
    }

    // ================================================================ 区块编辑

    // 直接导入的存档（不要求属于任何已安装的实例 / 版本），folder 形如 "import:0" → 存档根目录绝对路径
    private readonly Dictionary<string, string> _importedWorlds = new(StringComparer.OrdinalIgnoreCase);

    private async Task<object?> ChunkImportAsync(JsonElement p)
    {
        try
        {
            // 有 path 参数就直接用它（拖放 / 脚本导入）；否则弹出文件夹选择框
            var path = Str(p, "path");
            if (string.IsNullOrWhiteSpace(path))
                path = await Quartzcraft.Core.FilePicker.PickFolderAsync(_window, "选择存档文件夹（里面要有 level.dat）");
            if (string.IsNullOrWhiteSpace(path)) return new { ok = false, cancelled = true };
            path = Path.GetFullPath(path.TrimEnd('\\', '/'));
            if (!File.Exists(Path.Combine(path, "level.dat")))
                return new { ok = false, error = "这个文件夹里没有 level.dat，不是 Minecraft 存档（请选到具体存档文件夹，例如 saves\\新的世界）" };
            if (!Directory.Exists(Path.Combine(path, "region")) && !Directory.Exists(Path.Combine(path, "DIM-1")) && !Directory.Exists(Path.Combine(path, "DIM1")))
                return new { ok = false, error = "存档里没有 region 目录，可能不是 Java 版存档" };
            var existing = _importedWorlds.FirstOrDefault(kv => string.Equals(kv.Value, path, StringComparison.OrdinalIgnoreCase)).Key;
            string folder;
            if (existing is not null) folder = existing;
            else { folder = "import:" + _importedWorlds.Count; _importedWorlds[folder] = path; }
            Log.Info("ChunkEdit", $"已导入存档：{path}");
            return new { ok = true, folder, name = Path.GetFileName(path), path, worlds = ImportedWorldsInfo() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object[] ImportedWorldsInfo() => _importedWorlds.Select(kv => (object)new
    {
        folder = kv.Key,
        name = Path.GetFileName(kv.Value.TrimEnd('\\', '/')),
        path = kv.Value,
    }).ToArray();

    private string ResolveWorldPath(string instanceName, string worldFolder, out McInstance instance)
    {
        if (!string.IsNullOrEmpty(worldFolder) && _importedWorlds.TryGetValue(worldFolder, out var importedPath))
        {
            // 导入的存档：直接按目录打开，不去找实例 / 版本，也不要求「已安装」
            instance = null!;
            return importedPath;
        }
        instance = RequireInstance(instanceName);
        var world = _app.Worlds.Scan(instance).FirstOrDefault(w => w.Folder == worldFolder || w.Name == worldFolder)
                    ?? throw new InvalidOperationException("找不到存档：" + worldFolder);
        return world.Path;
    }

    /// <summary>解析世界目录与该维度的 region 目录（区块编辑的 Java / C# 两条引擎共用）。</summary>
    private string RequireRegionDir(string instanceName, string worldFolder, int dim, out string worldPath)
    {
        worldPath = ResolveWorldPath(instanceName, worldFolder, out _);
        var regionDir = ChunkMap.DimRegionDir(worldPath, dim);
        if (!Directory.Exists(regionDir))
            throw new InvalidOperationException("这个维度还没有生成过（缺少 region 目录）");
        return regionDir;
    }

    private ChunkMap RequireChunkMap(string instanceName, string worldFolder, int dim, out McInstance instance, out string worldPath)
    {
        worldPath = ResolveWorldPath(instanceName, worldFolder, out instance);
        var regionDir = ChunkMap.DimRegionDir(worldPath, dim);
        if (!Directory.Exists(regionDir))
            throw new InvalidOperationException("这个维度还没有生成过（缺少 region 目录）");
        var key = regionDir.ToLowerInvariant();
        if (_chunkMaps.TryGetValue(key, out var map)) return map;
        map = ChunkMap.Load(regionDir, worldPath);
        _chunkMaps[key] = map;
        return map;
    }

    private static object[] ChunkArray(ChunkMap map) => map.Chunks.Values.Select(c => (object)new
    {
        x = c.X,
        z = c.Z,
        color = unchecked((int)c.SurfaceArgb),
        status = c.Status,
        inhabited = c.InhabitedTime,
        surface = c.SurfaceBlock,
        // 叠加层 / 谓词用的附加指标（MCA Selector 的地图叠加层同款数据）
        lastUpdate = c.LastUpdate,
        dataVersion = c.DataVersion,
        entities = c.EntityCount,
        blockEntities = c.BlockEntityCount,
    }).ToArray();

    private object ChunksPayload(ChunkMap map, string? note = null)
    {
        var list = map.Chunks.Values.ToList();

        int minX = 0, maxX = 0, minZ = 0, maxZ = 0;
        if (list.Count > 0)
        {
            minX = list.Min(c => c.X); maxX = list.Max(c => c.X);
            minZ = list.Min(c => c.Z); maxZ = list.Max(c => c.Z);
        }

        return new
        {
            ok = true,
            chunks = ChunkArray(map),
            bounds = new { minX, maxX, minZ, maxZ },
            count = list.Count,
            canUndo = map.CanUndo,
            undoDepth = map.UndoDepth,
            note,
        };
    }

    private async Task<object?> ChunkLoadAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        try
        {
            // 优先 Java 引擎（会话内缓存摘要、撤销栈、剪贴板）；Java 不可用时回退 C# ChunkMap
            var regionDir = RequireRegionDir(instanceName, worldFolder, dim, out var worldPath);
            var viaJava = await ChunkLoadJavaAsync(regionDir, worldPath);
            if (viaJava is not null) return viaJava;
            var map = await Task.Run(() => RequireChunkMap(instanceName, worldFolder, dim, out _, out _));
            return ChunksPayload(map);
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, chunks = Array.Empty<object>(), count = 0 };
        }
    }

    private async Task<object?> ChunkOpAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        var op = Str(p, "op").ToLowerInvariant();
        var yMin = Int(p, "yMin", ChunkNbt.WorldMinY);
        var yMax = Int(p, "yMax", ChunkNbt.WorldMaxY);
        // 统一成合法范围：min ≤ max，且限制在世界高度 -64..319 与单个 section 对齐之外的范围由原生层处理
        if (yMin > yMax) (yMin, yMax) = (yMax, yMin);
        yMin = Math.Clamp(yMin, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY);
        yMax = Math.Clamp(yMax, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY);

        if (_app.Launch.IsRunning)
            return new { ok = false, error = "游戏正在运行，先退出游戏再改存档" };

        var chunks = new List<(int X, int Z)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("chunks", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 2 &&
                    c[0].TryGetInt32(out var cx) && c[1].TryGetInt32(out var cz))
                    chunks.Add((cx, cz));
            }
        }

        try
        {
            var regionDir = RequireRegionDir(instanceName, worldFolder, dim, out var worldPath);
            // 优先 Java 引擎；返回 null 表示交给下面的 C# ChunkMap（Java 不可用 / 剪贴板在 C# 手里）
            var viaJava = await ChunkOpJavaAsync(regionDir, worldPath, worldFolder, op, chunks, p, yMin, yMax);
            if (viaJava is not null) return viaJava;

            var map = await Task.Run(() => RequireChunkMap(instanceName, worldFolder, dim, out _, out _));
            var label = worldFolder;

            switch (op)
            {
                case "copy":
                {
                    if (chunks.Count == 0) return new { ok = false, error = "先左键选中要复制的区块" };
                    var clip = await Task.Run(() => map.CopyChunks(chunks, yMin, yMax, label));
                    if (!clip.Ok) return new { ok = false, error = clip.Error ?? "复制失败" };
                    _javaClip = null;
                    _clipboard = clip;
                    return new { ok = true, message = $"已复制 {clip.Count} 个区块（Y {clip.YMin}…{clip.YMax}）", clipboard = ChunkClipboardInfo() };
                }
                case "cut":
                {
                    if (chunks.Count == 0) return new { ok = false, error = "先左键选中要剪切的区块" };
                    var clip = await Task.Run(() => map.CopyChunks(chunks, yMin, yMax, label));
                    if (!clip.Ok) return new { ok = false, error = clip.Error ?? "复制失败，未删除任何区块" };
                    _javaClip = null;
                    _clipboard = clip;
                    var res = await Task.Run(() => map.DeleteChunks(chunks));
                    if (!res.Ok) return new { ok = false, error = res.Error ?? "剪切失败" };
                    DropJavaChunkSession(regionDir);   // 磁盘已由 C# 改写，Java 会话内存里的区域文件作废
                    return new { ok = true, message = $"已剪切 {clip.Count} 个区块并写入存档", clipboard = ChunkClipboardInfo(), chunks = ChunkArray(map), canUndo = map.CanUndo, undoDepth = map.UndoDepth };
                }
                case "paste":
                {
                    if (_clipboard is null || !_clipboard.Ok) return new { ok = false, error = "剪贴板是空的，先复制或剪切区块" };
                    var tx = Int(p, "targetX", int.MinValue);
                    var tz = Int(p, "targetZ", int.MinValue);
                    if (tx == int.MinValue || tz == int.MinValue) return new { ok = false, error = "缺少粘贴目标坐标" };
                    var transform = Str(p, "transform", "none");
                    var res = await Task.Run(() => map.Paste(_clipboard, tx, tz, transform));
                    if (!res.Ok) return new { ok = false, error = res.Error ?? "粘贴失败" };
                    DropJavaChunkSession(regionDir);
                    var tLabel = ChunkNbt.TransformLabel(transform);
                    return new { ok = true, message = $"已粘贴 {_clipboard.Count} 个区块到 ({tx}, {tz})" + (transform != "none" ? $"（{tLabel}）" : ""), chunks = ChunkArray(map), canUndo = map.CanUndo, undoDepth = map.UndoDepth };
                }
                case "regen":
                {
                    if (chunks.Count == 0) return new { ok = false, error = "先左键选中要重新生成的区块" };
                    var res = await Task.Run(() => map.Regenerate(chunks, yMin, yMax));
                    if (!res.Ok) return new { ok = false, error = res.Error ?? "重新生成失败" };
                    DropJavaChunkSession(regionDir);
                    var full = ChunkNbt.CoversFullHeight(yMin, yMax);
                    return new { ok = true, message = full ? $"已移除 {res.Removed} 个区块，下次进游戏会按种子重新生成" : $"已清空 {chunks.Count} 个区块的 Y {yMin}…{yMax} 段", chunks = ChunkArray(map), canUndo = map.CanUndo, undoDepth = map.UndoDepth };
                }
                case "air":
                {
                    if (chunks.Count == 0) return new { ok = false, error = "先左键选中要替换的区块" };
                    // 替换为空气：保留区块本身，把方块 section 清成空气。
                    // ChunkMap.Regenerate 在 Y 段不是整列时走的是 ClearSections；整列时它会把区块删掉，
                    // 所以这里把上限收 1 格（-64..318 仍对齐到全部 24 个 section），保证走 ClearSections。
                    var airMin = Math.Min(yMin, yMax);
                    var airMax = Math.Max(yMin, yMax);
                    if (ChunkNbt.CoversFullHeight(airMin, airMax)) airMax = ChunkNbt.WorldMaxY - 1;
                    var res = await Task.Run(() => map.Regenerate(chunks, airMin, airMax));
                    if (!res.Ok) return new { ok = false, error = res.Error ?? "替换为空气失败" };
                    DropJavaChunkSession(regionDir);
                    return new { ok = true, message = $"已把 {chunks.Count} 个区块的方块替换为空气（Y {airMin}…{airMax}）", chunks = ChunkArray(map), canUndo = map.CanUndo, undoDepth = map.UndoDepth };
                }
                default:
                    return new { ok = false, error = "未知的区块操作：" + op };
            }
        }
        catch (Exception ex)
        {
            Log.Error("WebBridge", $"区块操作 {op} 失败：{ex.Message}");
            return new { ok = false, error = ex.Message };
        }
    }

    private async Task<object?> ChunkUndoAsync(JsonElement p)
    {
        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        try
        {
            var regionDir = RequireRegionDir(instanceName, worldFolder, dim, out var worldPath);
            var viaJava = await ChunkUndoJavaAsync(regionDir, worldPath);
            if (viaJava is not null) return viaJava;

            var map = await Task.Run(() => RequireChunkMap(instanceName, worldFolder, dim, out _, out _));
            var had = map.CanUndo;
            // ChunkMap.Undo()：成功返回 null，失败返回错误文案；之前把返回值当成功标志写反了
            var msg = await Task.Run(() => map.Undo());
            var ok = had && msg is null;
            if (ok) DropJavaChunkSession(regionDir);   // 磁盘已还原，Java 会话内存里的区域文件作废
            return new
            {
                ok,
                message = ok ? "已撤销上一步" : (msg ?? "没有可撤销的操作"),
                chunks = ChunkArray(map),
                canUndo = map.CanUndo,
                undoDepth = map.UndoDepth,
            };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object? ChunkClipboardInfo()
    {
        if (_javaClip is not null) return _javaClip.Info;   // Java 会话持有的剪贴板（字段与 C# 版一致）
        if (_clipboard is null || !_clipboard.Ok) return null;
        return new
        {
            count = _clipboard.Count,
            sizeX = _clipboard.SizeX,
            sizeZ = _clipboard.SizeZ,
            yMin = _clipboard.YMin,
            yMax = _clipboard.YMax,
            fullHeight = _clipboard.FullHeight,
            source = _clipboard.SourceLabel,
            created = _clipboard.Created,
        };
    }


    /// <summary>种子地图 3D 漫游用的官方方块贴图（草方块 / 石头 / 沙子 / 水 / 雪 …），同样来自 BlockTextures。</summary>
    private async Task<object?> SeedMapTexturesAsync(JsonElement p)
    {
        var instName = Str(p, "instance");
        return await Task.Run<object?>(() =>
        {
            try
            {
                McInstance? inst = null;
                try { if (!string.IsNullOrWhiteSpace(instName)) inst = _app.Instances.FindByName(instName); } catch { }
                string[] blocks =
                {
                    "minecraft:grass_block", "minecraft:dirt", "minecraft:stone", "minecraft:sand", "minecraft:water", "minecraft:snow_block",
                    "minecraft:gravel", "minecraft:sandstone", "minecraft:oak_leaves", "minecraft:ice", "minecraft:terracotta", "minecraft:mycelium",
                    "minecraft:podzol", "minecraft:mud", "minecraft:moss_block", "minecraft:deepslate",
                    "minecraft:gold_block", "minecraft:command_block", "minecraft:ancient_debris", "minecraft:diamond_block",
                };
                string? jar = null;
                try { jar = BlockTextures.FindClientJar(_app.Settings.GameDirs, inst?.VersionId); } catch { }
                if (jar is null) { try { jar = BlockTextures.FindClientJar(Paths.DefaultGameDirs(), inst?.VersionId); } catch { } }
                var cacheDir = Path.Combine(Paths.DataDir, "textures", "block");
                if (jar is null)
                {
                    try { BlockTextures.PrefetchAsync(blocks, inst?.VersionId, cacheDir).GetAwaiter().GetResult(); } catch { }
                }
                using var tex = BlockTextures.Open(jar, cacheDir);
                var list = new List<object>();
                foreach (var n in blocks)
                {
                    try
                    {
                        list.Add(new
                        {
                            name = n,
                            top = TexDataUrl(tex.Get(n, 2)),
                            side = TexDataUrl(tex.Get(n, 0)),
                            bottom = TexDataUrl(tex.Get(n, 3)),
                        });
                    }
                    catch { list.Add(new { name = n }); }
                }
                return new { ok = true, textures = list, loaded = tex.LoadedCount, missing = tex.MissingCount, source = tex.SourceJar ?? "" };
            }
            catch (Exception ex) { return new { ok = false, error = ex.Message }; }
        });
    }
}

/// <summary>极简 PNG 编码器（RGBA，不依赖第三方库）：种子地图的群系网格用它变成 data URL。</summary>
internal static class PngWriter
{
    private static readonly uint[] CrcTable = MakeTable();

    private static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static void WriteBe(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var t = Encoding.ASCII.GetBytes(type);
        WriteBe(s, (uint)data.Length);
        s.Write(t, 0, t.Length);
        s.Write(data, 0, data.Length);
        WriteBe(s, Crc(t, data));
    }

    public static byte[] Encode(int[] argb, int w, int h)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
        ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
        ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        Chunk(ms, "IHDR", ihdr);

        using var raw = new MemoryStream();
        for (var y = 0; y < h; y++)
        {
            raw.WriteByte(0);
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var c = argb[row + x];
                raw.WriteByte((byte)((c >> 16) & 255));
                raw.WriteByte((byte)((c >> 8) & 255));
                raw.WriteByte((byte)(c & 255));
                raw.WriteByte((byte)((c >> 24) & 255));   // 保留 alpha：方块贴图 / 皮肤预览靠透明通道镂空
            }
        }

        using var comp = new MemoryStream();
        using (var z = new ZLibStream(comp, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(z);
        }
        Chunk(ms, "IDAT", comp.ToArray());
        Chunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }
}
