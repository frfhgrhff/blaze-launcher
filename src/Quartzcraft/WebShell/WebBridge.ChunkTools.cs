using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services.World;

namespace Quartzcraft.WebShell;

/// <summary>
/// 区块编辑的 MCA Selector 风格工具：条件筛选（chunk.filter）、字段修改（chunk.transform）、
/// 选区导出 / 导入 CSV（chunk.selectionExport / chunk.selectionImport）。
/// 写入仍走 ChunkMap.Transform：写前备份、出错回滚、可撤销。
/// </summary>
public sealed partial class WebBridge
{
    private static List<(int X, int Z)> ParseChunkCoords(JsonElement p, string key = "chunks")
    {
        var list = new List<(int X, int Z)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 2 &&
                    c[0].TryGetInt32(out var x) && c[1].TryGetInt32(out var z))
                    list.Add((x, z));
            }
        }
        return list;
    }

    private async Task<object?> ChunkFilterAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        var matchAll = Str(p, "match", "all") != "any";
        var criteria = new List<(string Type, string Op, string Value)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("criteria", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                var t = Str(c, "type");
                if (string.IsNullOrWhiteSpace(t)) continue;
                criteria.Add((t, Str(c, "op", "="), Str(c, "value")));
            }
        }
        if (criteria.Count == 0) return new { ok = false, error = "至少添加一条筛选条件" };

        HashSet<(int X, int Z)>? scope = null;
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.Array)
        {
            scope = new HashSet<(int X, int Z)>();
            foreach (var c in sc.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 2 &&
                    c[0].TryGetInt32(out var sx) && c[1].TryGetInt32(out var sz))
                    scope.Add((sx, sz));
            }
        }

        try
        {
            // 优先 Java 引擎（会话内已有区块摘要缓存）；Java 不可用时回退 C# ChunkMap
            var regionDir = RequireRegionDir(instanceName, worldFolder, dim, out var worldPath);
            var viaJava = await ChunkFilterJavaAsync(regionDir, worldPath, matchAll, criteria, scope?.ToList());
            if (viaJava is not null) return viaJava;

            var sw = Stopwatch.StartNew();
            var result = await Task.Run(() =>
            {
                var map = RequireChunkMap(instanceName, worldFolder, dim, out _, out _);
                List<(int X, int Z)> keys = scope is not null ? scope.ToList() : map.Chunks.Keys.ToList();
                var hits = new List<int[]>();
                int scanned = 0, failed = 0;
                foreach (var k in keys)
                {
                    var facts = map.FactsOf(k);
                    if (facts is null) { failed++; continue; }
                    scanned++;
                    var ok = matchAll
                        ? criteria.All(c => ChunkTools.Match(facts, k.X, k.Z, c.Type, c.Op, c.Value))
                        : criteria.Any(c => ChunkTools.Match(facts, k.X, k.Z, c.Type, c.Op, c.Value));
                    if (ok) hits.Add(new[] { k.X, k.Z });
                }
                return (hits, scanned, failed);
            });
            return new
            {
                ok = true,
                chunks = result.hits,
                count = result.hits.Count,
                scanned = result.scanned,
                failed = result.failed,
                elapsedMs = sw.ElapsedMilliseconds,
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = "筛选失败：" + ex.Message };
        }
    }

    private static readonly Dictionary<string, string> ChunkFieldLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deleteEntities"] = "删除实体",
        ["deleteBlockEntities"] = "删除方块实体（箱子/熔炉/告示牌等的数据）",
        ["replaceBlocks"] = "替换方块",
        ["setBiome"] = "设置群系",
        ["setStatus"] = "设置生成状态",
        ["fixStatus"] = "修复状态（empty→full）",
        ["inhabitedTime"] = "设置栖息时间",
        ["lastUpdate"] = "设置最后更新时间",
        ["dataVersion"] = "设置数据版本",
        ["deleteSections"] = "删除 Y 段 section",
        ["deleteStructures"] = "删除结构数据",
        ["preventRetrogen"] = "阻止追溯生成",
        ["forceBlend"] = "强制混合（blending_data）",
        ["fixHeightmaps"] = "清除高度图（由游戏重算）",
    };

    private async Task<object?> ChunkTransformAsync(JsonElement p)
    {
        await EnsureScanAsync();
        if (_app.Launch.IsRunning)
            return new { ok = false, error = "游戏正在运行，先退出游戏再改存档" };

        var instanceName = Str(p, "instance");
        var worldFolder = Str(p, "world");
        var dim = Int(p, "dim", 0);
        var field = Str(p, "field").Trim();
        var value = Str(p, "value").Trim();
        var fromId = Str(p, "from").Trim();
        var toId = Str(p, "to").Trim();
        var yMin = Math.Min(Int(p, "yMin", ChunkNbt.WorldMinY), Int(p, "yMax", ChunkNbt.WorldMaxY));
        var yMax = Math.Max(Int(p, "yMin", ChunkNbt.WorldMinY), Int(p, "yMax", ChunkNbt.WorldMaxY));
        if (!ChunkFieldLabels.TryGetValue(field, out var label))
            return new { ok = false, error = "未知的字段操作：" + field };

        var chunks = ParseChunkCoords(p);
        if (chunks.Count == 0) return new { ok = false, error = "先用左键选中要修改的区块（或先用筛选 / CSV 导入得到选区）" };

        // 参数校验放在写档之前：宁可什么都不动，也不要改了一半才发现参数不对
        long longVal = 0; int intVal = 0; string normalized = "";
        switch (field.ToLowerInvariant())
        {
            case "inhabitedtime":
            case "lastupdate":
                if (!long.TryParse(value, out longVal)) return new { ok = false, error = "请输入整数值（例如 0 或 72000）" };
                break;
            case "dataversion":
                if (!int.TryParse(value, out intVal)) return new { ok = false, error = "请输入整数数据版本号（例如 3955）" };
                break;
            case "setstatus":
                if (value.Length == 0) return new { ok = false, error = "请输入状态值，例如 full 或 minecraft:full" };
                break;
            case "setbiome":
            case "replaceblocks":
                break;
            case "deletestructures":
                break;
        }
        if (field.Equals("replaceBlocks", StringComparison.OrdinalIgnoreCase))
        {
            if (fromId.Length == 0) fromId = value;
            if (toId.Length == 0) return new { ok = false, error = "请填写要替换成的目标方块，例如 minecraft:stone" };
            if (fromId.Length == 0) return new { ok = false, error = "请填写要被替换的方块，例如 minecraft:dirt" };
            if (ChunkTools.NormalizeBlockId(fromId) == ChunkTools.NormalizeBlockId(toId)) return new { ok = false, error = "要替换的方块和目标方块相同" };
        }
        if (field.Equals("setBiome", StringComparison.OrdinalIgnoreCase) && value.Length == 0)
            return new { ok = false, error = "请填写群系 id，例如 minecraft:plains" };
        if (field.Equals("setBiome", StringComparison.OrdinalIgnoreCase)) normalized = ChunkTools.NormalizeBlockId(value);
        var structureIds = field.Equals("deleteStructures", StringComparison.OrdinalIgnoreCase)
            ? value.Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList()
            : new List<string>();

        try
        {
            // 优先 Java 引擎（写前备份/出错回滚/撤销栈语义与 C# 版一致）；Java 不可用时回退 C# ChunkMap
            var regionDir = RequireRegionDir(instanceName, worldFolder, dim, out var worldPath);
            var viaJava = await ChunkTransformJavaAsync(regionDir, worldPath, worldFolder, dim, field, label, value, fromId, toId, yMin, yMax, chunks);
            if (viaJava is not null) return viaJava;

            var map = RequireChunkMap(instanceName, worldFolder, dim, out _, out _);
            var sw = Stopwatch.StartNew();
            var result = await Task.Run(() => map.Transform(chunks, (cx, cz, raw) =>
            {
                if (raw is null) return null;
                var root = NbtIO.ReadBytes(raw);
                var changed = false;
                switch (field.ToLowerInvariant())
                {
                    case "deleteentities": changed = ChunkTools.DeleteEntities(root); break;
                    case "deleteblockentities": changed = ChunkTools.DeleteBlockEntities(root); break;
                    case "replaceblocks": changed = ChunkTools.ReplaceBlocks(root, fromId, toId) > 0; break;
                    case "setbiome": changed = ChunkTools.SetBiome(root, normalized) > 0; break;
                    case "setstatus": changed = ChunkTools.SetStatus(root, value); break;
                    case "fixstatus": changed = ChunkTools.FixStatus(root); break;
                    case "inhabitedtime": changed = ChunkTools.SetLongField(root, "InhabitedTime", longVal); break;
                    case "lastupdate": changed = ChunkTools.SetLongField(root, "LastUpdate", longVal); break;
                    case "dataversion": changed = ChunkTools.SetDataVersion(root, intVal, out _); break;
                    case "deletesections": changed = ChunkTools.DeleteSections(root, yMin, yMax) > 0; break;
                    case "deletestructures": changed = ChunkTools.DeleteStructures(root, structureIds) > 0; break;
                    case "preventretrogen": changed = ChunkTools.PreventRetrogen(root); break;
                    case "forceblend": changed = ChunkTools.ForceBlend(root); break;
                    case "fixheightmaps": changed = ChunkTools.ClearHeightmaps(root); break;
                }
                return changed ? NbtIO.Serialize(root, gzip: false) : null;
            }));

            DropJavaChunkSession(regionDir);   // C# 引擎已接管 / 可能改写磁盘：Java 会话内存里的区域文件作废
            if (!result.Ok) return new { ok = false, error = result.Error ?? "修改失败" };
            sw.Stop();
            var changedCount = result.Removed;
            var message = changedCount == 0
                ? $"「{label}」没有需要改动的内容（{chunks.Count} 个选中区块都已是目标状态或为空）"
                : $"已对 {changedCount} 个区块应用「{label}」";
            Log.Info("ChunkEdit", $"{message}（{worldFolder} dim={dim}, {sw.ElapsedMilliseconds}ms）");
            return new
            {
                ok = changedCount > 0,
                error = changedCount > 0 ? null : message,
                message,
                changed = changedCount,
                chunks = ChunkArray(map),
                canUndo = map.CanUndo,
                undoDepth = map.UndoDepth,
                backup = result.BackupPath,
                elapsedMs = sw.ElapsedMilliseconds,
            };
        }
        catch (Exception ex)
        {
            Log.Error("ChunkEdit", $"字段修改 {field} 失败：{ex.Message}");
            return new { ok = false, error = ex.Message };
        }
    }

    private async Task<object?> ChunkSelectionExportAsync(JsonElement p)
    {
        var chunks = ParseChunkCoords(p);
        if (chunks.Count == 0) return new { ok = false, error = "选区是空的，没有可导出的区块" };
        try
        {
            var suggested = $"selection-{DateTime.Now:yyyyMMdd-HHmmss}.csv";
            // 可选 path 参数：脚本 / 自动化直接给目标路径；界面不给时弹保存对话框
            var path = Str(p, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                path = await FilePicker.SaveFileAsync(_window, "导出选区为 CSV", suggested, "CSV 文件", "csv");
                if (string.IsNullOrWhiteSpace(path)) return new { ok = false, cancelled = true };
            }
            var sb = new StringBuilder();
            sb.AppendLine("x,z");
            foreach (var (x, z) in chunks.Distinct().OrderBy(c => c.X).ThenBy(c => c.Z)) sb.Append(x).Append(',').Append(z).Append('\n');
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return new { ok = true, path, count = chunks.Distinct().Count() };
        }
        catch (Exception ex) { return new { ok = false, error = "导出失败：" + ex.Message }; }
    }

    private async Task<object?> ChunkSelectionImportAsync(JsonElement p)
    {
        try
        {
            var path = Str(p, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                path = await FilePicker.PickFileAsync(_window, "选择要导入的选区 CSV（每行 x,z）", "CSV 文件", "csv", "txt");
                if (string.IsNullOrWhiteSpace(path)) return new { ok = false, cancelled = true };
            }
            var list = new List<int[]>();
            var seen = new HashSet<(int, int)>();
            var bad = 0;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim().TrimStart('\uFEFF');
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var parts = line.Split(new[] { ',', ';', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) { bad++; continue; }
                if (parts[0].Trim().TrimStart('"').Equals("x", StringComparison.OrdinalIgnoreCase)) continue;   // 表头
                if (int.TryParse(parts[0].Trim().Trim('"'), out var x) && int.TryParse(parts[1].Trim().Trim('"'), out var z))
                {
                    if (seen.Add((x, z))) list.Add(new[] { x, z });
                }
                else bad++;
            }
            if (list.Count == 0) return new { ok = false, error = "CSV 里没有读到有效的区块坐标（每行应为 x,z）" };
            return new { ok = true, chunks = list, count = list.Count, skipped = bad, path };
        }
        catch (Exception ex) { return new { ok = false, error = "导入失败：" + ex.Message }; }
    }
}
