using System;
using System.Collections.Generic;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// 区块 NBT 的 Y 段裁剪与合并。
///
/// 方块数据按 16 格一个 section 存放，所以这里的 Y 范围统一按 section 对齐：
/// 用户填 -64..319 时是整块区块；填 -16..15 时只动这一个 section 段。
/// 复制 / 剪切时把范围外的 section 从 NBT 里摘掉，粘贴时再和目区块的 section 合并，
/// 这样「只改 Y 段」这件事在数据层是真的生效，不是界面上做个样子。
/// </summary>
public static partial class ChunkNbt
{
    /// <summary>1.18+ 主世界的默认高度范围；超出这个范围就认为用户选的是「整列」。</summary>
    public const int WorldMinY = -64;
    public const int WorldMaxY = 319;

    public static bool CoversFullHeight(int yMin, int yMax) =>
        Math.Min(yMin, yMax) <= WorldMinY && Math.Max(yMin, yMax) >= WorldMaxY;

    /// <summary>把任意 Y 范围扩到 section 边界（向下取整 / 向上取整）。</summary>
    public static (int Min, int Max) Align(int yMin, int yMax)
    {
        if (yMin > yMax) (yMin, yMax) = (yMax, yMin);
        return (FloorDiv(yMin, 16) * 16, FloorDiv(yMax, 16) * 16 + 15);
    }

    /// <summary>负数也能正确向下取整（C# 的 / 对负数是向零截断）。</summary>
    public static int FloorDiv(int value, int unit)
    {
        if (value >= 0) return value / unit;
        return -((-value + unit - 1) / unit);
    }

    /// <summary>复制用：只保留指定 Y 段里的 section / 实体。</summary>
    public static byte[] Slice(byte[] nbt, int yMin, int yMax)
    {
        var root = NbtIO.ReadBytes(nbt);
        var body = Body(root);
        var (min, max) = Align(yMin, yMax);
        var sections = Sections(root);
        if (sections is not null)
        {
            var first = min / 16;
            var last = max / 16;
            for (var i = sections.Items.Count - 1; i >= 0; i--)
            {
                if (sections.Items[i] is NbtCompound section && SectionY(section) is { } sy &&
                    sy >= first && sy <= last)
                    continue;
                sections.Items.RemoveAt(i);
            }
        }

        RemoveEntitiesInRange(root, body, min, max);
        return NbtIO.Serialize(root, gzip: false);
    }

    /// <summary>重新生成（Y 段不是整列时）：把范围内的方块 section 清成空气。</summary>
    public static byte[] ClearSections(byte[] nbt, int yMin, int yMax)
    {
        var root = NbtIO.ReadBytes(nbt);
        var body = Body(root);
        var (min, max) = Align(yMin, yMax);
        var sections = Sections(root);
        if (sections is not null)
        {
            var first = min / 16;
            var last = max / 16;
            foreach (var item in sections.Items)
            {
                if (item is not NbtCompound section) continue;
                if (SectionY(section) is not { } sy || sy < first || sy > last) continue;

                // 保留 section 本身（游戏看到的是合法的空气段），只把方块调色板重置成空气。
                var air = new NbtCompound();
                air.SetString("Name", "minecraft:air");
                var palette = new NbtList { Name = "palette", ItemType = NbtType.Compound };
                palette.Items.Add(air);
                var states = new NbtCompound { Name = "block_states" };
                states.Children["palette"] = palette;
                section.Children["block_states"] = states;
                section.Children.Remove("BlockStates");
                section.Children.Remove("Palette");
            }
        }

        RemoveEntitiesInRange(root, body, min, max);

        // 高度图按整列缓存，动了方块必须丢掉，让游戏和地图重新算。
        root.Children.Remove("Heightmaps");
        body.Children.Remove("Heightmaps");
        return NbtIO.Serialize(root, gzip: false);
    }

    /// <summary>
    /// 粘贴用：把源区块在 Y 段内的 section 合并进目区块；
    /// 目区块不存在时直接以源区块为骨架（源区块在复制时已经按 Y 段裁过）。
    /// </summary>
    public static byte[] Merge(byte[]? destinationNbt, byte[] sourceNbt, int yMin, int yMax,
        int chunkX, int chunkZ)
    {
        var (min, max) = Align(yMin, yMax);
        var source = NbtIO.ReadBytes(sourceNbt);
        var sourceBody = Body(source);

        // 粘贴到别的坐标时，源区块的实体 / 方块实体坐标要跟着平移（原先只改 xPos/zPos，
        // 实体还留在原世界的坐标上，粘贴远处区块后它们会消失 / 跑回原处）。
        var (srcX, srcZ) = ChunkPosOf(source, sourceBody);
        var deltaX = (chunkX - srcX) * 16.0;
        var deltaZ = (chunkZ - srcZ) * 16.0;
        if (deltaX != 0 || deltaZ != 0) ShiftAbsolute(source, sourceBody, deltaX, deltaZ);

        var root = destinationNbt is null ? source.Clone() : NbtIO.ReadBytes(destinationNbt);
        var body = Body(root);

        if (destinationNbt is not null)
        {
            var destSections = Sections(root) ?? EnsureSections(root, body);
            var first = min / 16;
            var last = max / 16;
            for (var i = destSections.Items.Count - 1; i >= 0; i--)
            {
                if (destSections.Items[i] is NbtCompound section && SectionY(section) is { } sy &&
                    sy >= first && sy <= last)
                    destSections.Items.RemoveAt(i);
            }

            var sourceSections = Sections(source);
            if (sourceSections is not null)
            {
                foreach (var item in sourceSections.Items)
                {
                    if (item is not NbtCompound section) continue;
                    if (SectionY(section) is not { } sy || sy < first || sy > last) continue;
                    destSections.Items.Add(NbtIO.CloneTag(section));
                }
            }

            RemoveEntitiesInRange(root, body, min, max);
            AppendEntitiesInRange(root, body, source, sourceBody, min, max);
        }
        // 局部合并后高度图只覆盖原有地表，和新 section 对不上；丢掉让游戏重新计算。
        if (!CoversFullHeight(min, max))
        {
            root.Children.Remove("Heightmaps");
            body.Children.Remove("Heightmaps");
        }

        SetPosition(root, body, chunkX, chunkZ);
        return NbtIO.Serialize(root, gzip: false);
    }

    /// <summary>整列粘贴：直接拿源区块覆盖目标位置，只改 xPos / zPos。</summary>
    public static byte[] WithPosition(byte[] nbt, int chunkX, int chunkZ)
    {
        var root = NbtIO.ReadBytes(nbt);
        var body = Body(root);
        var (oldX, oldZ) = ChunkPosOf(root, body);
        ShiftAbsolute(root, body, (chunkX - oldX) * 16.0, (chunkZ - oldZ) * 16.0);
        SetPosition(root, body, chunkX, chunkZ);
        return NbtIO.Serialize(root, gzip: false);
    }

    // ------------------------------------------------------------------ NBT 结构辅助

    private static NbtCompound Body(NbtCompound root) => root["Level"] as NbtCompound ?? root;

    private static NbtList? Sections(NbtCompound root)
    {
        var body = Body(root);
        return (root["sections"] as NbtList) ?? (body["Sections"] as NbtList);
    }

    private static NbtList EnsureSections(NbtCompound root, NbtCompound body)
    {
        var list = new NbtList
        {
            Name = root["Level"] is NbtCompound ? "Sections" : "sections",
            ItemType = NbtType.Compound,
        };
        body.Children[list.Name] = list;
        return list;
    }

    private static int? SectionY(NbtCompound section) => TagInt(section["Y"]);

    private static int? TagInt(NbtTag? tag) => tag switch
    {
        NbtByte b => b.Value,
        NbtShort s => s.Value,
        NbtInt i => i.Value,
        NbtLong l => (int)l.Value,
        _ => null,
    };

    private static void SetPosition(NbtCompound root, NbtCompound body, int chunkX, int chunkZ)
    {
        void Apply(NbtCompound compound)
        {
            compound.SetInt("xPos", chunkX);
            compound.SetInt("zPos", chunkZ);
        }

        Apply(root);
        if (!ReferenceEquals(root, body)) Apply(body);
    }

    /// <summary>把指定 Y 段内的 block_entities / entities 从 compound 里移除。</summary>
    private static void RemoveEntitiesInRange(NbtCompound root, NbtCompound body, int min, int max)
    {
        RemoveYList(root, "block_entities", min, max);
        if (!ReferenceEquals(root, body)) RemoveYList(body, "block_entities", min, max);
        FilterPosList(root["entities"] as NbtList, min, max, remove: true);
        if (!ReferenceEquals(root, body)) FilterPosList(body["entities"] as NbtList, min, max, remove: true);
    }

    /// <summary>把源 compound 在 Y 段内的实体追加到目标 compound。</summary>
    private static void AppendEntitiesInRange(NbtCompound root, NbtCompound body,
        NbtCompound source, NbtCompound sourceBody, int min, int max)
    {
        AppendYList(root, body, source, sourceBody, "block_entities", min, max);
        AppendPosList(root, body, source, sourceBody, min, max);
    }

    private static void RemoveYList(NbtCompound compound, string key, int min, int max)
    {
        if (compound[key] is not NbtList list) return;
        for (var i = list.Items.Count - 1; i >= 0; i--)
        {
            var y = TagInt((list.Items[i] as NbtCompound)?["y"]);
            if (y is { } value && (value < min || value > max)) list.Items.RemoveAt(i);
        }
    }

    private static void AppendYList(NbtCompound root, NbtCompound body,
        NbtCompound source, NbtCompound sourceBody, string key, int min, int max)
    {
        var sourceList = (source[key] as NbtList) ?? (ReferenceEquals(source, sourceBody) ? null : sourceBody[key] as NbtList);
        if (sourceList is null) return;

        var target = root[key] as NbtList ?? body[key] as NbtList;
        if (target is null)
        {
            target = new NbtList { Name = key, ItemType = NbtType.Compound };
            body.Children[key] = target;
        }

        foreach (var item in sourceList.Items)
        {
            if (item is not NbtCompound compound) continue;
            var y = TagInt(compound["y"]);
            if (y is { } value && (value < min || value > max)) continue;
            target.Items.Add(NbtIO.CloneTag(compound));
        }
    }

    private static void AppendPosList(NbtCompound root, NbtCompound body,
        NbtCompound source, NbtCompound sourceBody, int min, int max)
    {
        var sourceList = (source["entities"] as NbtList) ??
                         (ReferenceEquals(source, sourceBody) ? null : sourceBody["entities"] as NbtList);
        if (sourceList is null) return;

        var target = root["entities"] as NbtList ?? body["entities"] as NbtList;
        if (target is null)
        {
            target = new NbtList { Name = "entities", ItemType = NbtType.Compound };
            body.Children["entities"] = target;
        }

        foreach (var item in sourceList.Items)
        {
            if (item is not NbtCompound compound) continue;
            var y = PosY(compound);
            if (y is { } value && (value < min || value > max)) continue;
            target.Items.Add(NbtIO.CloneTag(compound));
        }
    }

    private static void FilterPosList(NbtList? list, int min, int max, bool remove)
    {
        if (list is null || !remove) return;
        for (var i = list.Items.Count - 1; i >= 0; i--)
        {
            var y = PosY(list.Items[i] as NbtCompound);
            if (y is { } value && (value < min || value > max)) list.Items.RemoveAt(i);
        }
    }

    private static int? PosY(NbtCompound? compound)
    {
        if (compound?["Pos"] is not NbtList pos || pos.Items.Count < 2) return null;
        return pos.Items[1] switch
        {
            NbtDouble d => (int)Math.Floor(d.Value),
            NbtFloat f => (int)Math.Floor(f.Value),
            _ => null,
        };
    }
}
