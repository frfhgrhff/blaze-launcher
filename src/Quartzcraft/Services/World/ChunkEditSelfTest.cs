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

            Console.WriteLine();
            Console.WriteLine("自检通过：复制 / 粘贴 / Y 段 / 重新生成 / 备份 / 撤销全部落盘生效。");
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
