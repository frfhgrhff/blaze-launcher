using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// MCA Selector 风格的区块 NBT 工具（纯函数：解析后的 NbtCompound 进、改完再序列化）：
///   · 字段修改：删除实体、替换方块、删除结构、删除 Y 段 section、设置状态 / 栖息时间 / 最后更新时间 /
///     数据版本 / 群系、修复状态、清除高度图（由游戏重算）、阻止追溯生成、强制混合。
///   · 区块筛选所需的统计：实体 / 方块实体数量、调色板里的方块、结构、群系。
/// 全部只动区块 NBT 本身，不碰 region 文件的读写与备份（那些由 ChunkMap 负责）。
/// </summary>
public static class ChunkTools
{
    public static NbtCompound Body(NbtCompound root) => root["Level"] as NbtCompound ?? root;

    public static NbtList? Sections(NbtCompound root) => (root["sections"] as NbtList) ?? (Body(root)["Sections"] as NbtList);

    public static int TagInt(NbtTag? tag) => tag switch
    {
        NbtByte b => b.Value,
        NbtShort s => s.Value,
        NbtInt i => i.Value,
        NbtLong l => (int)l.Value,
        _ => int.MinValue,
    };

    public static long TagLong(NbtTag? tag) => tag switch
    {
        NbtByte b => b.Value,
        NbtShort s => s.Value,
        NbtInt i => i.Value,
        NbtLong l => l.Value,
        _ => 0,
    };

    public static string NormalizeBlockId(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return s;
        return s.Contains(':') ? s : "minecraft:" + s;
    }

    /// <summary>去掉命名空间后的短名（用于"包含"类匹配）。</summary>
    public static string ShortName(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        var i = s.IndexOf(':');
        return i >= 0 ? s[(i + 1)..] : s;
    }

    // ================================================================== 字段修改

    /// <summary>删除区块里的实体（entities / 旧版 Level.Entities）。成功返回 true。对应 MCA 的 DeleteEntities。</summary>
    public static bool DeleteEntities(NbtCompound root)
    {
        var body = Body(root);
        var changed = false;
        if (root["entities"] is NbtList list) { list.Items.Clear(); changed = true; }
        if (!ReferenceEquals(root, body) && body["Entities"] is NbtList legacy) { legacy.Items.Clear(); changed = true; }
        if (!ReferenceEquals(root, body) && body["entities"] is NbtList legacy2) { legacy2.Items.Clear(); changed = true; }
        return changed;
    }

    /// <summary>删除方块实体（箱子 / 熔炉 / 告示牌等的数据）：block_entities / 旧版 Level.TileEntities。</summary>
    public static bool DeleteBlockEntities(NbtCompound root)
    {
        var body = Body(root);
        var changed = false;
        foreach (var c in new[] { root, body })
        {
            foreach (var key in new[] { "block_entities", "TileEntities" })
            {
                if (c[key] is NbtList list) { list.Items.Clear(); changed = true; }
            }
        }
        return changed;
    }

    /// <summary>
    /// 把方块 A 替换成方块 B（按调色板里的方块 id；匹配时忽略方块状态属性，替换后属性会被清掉，避免带到新方块上）。
    /// 返回改变的调色板条目数。
    /// </summary>
    public static int ReplaceBlocks(NbtCompound root, string fromId, string toId)
    {
        var from = NormalizeBlockId(fromId);
        var to = NormalizeBlockId(toId);
        if (from.Length == 0 || to.Length == 0 || from == to) return 0;
        var changed = 0;
        var sections = Sections(root);
        if (sections is null) return 0;
        foreach (var item in sections.Items)
        {
            if (item is not NbtCompound section) continue;
            var palette = Palette(section);
            if (palette is null) continue;
            foreach (var p in palette.Items)
            {
                if (p is not NbtCompound entry || !entry.TryGetString("Name", out var name)) continue;
                if (!string.Equals(NormalizeBlockId(name), from, StringComparison.Ordinal)) continue;
                entry.SetString("Name", to);
                entry.Children.Remove("Properties");
                changed++;
            }
        }
        if (changed > 0) ClearHeightmaps(root);
        return changed;
    }

    /// <summary>设置群系：把每个 section 群系调色板里的条目都改成指定群系 id（现代格式 biomes.palette）。返回改动的条目数。</summary>
    public static int SetBiome(NbtCompound root, string biomeId)
    {
        var target = NormalizeBlockId(biomeId);
        var changed = 0;
        var sections = Sections(root);
        if (sections is null) return 0;
        foreach (var item in sections.Items)
        {
            if (item is not NbtCompound section) continue;
            NbtList? palette = null;
            if (section["biomes"] is NbtCompound biomes) palette = biomes["palette"] as NbtList;
            if (palette is null && section["Biomes"] is NbtList legacy) palette = legacy;
            if (palette is null) continue;
            foreach (var p in palette.Items)
            {
                if (p is NbtString s) { if (!string.Equals(NormalizeBlockId(s.Value), target, StringComparison.Ordinal)) { s.Value = target; changed++; } }
                else if (p is NbtCompound pc) { pc.SetString("Name", target); changed++; }
            }
        }
        return changed;
    }

    /// <summary>设置 Status（同时照顾根与 Level）。返回是否变化。</summary>
    public static bool SetStatus(NbtCompound root, string status)
    {
        var body = Body(root);
        var changed = false;
        if (root.TryGetString("Status", out var a) && a != status) { root.SetString("Status", status); changed = true; }
        if (!ReferenceEquals(root, body) && body.TryGetString("Status", out var b) && b != status) { body.SetString("Status", status); changed = true; }
        return changed;
    }

    /// <summary>修复状态：Status 是 empty（空）但已有 section 的区块改成 full。返回是否变化。</summary>
    public static bool FixStatus(NbtCompound root)
    {
        var status = root.TryGetString("Status", out var s) ? s : (Body(root).TryGetString("Status", out var s2) ? s2 : "");
        var shortStatus = ShortName(status);
        if (shortStatus != "empty") return false;
        var sections = Sections(root);
        if (sections is null || sections.Items.Count == 0) return false;
        var target = status.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase) ? "minecraft:full" : "full";
        // 注意 ShortName 把 minecraft:full 变成 full；保留原 Status 的前缀风格
        return SetStatus(root, target);
    }

    public static bool SetLongField(NbtCompound root, string key, long value)
    {
        var body = Body(root);
        var changed = SetLongIn(root, key, value);
        if (!ReferenceEquals(root, body)) changed |= SetLongIn(body, key, value);
        return changed;
    }

    private static bool SetLongIn(NbtCompound c, string key, long value)
    {
        var old = c[key];
        if (old is NbtLong l) { if (l.Value == value) return false; l.Value = value; return true; }
        if (old is NbtInt i) { if (i.Value == value) return false; }
        c.SetLong(key, value);
        return true;
    }

    public static bool SetDataVersion(NbtCompound root, int version, out bool changed)
    {
        var old = root["DataVersion"];
        changed = old is not NbtInt iv || iv.Value != version;
        if (changed) root.SetInt("DataVersion", version);
        return changed;
    }

    /// <summary>清除 Heightmaps，让游戏下次加载时按方块重新计算。返回是否原本存在。</summary>
    public static bool ClearHeightmaps(NbtCompound root)
    {
        var body = Body(root);
        var had = root.Children.Remove("Heightmaps");
        if (!ReferenceEquals(root, body)) had |= body.Children.Remove("Heightmaps");
        return had;
    }

    /// <summary>
    /// 删除指定 Y 段（按 section 对齐）的 section 与其中的方块实体 / 实体；并清除高度图。
    /// 与「替换为空气」不同：这里直接把 section 从列表里摘掉（对应 MCA 的 DeleteSections）。
    /// </summary>
    public static int DeleteSections(NbtCompound root, int yMin, int yMax)
    {
        var sections = Sections(root);
        if (sections is null) return 0;
        var (min, max) = ChunkNbt.Align(yMin, yMax);
        var first = min / 16;
        var last = max / 16;
        var removed = 0;
        for (var i = sections.Items.Count - 1; i >= 0; i--)
        {
            if (sections.Items[i] is NbtCompound sec)
            {
                var sy = TagInt(sec["Y"]);
                if (sy == int.MinValue) sy = TagInt(sec["Y"]);
                if (sy >= first && sy <= last) { sections.Items.RemoveAt(i); removed++; }
            }
        }
        // 方块实体（y）/ 实体（Pos[1]）在这个高度范围内的也一并去掉，避免悬空数据
        var body = Body(root);
        RemoveYInRange(root, "block_entities", min, max);
        RemoveYInRange(body, "block_entities", min, max);
        RemoveYInRange(root, "TileEntities", min, max);
        RemoveYInRange(body, "TileEntities", min, max);
        RemovePosYInRange(root, "entities", min, max);
        RemovePosYInRange(body, "entities", min, max);
        RemovePosYInRange(body, "Entities", min, max);
        ClearHeightmaps(root);
        return removed;
    }

    private static void RemoveYInRange(NbtCompound c, string key, int min, int max)
    {
        if (c[key] is not NbtList list) return;
        for (var i = list.Items.Count - 1; i >= 0; i--)
        {
            var y = TagInt((list.Items[i] as NbtCompound)?["y"]);
            if (y != int.MinValue && (y < min || y > max)) list.Items.RemoveAt(i);
        }
    }

    private static void RemovePosYInRange(NbtCompound c, string key, int min, int max)
    {
        if (c[key] is not NbtList list) return;
        for (var i = list.Items.Count - 1; i >= 0; i--)
        {
            var y = PosY(list.Items[i] as NbtCompound);
            if (y.HasValue && (y.Value < min || y.Value > max)) list.Items.RemoveAt(i);
        }
    }

    private static int? PosY(NbtCompound? c)
    {
        if (c?["Pos"] is not NbtList pos || pos.Items.Count < 2) return null;
        return pos.Items[1] switch
        {
            NbtDouble d => (int)Math.Floor(d.Value),
            NbtFloat f => (int)Math.Floor(f.Value),
            _ => null,
        };
    }

    /// <summary>
    /// 删除结构数据里指定的结构（starts + References；旧版 Level.Structures.Starts/References）。
    /// ids 为空 = 删除所有结构数据；支持通配符 *（如 "minecraft:village_*"）；也接受不带命名空间的短名（自动补 minecraft:）。
    /// 返回删除的键数量。
    /// </summary>
    public static int DeleteStructures(NbtCompound root, IReadOnlyList<string> ids)
    {
        var body = Body(root);
        var removed = 0;
        removed += RemoveStructuresFrom(root, ids);
        if (!ReferenceEquals(root, body)) removed += RemoveStructuresFrom(body, ids);
        return removed;
    }

    private static int RemoveStructuresFrom(NbtCompound holder, IReadOnlyList<string> ids)
    {
        var removed = 0;
        var structures = (holder["structures"] as NbtCompound) ?? (holder["Structures"] as NbtCompound);
        if (structures is null) return 0;
        foreach (var part in new[] { "starts", "References", "Starts", "references" })
        {
            if (structures[part] is not NbtCompound map) continue;
            if (ids.Count == 0) { removed += map.Children.Count; map.Children.Clear(); continue; }
            foreach (var key in map.Children.Keys.ToList())
            {
                if (ids.Any(pattern => StructureMatches(key, pattern)))
                {
                    map.Children.Remove(key);
                    removed++;
                }
            }
            // 结构数据空了就把整个 structures 去掉，避免残留空壳
        }
        if (structures.Children.Count == 0) holder.Children.Remove(structures.Name.Length > 0 ? structures.Name : holder["Structures"] is not null ? "Structures" : "structures");
        return removed;
    }

    private static bool StructureMatches(string id, string pattern)
    {
        var p = (pattern ?? "").Trim().ToLowerInvariant();
        if (p.Length == 0) return false;
        var idLow = id.ToLowerInvariant();
        if (p == "*" || p == "all") return true;
        if (!p.Contains(':')) p = "minecraft:" + p;
        if (p.Contains('*'))
        {
            var rx = "^" + System.Text.RegularExpressions.Regex.Escape(p).Replace("\\*", ".*") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(idLow, rx);
        }
        // 精确 id，或给的是前缀（minecraft:village → 所有 village_* 变体）
        return idLow == p || idLow.StartsWith(p + "_", StringComparison.Ordinal);
    }

    /// <summary>阻止追溯生成（PreventRetrogen）：去掉 below_zero_retrogen 并把 Status 设为 full。</summary>
    public static bool PreventRetrogen(NbtCompound root)
    {
        var body = Body(root);
        var changed = false;
        if (body.Children.Remove("below_zero_retrogen")) changed = true;
        if (root.Children.Remove("below_zero_retrogen")) changed = true;
        var status = root.TryGetString("Status", out var s) ? s : "";
        var full = status.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase) ? "minecraft:full" : "full";
        if (status != full) { SetStatus(root, full); changed = true; }
        return changed;
    }

    /// <summary>
    /// 强制混合（ForceBlend，对齐 MCA Selector 的 1.18 实现）：在根上写 blending_data{min_section,max_section}
    /// （取 section 的 Y 范围），并去掉 Heightmaps 与 isLightOn，让游戏重新混合 / 刷新光照。
    /// 新版（1.21.5+ 已不再使用 blending_data）此字段不保证有效。
    /// </summary>
    public static bool ForceBlend(NbtCompound root)
    {
        var sections = Sections(root);
        if (sections is null || sections.Items.Count == 0) return false;
        var min = int.MaxValue;
        var max = int.MinValue;
        foreach (var item in sections.Items)
        {
            var y = TagInt((item as NbtCompound)?["Y"]);
            if (y == int.MinValue) continue;
            if (y < min) min = y;
            if (y > max) max = y;
        }
        if (min == int.MaxValue) return false;
        var bd = new NbtCompound { Name = "blending_data" };
        bd.Children["min_section"] = new NbtInt { Name = "min_section", Value = min };
        bd.Children["max_section"] = new NbtInt { Name = "max_section", Value = max };
        root.Children["blending_data"] = bd;
        ClearHeightmaps(root);
        root.Children.Remove("isLightOn");
        return true;
    }

    public static NbtList? Palette(NbtCompound section)
    {
        if (section["block_states"] is NbtCompound states) return states["palette"] as NbtList;
        return section["Palette"] as NbtList;
    }

    // ================================================================== 统计 / 筛选

    /// <summary>一个区块用于筛选的统计信息。</summary>
    public sealed class Facts
    {
        public long InhabitedTime;
        public long LastUpdate;
        public int DataVersion;
        public string Status = "";
        public int EntityCount;
        public int BlockEntityCount;
        public HashSet<string> Blocks = new(StringComparer.Ordinal);
        public HashSet<string> Structures = new(StringComparer.Ordinal);
        public HashSet<string> Biomes = new(StringComparer.Ordinal);
    }

    public static Facts Extract(byte[] rawNbt)
    {
        var root = NbtIO.ReadBytes(rawNbt);
        var body = Body(root);
        var f = new Facts();
        f.InhabitedTime = body.TryGetLong("InhabitedTime", out var it) ? it : (root.TryGetLong("InhabitedTime", out var it2) ? it2 : 0);
        f.LastUpdate = body.TryGetLong("LastUpdate", out var lu) ? lu : (root.TryGetLong("LastUpdate", out var lu2) ? lu2 : 0);
        f.DataVersion = root.TryGetInt("DataVersion", out var dv) ? dv : 0;
        f.Status = root.TryGetString("Status", out var st) ? st : (body.TryGetString("Status", out var st2) ? st2 : "");

        var ent = root["entities"] as NbtList ?? body["Entities"] as NbtList ?? body["entities"] as NbtList;
        f.EntityCount = ent?.Items.Count ?? 0;
        var be = root["block_entities"] as NbtList ?? body["block_entities"] as NbtList ?? body["TileEntities"] as NbtList;
        f.BlockEntityCount = be?.Items.Count ?? 0;

        var sections = Sections(root);
        if (sections is not null)
        {
            foreach (var item in sections.Items)
            {
                if (item is not NbtCompound sec) continue;
                var palette = Palette(sec);
                if (palette is not null)
                {
                    foreach (var p in palette.Items)
                    {
                        if (p is NbtCompound pc && pc.TryGetString("Name", out var name) && name.Length > 0)
                            f.Blocks.Add(NormalizeBlockId(name));
                    }
                }
                NbtList? bpal = sec["biomes"] is NbtCompound b && b["palette"] is NbtList bl ? bl : sec["Biomes"] as NbtList;
                if (bpal is not null)
                {
                    foreach (var p in bpal.Items)
                    {
                        if (p is NbtString bs && bs.Value.Length > 0) f.Biomes.Add(NormalizeBlockId(bs.Value));
                        else if (p is NbtCompound bc && bc.TryGetString("Name", out var bn)) f.Biomes.Add(NormalizeBlockId(bn));
                    }
                }
            }
        }

        foreach (var holder in new[] { root, body })
        {
            var structures = (holder["structures"] as NbtCompound) ?? (holder["Structures"] as NbtCompound);
            var starts = (structures?["starts"] as NbtCompound) ?? (structures?["Starts"] as NbtCompound);
            if (starts is not null) foreach (var k in starts.Children.Keys) f.Structures.Add(k.ToLowerInvariant());
        }
        return f;
    }

    /// <summary>数值比较：支持 >= <= > < = !=；其它运算符按 = 处理。</summary>
    public static bool Compare(double actual, string op, double want) => op switch
    {
        ">=" => actual >= want,
        "<=" => actual <= want,
        ">" => actual > want,
        "<" => actual < want,
        "!=" => Math.Abs(actual - want) > 1e-9,
        _ => Math.Abs(actual - want) <= 1e-9,
    };

    /// <summary>
    /// 判断一个区块是否满足一条筛选条件。
    /// 支持的 type：coords（value="minX,maxX,minZ,maxZ"）、radius（value="cx,cz,r"，单位：区块）、inhabited、lastUpdate、
    /// dataVersion、status（文本）、entities、blockEntities、block（方块 id，支持短名/通配符）、structure（短名或通配符）、biome。
    /// 未知类型返回 false（宁可漏选也不要错选）。
    /// </summary>
    public static bool Match(Facts f, int cx, int cz, string type, string op, string value)
    {
        op = (op ?? "=").Trim();
        value = (value ?? "").Trim();
        var neg = op.Equals("!=", StringComparison.Ordinal) || op.Equals("!contains", StringComparison.OrdinalIgnoreCase) || op.Equals("notcontains", StringComparison.OrdinalIgnoreCase);
        // 否定式运算符（!= / !contains / notcontains）；对 block / structure / biome 来说 contains 是肯定的"含有"
        switch ((type ?? "").ToLowerInvariant())
        {
            case "coords":
            {
                var p = SplitNums(value, 4);
                if (p is null) return false;
                var ok = cx >= p[0] && cx <= p[1] && cz >= p[2] && cz <= p[3];
                return neg ? !ok : ok;
            }
            case "radius":
            {
                var p = SplitNums(value, 3);
                if (p is null) return false;
                var dx = cx - p[0]; var dz = cz - p[1];
                var ok = dx * dx + dz * dz <= p[2] * p[2] + 1e-9;
                return neg ? !ok : ok;
            }
            case "inhabited": return NumOp(f.InhabitedTime, op, value);
            case "lastUpdate": return NumOp(f.LastUpdate, op, value);
            case "dataVersion": return NumOp(f.DataVersion, op, value);
            case "entities": return NumOp(f.EntityCount, op, value);
            case "blockEntities": return NumOp(f.BlockEntityCount, op, value);
            case "status":
            {
                var actual = ShortName(f.Status);
                var want = ShortName(value);
                var ok = op switch
                {
                    "contains" => actual.Contains(want, StringComparison.OrdinalIgnoreCase),
                    "!contains" => !actual.Contains(want, StringComparison.OrdinalIgnoreCase),
                    "!=" => !actual.Equals(want, StringComparison.OrdinalIgnoreCase),
                    _ => actual.Equals(want, StringComparison.OrdinalIgnoreCase),
                };
                return ok;
            }
            case "block":
            case "structure":
            case "biome":
            {
                HashSet<string> set = type.Equals("block", StringComparison.OrdinalIgnoreCase) ? f.Blocks
                    : type.Equals("biome", StringComparison.OrdinalIgnoreCase) ? f.Biomes : f.Structures;
                var want = NormalizeBlockId(value);
                bool Has(string id)
                {
                    var idLow = id.ToLowerInvariant();
                    if (want.Contains('*'))
                    {
                        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(want).Replace("\\*", ".*") + "$";
                        return System.Text.RegularExpressions.Regex.IsMatch(idLow, rx);
                    }
                    return idLow == want;
                }
                var ok = set.Any(Has);
                if (type.Equals("structure", StringComparison.OrdinalIgnoreCase) && !ok && !want.Contains('*'))
                {
                    // 结构：给短名也能命中（village → minecraft:village_plains 等）
                    ok = set.Any(id => ShortName(id).Contains(ShortName(want), StringComparison.OrdinalIgnoreCase));
                }
                return neg ? !ok : ok;
            }
            default: return false;
        }
    }

    private static bool NumOp(long actual, string op, string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var want)) return false;
        return Compare(actual, op, want);
    }

    private static double[]? SplitNums(string text, int count)
    {
        var parts = text.Split(new[] { ',', '，', ' ', ';', '；' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < count) return null;
        var result = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result[i])) return null;
        }
        return result;
    }
}
