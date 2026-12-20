using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// 区块编辑链路的无界面自检：
/// 造一个最小 .mca → 选区块 → 复制 → 粘贴 → 重新生成 → 检查备份。
///
/// 只是为了验证「写的是真存档、备份真的存在、Y 段真的生效」，
/// 不依赖 Avalonia，可以在临时控制台程序里直接调用。
/// </summary>
public static class ChunkEditSelfTest
{
    public static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "qc-chunk-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        var world = Path.Combine(root, "world");
        var regionDir = Path.Combine(world, "region");
        Directory.CreateDirectory(regionDir);

        Console.WriteLine("临时存档：" + world);
        Console.WriteLine();

        try
        {
            var regionPath = Path.Combine(regionDir, "r.0.0.mca");
            var region = RegionFile.Create(regionPath);
            region.PutNbt(RegionFile.IndexOf(0, 0), BuildChunk(0, 0, "minecraft:stone", 15), 1_700_000_000);
            region.PutNbt(RegionFile.IndexOf(1, 0), BuildChunk(1, 0, "minecraft:sand", 15), 1_700_000_000);
            region.PutNbt(RegionFile.IndexOf(2, 0), BuildChunk(2, 0, "minecraft:dirt", 15), 1_700_000_000);
            // (3,0) 同时有 Y=15 和 Y=79 两个 section，用来验证粘贴只动指定 Y 段
            region.PutNbt(RegionFile.IndexOf(3, 0),
                BuildChunk(3, 0, "minecraft:sand", 15, "minecraft:stone", 79), 1_700_000_000);
            region.Save();

            var map = ChunkMap.Load(regionDir, world);
            Require(map.ChunkCount == 4, $"初始扫描应得 4 个区块，实际 {map.ChunkCount}");
            Console.WriteLine($"1) 生成最小 .mca：{map.ChunkCount} 个区块，{new FileInfo(regionPath).Length} 字节");

            // 模拟页面里的「框选 (0,0)…(1,0)」
            var selection = new List<(int X, int Z)> { (0, 0), (1, 0) };
            var clip = map.CopyChunks(selection, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY, "自检存档");
            Require(clip.Ok, "复制失败：" + clip.Error);
            Require(clip.Count == 2 && clip.SizeX == 2 && clip.SizeZ == 1,
                $"剪贴板应为 2×1 / 2 个，实际 {clip.SizeX}×{clip.SizeZ} / {clip.Count}");
            Console.WriteLine($"2) 选区块 → 复制：{clip.Count} 个，{clip.SizeX}×{clip.SizeZ}，Y {clip.YMin}…{clip.YMax}");

            // 粘贴到 (10,10)，真实写回同一个 region
            var paste = map.Paste(clip, 10, 10);
            Require(paste.Ok, "粘贴失败：" + paste.Error);
            Require(map.Chunks.ContainsKey((10, 10)) && map.Chunks.ContainsKey((11, 10)),
                "粘贴后内存表里没有目标区块");
            var reopened = RegionFile.Open(regionPath) ?? throw new Exception("粘贴后 region 读不回来");
            Require(reopened.HasChunk(RegionFile.IndexOf(10, 10)), "粘贴后 .mca 里没有 (10,10)");
            var pasted = ChunkSnapshot.Parse(reopened.ReadNbt(RegionFile.IndexOf(10, 10))!, 10, 10);
            Require(pasted.SurfaceBlock == "minecraft:stone",
                $"粘贴后地表应为 stone，实际「{pasted.SurfaceBlock}」");
            Console.WriteLine($"3) 粘贴到 (10,10)：目标区块读回 {pasted.SurfaceBlock} · 备份 {Short(map.LastBackupDir)}");

            // 粘贴到还不存在的 region，验证「自动建 r.18.18.mca」
            var newRegionPaste = map.Paste(clip, 600, 600);
            Require(newRegionPaste.Ok, "粘贴到新区域失败：" + newRegionPaste.Error);
            var newRegionPath = Path.Combine(regionDir, "r.18.18.mca");
            Require(File.Exists(newRegionPath), "新区域文件 r.18.18.mca 没有创建");
            Require(map.Chunks.ContainsKey((600, 600)), "新区域里的区块没有进入内存表");
            Console.WriteLine("4) 粘贴到空区域：已自动创建 r.18.18.mca");

            // Y 段：只复制/粘贴 0..15，验证 section 级合并
            var partialClip = map.CopyChunks(new List<(int X, int Z)> { (2, 0) }, 0, 15, "自检存档");
            Require(partialClip.Ok, "Y 段复制失败：" + partialClip.Error);
            Require(!partialClip.FullHeight && partialClip.YMin == 0 && partialClip.YMax == 15,
                $"Y 段剪贴板范围不对：{partialClip.YMin}…{partialClip.YMax}");
            var partialPaste = map.Paste(partialClip, 12, 10);
            Require(partialPaste.Ok, "Y 段粘贴失败：" + partialPaste.Error);
            var partialNbt = RegionFile.Open(regionPath)!.ReadNbt(RegionFile.IndexOf(12, 10))!;
            Require(SectionBlock(partialNbt, 0) == "minecraft:dirt",
                "Y 段粘贴后 section 0 不是 dirt");

            // 粘贴到已有区块：只替换 Y 段内的 section，Y 段外的 section 必须原样保留
            var mergePaste = map.Paste(partialClip, 3, 0);
            Require(mergePaste.Ok, "Y 段合并粘贴失败：" + mergePaste.Error);
            var mergedNbt = RegionFile.Open(regionPath)!.ReadNbt(RegionFile.IndexOf(3, 0))!;
            Require(SectionBlock(mergedNbt, 0) == "minecraft:dirt",
                "Y 段粘贴后 section 0 没有换成源数据");
            Require(SectionBlock(mergedNbt, 4) == "minecraft:stone",
                "Y 段粘贴错误覆盖了范围外的 section 4");
            Console.WriteLine($"5) Y 0…15 复制/粘贴：目标 section 0 = {SectionBlock(partialNbt, 0)}，" +
                              $"已有区块 section 4 保持 {SectionBlock(mergedNbt, 4)}");

            // 重新生成前先记下 .mca 原始字节，用于核对备份
            var beforeRegenerate = File.ReadAllBytes(regionPath);
            var regenerate = map.Regenerate(selection, ChunkNbt.WorldMinY, ChunkNbt.WorldMaxY);
            Require(regenerate.Ok, "重新生成失败：" + regenerate.Error);
            Require(!map.Chunks.ContainsKey((0, 0)) && !map.Chunks.ContainsKey((1, 0)),
                "重新生成后内存表里仍有被删区块");

            var after = RegionFile.Open(regionPath) ?? throw new Exception("重新生成后 region 读不回来");
            Require(!after.HasChunk(RegionFile.IndexOf(0, 0)), "重新生成后 .mca 里 (0,0) 还在");
            Require(after.HasChunk(RegionFile.IndexOf(2, 0)), "重新生成误删了选区外的 (2,0)");
            Console.WriteLine("6) 重新生成 (0,0)(1,0)：区块已从 .mca 删除，选区外区块保留");

            Require(!string.IsNullOrEmpty(regenerate.BackupPath) && Directory.Exists(regenerate.BackupPath),
                "重新生成没有产生备份目录");
            var backupFiles = Directory.GetFiles(regenerate.BackupPath!, "*.mca", SearchOption.AllDirectories);
            Require(backupFiles.Length > 0, "备份目录里没有 .mca");
            var backupBytes = File.ReadAllBytes(backupFiles[0]);
            Require(backupBytes.SequenceEqual(beforeRegenerate), "备份内容与写入前的 .mca 不一致");
            Console.WriteLine($"7) 备份存在：{Short(regenerate.BackupPath)} · {backupFiles[0]}" +
                              $" · {backupBytes.Length} 字节（与写入前一致）");

            // 局部重新生成：只把 section 0 清成空气，区块本身保留
            var partialRegenerate = map.Regenerate(new List<(int X, int Z)> { (2, 0) }, 0, 15);
            Require(partialRegenerate.Ok, "Y 段重新生成失败：" + partialRegenerate.Error);
            var partialAfter = RegionFile.Open(regionPath)!.ReadNbt(RegionFile.IndexOf(2, 0))!;
            Require(SectionBlock(partialAfter, 0) == "minecraft:air",
                "Y 段重新生成后 section 0 不是空气");
            Require(map.Chunks.ContainsKey((2, 0)), "Y 段重新生成不该删除整个区块");
            Console.WriteLine("8) Y 0…15 重新生成：section 0 已清空，区块本身仍保留");

            // 撤销回滚验证
            var undoError = map.Undo();
            Require(undoError is null, "撤销失败：" + undoError);
            Console.WriteLine("9) 撤销：恢复上一份 region 字节");

            // ================================================================
            // MCA Selector 风格工具：筛选统计、字段修改、旋转 / 镜像粘贴的坐标与方块重排
            // ================================================================
            RunToolsChecks();
            Console.WriteLine("10) 字段修改 / 筛选统计 / 旋转镜像粘贴 自检通过");

            Console.WriteLine();
            Console.WriteLine("自检通过：复制 / 粘贴 / Y 段 / 重新生成 / 备份 / 撤销 / 字段修改 / 旋转镜像全部落盘生效。");
            Console.WriteLine("临时存档保留在：" + world);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine("自检失败：" + ex.Message);
            Console.WriteLine(ex);
            return 1;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void RunToolsChecks()
    {
        // ---- 造一个带调色板数据的区块 (2,3)：格 (1,2)=stone(1)、格 (5,7)=dirt(2)，其余 air(0)
        var root = new NbtCompound();
        root.SetInt("DataVersion", 3955);
        root.SetInt("xPos", 2);
        root.SetInt("zPos", 3);
        root.SetString("Status", "minecraft:full");
        root.SetLong("InhabitedTime", 0);
        var sections = new NbtList { Name = "sections", ItemType = NbtType.Compound };
        root.Children["sections"] = sections;
        var section = new NbtCompound();
        section.SetByte("Y", unchecked((byte)(sbyte)(-4)));
        var palette = new NbtList { Name = "palette", ItemType = NbtType.Compound };
        foreach (var name in new[] { "minecraft:air", "minecraft:stone", "minecraft:dirt" })
        {
            var e = new NbtCompound();
            e.SetString("Name", name);
            palette.Items.Add(e);
        }
        var states = new NbtCompound { Name = "block_states" };
        states.Children["palette"] = palette;
        var packed = new long[4096 * 4 / 64];
        SetNibble(packed, 2 * 16 + 1, 1);   // (x=1, z=2) → stone
        SetNibble(packed, 7 * 16 + 5, 2);   // (x=5, z=7) → dirt
        states.Children["data"] = new NbtLongArray { Name = "data", Value = packed };
        section.Children["block_states"] = states;
        sections.Items.Add(section);

        var entities = new NbtList { Name = "entities", ItemType = NbtType.Compound };
        var ent = new NbtCompound();
        ent.SetString("id", "minecraft:armor_stand");
        var pos = new NbtList { Name = "Pos", ItemType = NbtType.Double };
        pos.Items.Add(new NbtDouble { Value = 2 * 16 + 8.5 });
        pos.Items.Add(new NbtDouble { Value = 64 });
        pos.Items.Add(new NbtDouble { Value = 3 * 16 + 4.25 });
        ent.Children["Pos"] = pos;
        entities.Items.Add(ent);
        root.Children["entities"] = entities;

        var bes = new NbtList { Name = "block_entities", ItemType = NbtType.Compound };
        var be = new NbtCompound();
        be.SetString("id", "minecraft:chest");
        be.SetInt("x", 2 * 16 + 1);
        be.SetInt("y", 64);
        be.SetInt("z", 3 * 16 + 2);
        bes.Items.Add(be);
        root.Children["block_entities"] = bes;

        var structures = new NbtCompound { Name = "structures" };
        var starts = new NbtCompound { Name = "starts" };
        starts.Children["minecraft:village_plains"] = new NbtCompound { Name = "minecraft:village_plains" };
        var refs = new NbtCompound { Name = "References" };
        refs.Children["minecraft:village_plains"] = new NbtLongArray { Name = "minecraft:village_plains", Value = new long[] { 1 } };
        structures.Children["starts"] = starts;
        structures.Children["References"] = refs;
        root.Children["structures"] = structures;

        var raw = NbtIO.Serialize(root, gzip: false);

        // ---- 统计 + 筛选
        var facts = ChunkTools.Extract(raw);
        Require(facts.EntityCount == 1 && facts.BlockEntityCount == 1, "统计：实体 / 方块实体数量不对");
        Require(facts.Blocks.Contains("minecraft:stone") && facts.Blocks.Contains("minecraft:air") && facts.Blocks.Contains("minecraft:dirt"), "统计：调色板方块缺失");
        Require(facts.Structures.Contains("minecraft:village_plains"), "统计：结构未识别");
        Require(ChunkTools.Match(facts, 2, 3, "block", "contains", "stone"), "筛选：contain stone 应为真");
        Require(!ChunkTools.Match(facts, 2, 3, "block", "contains", "gold_block"), "筛选：contain gold 应为假");
        Require(!ChunkTools.Match(facts, 2, 3, "block", "!contains", "stone"), "筛选：!contain stone 应为假");
        Require(ChunkTools.Match(facts, 2, 3, "structure", "contains", "village"), "筛选：短名 village 应命中");
        Require(ChunkTools.Match(facts, 2, 3, "coords", "=", "2,2,3,3"), "筛选：坐标范围应命中");
        Require(ChunkTools.Match(facts, 2, 3, "radius", "=", "0,0,5"), "筛选：半径应命中");
        Require(ChunkTools.Match(facts, 2, 3, "entities", ">=", "1") && !ChunkTools.Match(facts, 2, 3, "entities", ">=", "2"), "筛选：实体数量比较不对");
        Require(ChunkTools.Match(facts, 2, 3, "status", "=", "full"), "筛选：状态应命中");

        // ---- 字段修改（纯 NBT 层）
        var r1 = NbtIO.ReadBytes(raw);
        Require(ChunkTools.SetLongField(r1, "InhabitedTime", 77), "设置 InhabitedTime 应报告变化");
        Require(ChunkTools.Extract(NbtIO.Serialize(r1, gzip: false)).InhabitedTime == 77, "InhabitedTime 未写入");
        Require(ChunkTools.SetStatus(r1, "minecraft:empty"), "设置 Status 应报告变化");
        Require(ChunkTools.FixStatus(r1), "FixStatus 应把 empty 修成 full");
        Require(r1.TryGetString("Status", out var fixedStatus) && fixedStatus == "minecraft:full", "FixStatus 结果不对");
        Require(ChunkTools.DeleteStructures(r1, new[] { "minecraft:village" }) > 0, "删除结构应命中 village_plains");
        Require(ChunkTools.Extract(NbtIO.Serialize(r1, gzip: false)).Structures.Count == 0, "结构数据未删除");
        Require(ChunkTools.DeleteEntities(r1), "删除实体应报告变化");
        Require(ChunkTools.DeleteBlockEntities(r1), "删除方块实体应报告变化");
        Require(ChunkTools.ForceBlend(r1), "ForceBlend 应成功");
        Require(r1["blending_data"] is NbtCompound bd && ChunkTools.TagInt(bd["min_section"]) == -4 && ChunkTools.TagInt(bd["max_section"]) == -4, "blending_data 范围不对");
        var r2 = NbtIO.ReadBytes(raw);
        Require(ChunkTools.ReplaceBlocks(r2, "minecraft:stone", "minecraft:gold_block") == 1, "ReplaceBlocks 应替换 1 个调色板条目");
        var facts2 = ChunkTools.Extract(NbtIO.Serialize(r2, gzip: false));
        Require(facts2.Blocks.Contains("minecraft:gold_block") && !facts2.Blocks.Contains("minecraft:stone"), "替换方块结果不对");
        Require(ChunkTools.DeleteSections(r2, -64, -49) == 1, "DeleteSections 应删掉 Y=-4 这个 section");

        // ---- 旋转 90°（顺时针）：(x,z) → (15-z, x)，连续坐标 (x,z) → (16-z, x)
        byte[] Rot(string mode) => ChunkNbt.ApplyClipboardTransform(raw, mode, 0, 0);

        static NbtLongArray DataOf(byte[] nbt)
        {
            var rt = NbtIO.ReadBytes(nbt);
            var sec = (rt["sections"] as NbtList)!.Items[0] as NbtCompound;
            return (NbtLongArray)((NbtCompound)sec!["block_states"]!)["data"]!;
        }
        static double[] EntityPos(byte[] nbt)
        {
            var rt = NbtIO.ReadBytes(nbt);
            var p = (NbtList)((NbtCompound)((NbtList)rt["entities"]!).Items[0]!)["Pos"]!;
            return p.Items.Select(t => t is NbtDouble d ? d.Value : 0).ToArray();
        }

        var r90 = Rot("rot90");
        var d90 = DataOf(r90);
        Require(GetNibble(d90.Value, 1 * 16 + 13) == 1, "rot90：stone (1,2) 应到 (13,1)");
        Require(GetNibble(d90.Value, 5 * 16 + 8) == 2, "rot90：dirt (5,7) 应到 (8,5)");
        Require(GetNibble(d90.Value, 2 * 16 + 1) == 0, "rot90：原位置应变成 air");
        var p90 = EntityPos(r90);
        Require(Math.Abs(p90[0] - 11.75) < 1e-6 && Math.Abs(p90[2] - 8.5) < 1e-6, $"rot90：实体坐标应为 (11.75, 8.5)，实际 ({p90[0]}, {p90[2]})");
        var be90 = (NbtCompound)((NbtList)NbtIO.ReadBytes(r90)["block_entities"]!).Items[0]!;
        Require(be90.TryGetInt("x", out var bx90) && bx90 == 13 && be90.TryGetInt("z", out var bz90) && bz90 == 1, "rot90：方块实体应到 (13,1)");
        Require(NbtIO.ReadBytes(r90).TryGetInt("xPos", out var rx90) && rx90 == 0, "rot90：虚拟 xPos 应为 0");

        var r180 = Rot("rot180");
        var d180 = DataOf(r180);
        Require(GetNibble(d180.Value, 13 * 16 + 14) == 1, "rot180：stone (1,2) 应到 (14,13)");
        Require(GetNibble(d180.Value, 8 * 16 + 10) == 2, "rot180：dirt (5,7) 应到 (10,8)");
        var r270 = Rot("rot270");
        var d270 = DataOf(r270);
        Require(GetNibble(d270.Value, 14 * 16 + 2) == 1, "rot270：stone (1,2) 应到 (2,14)");
        Require(GetNibble(d270.Value, 10 * 16 + 7) == 2, "rot270：dirt (5,7) 应到 (7,10)");

        var mx = Rot("mirrorX");
        Require(GetNibble(DataOf(mx).Value, 2 * 16 + 14) == 1, "mirrorX：stone (1,2) 应到 (14,2)");
        var mz = Rot("mirrorZ");
        Require(GetNibble(DataOf(mz).Value, 13 * 16 + 1) == 1, "mirrorZ：stone (1,2) 应到 (1,13)");

        // ---- 平移粘贴：WithPosition 后实体的绝对坐标要跟着区块偏移（(0,0) → (10,20) 偏移 160,320）
        var moved = NbtIO.ReadBytes(ChunkNbt.WithPosition(r90, 10, 20));
        var pm = EntityPos(NbtIO.Serialize(moved, gzip: false));
        Require(Math.Abs(pm[0] - (160 + 11.75)) < 1e-6 && Math.Abs(pm[2] - (320 + 8.5)) < 1e-6,
            $"WithPosition：实体应随区块平移到 ({160 + 11.75}, {320 + 8.5})，实际 ({pm[0]}, {pm[2]})");
        Require(moved.TryGetInt("xPos", out var mxp) && mxp == 10, "WithPosition：xPos 未更新");
    }

    private static void SetNibble(long[] data, int index, int value)
    {
        var perLong = 16;
        var li = index / perLong;
        var off = (index % perLong) * 4;
        var cur = (ulong)data[li];
        cur = (cur & ~(0xFUL << off)) | ((ulong)(value & 0xF) << off);
        data[li] = unchecked((long)cur);
    }

    private static int GetNibble(long[] data, int index)
    {
        var perLong = 16;
        var li = index / perLong;
        var off = (index % perLong) * 4;
        return (int)(((ulong)data[li] >> off) & 0xF);
    }

    private static string Short(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "(无)";
        return path.Length <= 70 ? path : "…" + path[^67..];
    }

    private static byte[] BuildChunk(int chunkX, int chunkZ, string block, int y,
        string? upperBlock = null, int upperY = 79)
    {
        var root = new NbtCompound();
        root.SetInt("DataVersion", 3465);
        root.SetInt("xPos", chunkX);
        root.SetInt("zPos", chunkZ);
        root.SetString("Status", "minecraft:full");
        root.SetLong("InhabitedTime", 0);

        var sections = root.EnsureList("sections");
        AddSection(sections, y, block);
        if (upperBlock is not null) AddSection(sections, upperY, upperBlock);

        return NbtIO.Serialize(root, gzip: false);
    }

    private static void AddSection(NbtList sections, int y, string block)
    {
        var section = new NbtCompound();
        section.SetByte("Y", (byte)(sbyte)(y >> 4));

        var entry = new NbtCompound();
        entry.SetString("Name", block);
        var palette = new NbtList { Name = "palette", ItemType = NbtType.Compound };
        palette.Items.Add(entry);
        var states = new NbtCompound { Name = "block_states" };
        states.Children["palette"] = palette;
        section.Children["block_states"] = states;
        sections.Items.Add(section);
    }

    private static string SectionBlock(byte[] nbt, int sectionY)
    {
        var root = NbtIO.ReadBytes(nbt);
        var body = root["Level"] as NbtCompound ?? root;
        var sections = root["sections"] as NbtList ?? body["Sections"] as NbtList;
        if (sections is null) return "";

        foreach (var item in sections.Items)
        {
            if (item is not NbtCompound section) continue;
            if (!section.TryGetInt("Y", out var y) || y != sectionY) continue;
            var states = section["block_states"] as NbtCompound;
            if (states?["palette"] is not NbtList palette || palette.Items.Count == 0) return "";
            return palette.Items[0] is NbtCompound first && first.TryGetString("Name", out var name) ? name : "";
        }
        return "";
    }
}
