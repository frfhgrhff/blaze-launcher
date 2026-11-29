using System;
using System.Collections.Generic;
using System.IO;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Projection;

/// <summary>
/// 把（可能被编辑过的）投影写回 Sponge 格式的 .schem 文件。
///
/// 默认写 v2（Litematica / WorldEdit / 结构方块都能读），
/// 需要「升级」到最新规范时写 v3（方块数据挪进 Blocks 复合标签）。
/// </summary>
public static class SchemWriter
{
    public const int LatestVersion = 3;

    public static void Write(Projection proj, string path, int version = 2)
    {
        // 调色板：名称 -> 下标。写文件时空气也要占一个号。
        var palette = new Dictionary<string, int>(StringComparer.Ordinal);
        var paletteNbt = new NbtCompound { Name = "Palette" };
        foreach (var name in proj.Palette)
        {
            if (!palette.ContainsKey(name)) palette[name] = palette.Count;
        }
        if (!palette.ContainsKey("minecraft:air")) palette["minecraft:air"] = palette.Count;
        foreach (var (name, idx) in palette)
            paletteNbt.Children[name] = new NbtInt { Name = name, Value = idx };

        // 方块数据：y → z → x，varint。
        // 注意 Blocks 里存的是「调色板下标 + 1」（0 = 空气），写文件要换回真实下标；
        // 空气写成调色板里 minecraft:air 的下标（通常也是 0，但不能假设）。
        var airIdx = palette["minecraft:air"];
        using var ms = new MemoryStream(proj.Blocks.Length * 2);
        for (var y = 0; y < proj.SizeY; y++)
            for (var z = 0; z < proj.SizeZ; z++)
                for (var x = 0; x < proj.SizeX; x++)
                {
                    var v = proj.Blocks[(y * proj.SizeZ + z) * proj.SizeX + x];
                    WriteVarint(ms, v == 0 ? airIdx : v - 1);
                }

        var root = new NbtCompound { Name = "Schematic" };
        root.SetInt("Version", Math.Clamp(version, 1, LatestVersion));
        root.SetInt("DataVersion", proj.DataVersion);
        var meta = new NbtCompound { Name = "Metadata" };
        meta.SetString("Name", proj.Name);
        if (!string.IsNullOrEmpty(proj.Author)) meta.SetString("Author", proj.Author);
        root.Children["Metadata"] = meta;
        root.Children["Width"] = new NbtShort { Name = "Width", Value = (short)proj.SizeX };
        root.Children["Height"] = new NbtShort { Name = "Height", Value = (short)proj.SizeY };
        root.Children["Length"] = new NbtShort { Name = "Length", Value = (short)proj.SizeZ };

        if (version >= 3)
        {
            // Sponge v3：数据版本 3，方块在 Blocks 复合标签里，Offset 变成了 int[3]
            var blocks = new NbtCompound { Name = "Blocks" };
            blocks.Children["Palette"] = paletteNbt;
            blocks.Children["Data"] = new NbtByteArray { Name = "Data", Value = ms.ToArray() };
            blocks.Children["BlockEntities"] = new NbtList { Name = "BlockEntities", ItemType = NbtType.Compound };
            root.Children["Blocks"] = blocks;
            root.Children["Offset"] = new NbtIntArray { Name = "Offset", Value = new[] { 0, 0, 0 } };
            root.Children["Entities"] = new NbtList { Name = "Entities", ItemType = NbtType.Compound };
        }
        else
        {
            root.SetInt("Offset", 0);
            root.SetInt("PaletteMax", palette.Count);
            root.Children["Palette"] = paletteNbt;
            root.Children["BlockData"] = new NbtByteArray { Name = "BlockData", Value = ms.ToArray() };
        }

        NbtIO.WriteFile(path, root, gzip: true);
    }

    private static void WriteVarint(MemoryStream s, int value)
    {
        var v = (uint)value;
        while ((v & ~0x7Fu) != 0)
        {
            s.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }
        s.WriteByte((byte)v);
    }
}
