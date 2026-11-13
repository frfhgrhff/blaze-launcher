using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 离线皮肤资源包生成。
///
/// 背景：离线账号没有皮肤。官方服务端不认识你，游戏里永远是默认 Steve。
/// 常见做法是装 CustomSkinLoader / SkinPort 这类模组，但要联网、要配皮肤站，还容易失效。
///
/// 更简单的办法：做一个资源包，把 assets/minecraft/textures/entity/player/ 下面
/// 所有默认玩家纹理（slim / wide 各 9 个）替换成同一张自定义皮肤。
/// 游戏加载资源包时会覆盖默认纹理，于是所有使用默认皮肤的玩家（含离线自己）都显示成你的皮肤。
///
/// 限制也说明白：
///   · 它替换的是「默认皮肤」；服务器下发的自定义皮肤不会被替换；
///   · 只对本机客户端渲染生效，别人看你仍是默认皮肤；
///   · 适合单机 / 局域网自娱，不适合「让别人看到我的皮肤」。
/// </summary>
public static class OfflineSkinPack
{
    /// <summary>默认玩家皮肤文件名（slim = Alex 模型，wide = Steve 模型）。</summary>
    private static readonly string[] DefaultSkins =
    {
        "alex", "ari", "efe", "kai", "makena", "noor", "steve", "sunny", "zuri",
    };

    public const string SuggestedName = "Quartzcraft 离线皮肤";

    /// <summary>
    /// 生成离线皮肤资源包，写入实例的 resourcepacks 目录，返回文件路径。
    /// </summary>
    public static async Task<string> CreateAsync(McInstance instance, string skinPngPath,
        string packName = SuggestedName, int packFormat = 75, CancellationToken ct = default)
    {
        if (!File.Exists(skinPngPath))
            throw new FileNotFoundException("找不到皮肤图片", skinPngPath);

        var skinBytes = await File.ReadAllBytesAsync(skinPngPath, ct);
        if (skinBytes.Length == 0)
            throw new InvalidDataException("皮肤图片是空文件");

        var size = ReadPngSize(skinBytes);
        if (size is null)
            throw new InvalidDataException("这不是有效的 PNG 图片。请选择 Minecraft 皮肤格式的 png（64×64 或 64×32）。");

        var dir = Path.Combine(instance.ContentRoot, "resourcepacks");
        Directory.CreateDirectory(dir);

        var safeName = Sanitize(packName);
        var path = Path.Combine(dir, safeName + ".zip");
        if (File.Exists(path)) File.Delete(path);

        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            ct.ThrowIfCancellationRequested();

            // pack.mcmeta：pack_format 决定游戏把它认成哪个版本的资源包。
            // 用 UnsafeRelaxedJsonEscaping，否则中文描述会被写成 \uXXXX，游戏里显示成乱码。
            var meta = JsonSerializer.Serialize(new
            {
                pack = new
                {
                    description = packName + "（Quartzcraft 离线皮肤）",
                    pack_format = packFormat,
                }
            }, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            WriteEntry(zip, "pack.mcmeta", System.Text.Encoding.UTF8.GetBytes(meta));

            // 替换 slim / wide 两套共 18 个默认纹理
            foreach (var model in new[] { "slim", "wide" })
            {
                foreach (var name in DefaultSkins)
                {
                    ct.ThrowIfCancellationRequested();
                    WriteEntry(zip, "assets/minecraft/textures/entity/player/" + model + "/" + name + ".png", skinBytes);
                }
            }

            // pack.png：资源包在列表里显示的图标
            WriteEntry(zip, "pack.png", skinBytes);
        }

        Log.Info("Skin", "已生成离线皮肤资源包：" + path + "（皮肤 " + size.Value.Width + "x" + size.Value.Height + "）");
        return path;
    }

    /// <summary>按游戏版本猜 pack_format。猜错通常只显示「不兼容」，替换仍会生效。</summary>
    public static int GuessPackFormat(string? mcVersion)
    {
        if (string.IsNullOrEmpty(mcVersion)) return 75;
        var core = mcVersion.Split('-')[0].Split('+')[0];
        if (!Version.TryParse(core, out var v)) return 75;
        if (v.Major > 1) return 75;
        var minor = v.Minor;
        var patch = v.Build;
        if (minor >= 21 && patch >= 4) return 75;
        if (minor >= 21) return 46;
        if (minor == 20 && patch >= 5) return 55;
        if (minor == 20 && patch >= 2) return 42;
        if (minor == 20) return 15;
        if (minor == 19) return 15;
        if (minor == 18) return 12;
        if (minor == 17) return 9;
        if (minor == 16) return 8;
        return 6;
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        var result = new string(chars).Trim();
        return result.Length == 0 ? "offline-skin" : result;
    }

    /// <summary>读 PNG 头拿宽高（不解码整张图）。</summary>
    public static (int Width, int Height)? ReadPngSize(byte[] bytes)
    {
        try
        {
            if (bytes.Length < 24) return null;
            if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47) return null;
            int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;
            return (w, h);
        }
        catch { return null; }
    }
}
