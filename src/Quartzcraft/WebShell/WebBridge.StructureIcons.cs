using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services.Projection;

namespace Quartzcraft.WebShell;

/// <summary>
/// 种子地图的结构图标：不再用手绘 SVG 线条，而是用客户端自带的官方方块贴图（岩石 / 木板 / 紫珀 / 幽匿等）
/// 组成的 16×16 像素图标——就像「把真实方块拼成小徽章」。返回每种结构类型一个 PNG dataURL。
/// </summary>
public sealed partial class WebBridge
{
    // 结构类型 → 最能代表它的官方方块（优先取顶面贴图）
    private static readonly Dictionary<int, string> StructureBlockIcon = new()
    {
        [1] = "minecraft:sandstone", [2] = "minecraft:mossy_cobblestone", [3] = "minecraft:oak_planks",
        [4] = "minecraft:snow_block", [5] = "minecraft:bricks", [6] = "minecraft:prismarine_bricks",
        [7] = "minecraft:oak_log", [8] = "minecraft:prismarine", [9] = "minecraft:dark_oak_planks",
        [10] = "minecraft:dark_oak_log", [11] = "minecraft:obsidian", [12] = "minecraft:obsidian",
        [13] = "minecraft:sculk", [14] = "minecraft:chest", [15] = "minecraft:oak_fence",
        [16] = "minecraft:sandstone", [17] = "minecraft:amethyst_block", [18] = "minecraft:nether_bricks",
        [19] = "minecraft:gilded_blackstone", [20] = "minecraft:purpur_block", [21] = "minecraft:bedrock",
        [22] = "minecraft:end_stone", [23] = "minecraft:terracotta", [24] = "minecraft:copper_block",
        [26] = "minecraft:stone_bricks",
    };

    private static readonly Dictionary<int, int> StructureFallbackColor = new()
    {
        [1] = 0xE6B060, [2] = 0x5CA858, [3] = 0x6E8460, [4] = 0x8FA3B8, [5] = 0xE0A33A, [6] = 0x6E96A0,
        [7] = 0x96785A, [8] = 0x3FA6AD, [9] = 0xB07A42, [10] = 0xC85A52, [11] = 0x8A6CC0, [12] = 0x8A6CC0,
        [13] = 0x6F62A8, [14] = 0xC9A23A, [15] = 0x8A7C64, [16] = 0xB8A878, [17] = 0x9A7AC8, [18] = 0xC05A4C,
        [19] = 0x8A5AA8, [20] = 0xB8A44A, [21] = 0xB088E0, [22] = 0x9A86D8, [23] = 0xB89070, [24] = 0xA67CC8, [26] = 0x4A9FE0,
    };

    private async Task<object?> SeedMapStructureIconsAsync(JsonElement p)
    {
        var instName = Str(p, "instance");
        return await Task.Run<object?>(() =>
        {
            try
            {
                McInstance? inst = null;
                try { if (!string.IsNullOrWhiteSpace(instName)) inst = _app.Instances.FindByName(instName); } catch { }
                var blocks = StructureBlockIcon.Values.Distinct().ToArray();
                string? jar = null;
                try { jar = BlockTextures.FindClientJar(_app.Settings.GameDirs, inst?.VersionId); } catch { }
                if (jar is null) { try { jar = BlockTextures.FindClientJar(Paths.DefaultGameDirs(), inst?.VersionId); } catch { } }
                var cacheDir = Path.Combine(Paths.DataDir, "textures", "block");
                if (jar is null)
                {
                    try { BlockTextures.PrefetchAsync(blocks, inst?.VersionId, cacheDir).GetAwaiter().GetResult(); } catch { }
                }
                var icons = new Dictionary<string, string>();
                using (var tex = BlockTextures.Open(jar, cacheDir))
                {
                    foreach (var (type, block) in StructureBlockIcon)
                    {
                        try
                        {
                            var t = tex.Get(block, 2) ?? tex.Get(block, 0);
                            if (t is not null)
                            {
                                // 有真实贴图：保留原 16×16 像素
                                var url = TexDataUrl(t);
                                if (!string.IsNullOrEmpty(url)) { icons[type.ToString()] = url; continue; }
                            }
                        }
                        catch { /* fall through to solid fallback */ }
                        var rgb = StructureFallbackColor.TryGetValue(type, out var c) ? c : 0x8A98A8;
                        // 16×16 纯色 + 中心亮块，保证即使客户端 jar 不在也能显示
                        var argb = new int[256];
                        for (var i = 0; i < 256; i++) argb[i] = unchecked((int)(0xFF000000u | (uint)rgb));
                        for (var i = 4; i < 12; i++) for (var j = 4; j < 12; j++) argb[i * 16 + j] = unchecked((int)(0xFF000000u | (uint)(((rgb & 0xFEFEFE) >> 1) + 0x808080)));
                        icons[type.ToString()] = "data:image/png;base64," + Convert.ToBase64String(PngWriter.Encode(argb, 16, 16));
                    }
                }
                return new { ok = true, icons, loaded = tex_loaded(icons), source = jar ?? "" };
            }
            catch (Exception ex)
            {
                return new { ok = false, error = ex.Message, icons = new Dictionary<string, string>() };
            }
        });
    }

    private static int tex_loaded(Dictionary<string, string> icons) => icons.Count;
}
