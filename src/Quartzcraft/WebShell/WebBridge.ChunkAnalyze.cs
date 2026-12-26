using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services.World;

namespace Quartzcraft.WebShell;

/// <summary>
/// 真实存档数据的「选区分析」：只读所选区块的 NBT，统计矿石方块数量、容器（箱子等）与战利品表 / 物品，
/// 以及实体 / 方块实体数量。数据来自真实存档（不是种子估算），不会修改存档。
/// </summary>
public sealed partial class WebBridge
{
    private async Task<object?> ChunkAreaAnalyzeAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        var chunks = ParseChunkCoords(p, "chunks");
        if (chunks.Count == 0) return new { ok = false, error = "先在左侧选一些区块（左键 / 拖动框选，或全选 / 筛选后再分析）" };
        if (chunks.Count > 4096) return new { ok = false, error = "一次最多分析 4096 个区块，请分批框选" };
        try
        {
            var sw = Stopwatch.StartNew();
            var res = await Task.Run<object>(() =>
            {
                var map = RequireChunkMap(instanceName, worldFolder, dim, out _, out _);

                // 优先走 Rust 原生核心（native/breeze-core）：同一套方块级统计，读盘 / 解码更快；
                // 原生库不可用（或调用失败）时回退到下面的 C# 实现。
                if (BreezeCore.TryAreaAnalyze(map.RegionDir, chunks) is { } native)
                    return (object)native;

                var oreCounts = new Dictionary<string, long>(StringComparer.Ordinal);
                var containers = new List<object>();
                long entityTotal = 0, blockEntityTotal = 0;
                int scanned = 0, missing = 0, totalContainers = 0;

                foreach (var ck in chunks)
                {
                    var raw = map.ReadNbt(ck.X, ck.Z);
                    if (raw is null || raw.Length == 0) { missing++; continue; }
                    NbtCompound root;
                    try { root = NbtIO.ReadBytes(raw); } catch { missing++; continue; }
                    scanned++;
                    var body = ChunkTools.Body(root);

                    // ----- 方块：按 section 的调色板统计矿石数量 -----
                    var sections = ChunkTools.Sections(root);
                    if (sections is not null)
                    {
                        foreach (var item in sections.Items)
                        {
                            if (item is not NbtCompound sec) continue;
                            var states = sec["block_states"] as NbtCompound;
                            var palList = (states?["palette"] as NbtList) ?? (sec["Palette"] as NbtList);
                            if (palList is null || palList.Items.Count == 0) continue;
                            var names = new string[palList.Items.Count];
                            for (var i = 0; i < names.Length; i++)
                                names[i] = palList.Items[i] is NbtCompound pc && pc.TryGetString("Name", out var nm) ? ShortId(nm) : "air";
                            var data = (states?["data"] as NbtLongArray)?.Value ?? (sec["BlockStates"] as NbtLongArray)?.Value;
                            var counts = new long[names.Length];
                            if (data is null || names.Length == 1)
                            {
                                counts[0] = 4096;
                            }
                            else
                            {
                                var bits = Math.Max(4, BitsForCount(names.Length));
                                var perLong = 64 / bits;
                                var mask = (1L << bits) - 1;
                                for (var idx = 0; idx < 4096; idx++)
                                {
                                    var li = idx / perLong;
                                    if (li >= data.Length) break;
                                    var off = (idx % perLong) * bits;
                                    var v = (int)((data[li] >> off) & mask);
                                    if (v >= 0 && v < counts.Length) counts[v]++;
                                }
                            }
                            for (var i = 0; i < names.Length; i++)
                            {
                                if (counts[i] == 0) continue;
                                var id = names[i];
                                if (IsOreName(id)) oreCounts[id] = oreCounts.TryGetValue(id, out var old) ? old + counts[i] : counts[i];
                            }
                        }
                    }

                    // ----- 实体 / 方块实体 -----
                    var entities = root["entities"] as NbtList ?? body["entities"] as NbtList ?? body["Entities"] as NbtList;
                    entityTotal += entities?.Items.Count ?? 0;
                    var bes = root["block_entities"] as NbtList ?? body["block_entities"] as NbtList ?? body["TileEntities"] as NbtList;
                    blockEntityTotal += bes?.Items.Count ?? 0;
                    if (bes is not null)
                    {
                        foreach (var bi in bes.Items)
                        {
                            if (bi is not NbtCompound be) continue;
                            var id = be.TryGetString("id", out var bid) ? ShortId(bid) : "block_entity";
                            string? loot = be.TryGetString("LootTable", out var lt) && !string.IsNullOrWhiteSpace(lt) ? ShortId(lt) : null;
                            var items = new List<object>();
                            var isContainer = loot is not null;
                            if (be["Items"] is NbtList list)
                            {
                                isContainer = true;
                                foreach (var it in list.Items)
                                {
                                    if (it is not NbtCompound ic) continue;
                                    var iid = ic.TryGetString("id", out var s) ? ShortId(s) : ic.TryGetString("Name", out var s2) ? ShortId(s2) : "";
                                    if (iid.Length == 0) continue;
                                    long cnt = 1;
                                    if (ic.TryGetLong("count", out var cv)) cnt = cv;
                                    else if (ic.TryGetLong("Count", out var cv2)) cnt = cv2;
                                    items.Add(new { id = iid, count = cnt });
                                }
                            }
                            if (System.Text.RegularExpressions.Regex.IsMatch(id, "chest|barrel|hopper|dispenser|dropper|furnace|smoker|brewing_stand|shulker_box|vault|trial_spawner|chiseled_bookshelf|decorated_pot|crafter|jug|shelf")) isContainer = true;
                            if (!isContainer) continue;
                            totalContainers++;
                            if (containers.Count < 120)
                            {
                                be.TryGetInt("x", out var bx); be.TryGetInt("y", out var by); be.TryGetInt("z", out var bz);
                                containers.Add(new { chunkX = ck.X, chunkZ = ck.Z, x = bx, y = by, z = bz, id, lootTable = loot ?? "", items });
                            }
                        }
                    }
                }

                var ores = oreCounts.Select(kv => new { id = kv.Key, count = kv.Value }).OrderByDescending(o => o.count).ToArray();
                return (object)new
                {
                    ok = true,
                    scanned, missing,
                    chunksRequested = chunks.Count,
                    ores, oresTotal = (long)oreCounts.Values.Sum(),
                    containers, containerCount = totalContainers, containersTruncated = totalContainers > containers.Count,
                    entityCount = entityTotal, blockEntityCount = blockEntityTotal,
                    elapsedMs = 0,
                };
            });
            sw.Stop();
            return res;
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    private static string ShortId(string? raw)
    {
        var s = raw ?? "";
        var bracket = s.IndexOf('[');
        if (bracket >= 0) s = s[..bracket];
        return s.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase) ? s["minecraft:".Length..] : s;
    }

    private static bool IsOreName(string id)
        => id.EndsWith("_ore", StringComparison.Ordinal) || id is "ancient_debris" or "budding_amethyst" or "raw_iron_block" or "raw_gold_block" or "raw_copper_block";

    private static int BitsForCount(int count)
    {
        var bits = 0;
        while ((1 << bits) < count) bits++;
        return bits;
    }
}
