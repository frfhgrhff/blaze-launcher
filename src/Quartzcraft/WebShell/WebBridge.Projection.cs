using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.Projection;

namespace Quartzcraft.WebShell;

/// <summary>投影（.litematic / .schem / .nbt / .schematic）3D 预览用到的桥接动作。</summary>
public sealed partial class WebBridge
{
    private async Task<object?> ProjectionPickAsync()
    {
        try
        {
            var path = await FilePicker.PickFileAsync(_window, "选择投影文件", "投影文件", "litematic", "schem", "schematic", "nbt");
            if (string.IsNullOrWhiteSpace(path)) return new { ok = false, cancelled = true };
            return await Task.Run(() => LoadProjectionPayload(path));
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private async Task<object?> ProjectionLoadAsync(JsonElement p)
    {
        var path = Bool(p, "demo")
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "demo", "house.schem")
            : Str(p, "path");
        if (string.IsNullOrWhiteSpace(path)) return new { ok = false, error = "没有文件路径" };
        if (!File.Exists(path)) return new { ok = false, error = "找不到文件：" + path };
        return await Task.Run(() => LoadProjectionPayload(path));
    }

    /// <summary>前端把拖入窗口的文件读成 base64（拿不到完整路径时的兜底）：落到缓存目录后按普通投影加载。</summary>
    private async Task<object?> ProjectionLoadBytesAsync(JsonElement p)
    {
        try
        {
            var name = Path.GetFileName(Str(p, "name", "dropped.litematic"));
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext is not (".litematic" or ".schem" or ".schematic" or ".nbt"))
                return new { ok = false, error = "只支持投影 / 原理图文件（.litematic / .schem / .schematic / .nbt）" };
            if (string.IsNullOrEmpty(ext)) ext = ".litematic";
            var b64 = Str(p, "base64");
            if (b64.Length == 0) return new { ok = false, error = "拖入的文件是空的" };
            if (b64.Length > 260 * 1024 * 1024) return new { ok = false, error = "文件太大（超过 200 MB），请改用「打开文件」从本地路径加载" };
            byte[] bytes;
            try { bytes = Convert.FromBase64String(b64); }
            catch { return new { ok = false, error = "文件内容读取失败（base64 无效）" }; }
            var dir = Path.Combine(Paths.CacheDir, "projections");
            Directory.CreateDirectory(dir);
            var safe = new string(name.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' or ' ' ? ch : '_').ToArray());
            if (safe.Length > 60) safe = safe[^60..];
            var target = Path.Combine(dir, Guid.NewGuid().ToString("N")[..8] + "-" + (safe.Length > 0 ? safe : "dropped" + ext));
            File.WriteAllBytes(target, bytes);
            return await Task.Run(() => LoadProjectionPayload(target));
        }
        catch (Exception ex)
        {
            Log.Warn("WebBridge", "加载拖入的投影文件失败：" + ex.Message);
            return new { ok = false, error = ex.Message };
        }
    }
    private static object LoadProjectionPayload(string path)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 优先走 Rust 原生核心（native/breeze-core 的 projection 模块，Litematica / Sponge / 结构方块 / MCEdit）；
        // 原生不可用或解析失败时回退到下面的 C# ProjectionLoader（错误文案与行为保持不变）。
        if (BreezeCore.TryProjectionLoad(path) is { } native) return BuildNativeProjectionPayload(native, path, sw);
        var proj = ProjectionLoader.Load(path);
        var blocks = proj.Blocks ?? Array.Empty<ushort>();
        var palette = proj.Palette ?? Array.Empty<string>();
        var colors = new int[palette.Length];
        for (var i = 0; i < palette.Length; i++)
            colors[i] = unchecked((int)BlockTextures.FallbackColor(palette[i] ?? ""));

        string blocksGz;
        using (var ms = new MemoryStream())
        {
            using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                var raw = new byte[blocks.Length * 2];
                Buffer.BlockCopy(blocks, 0, raw, 0, raw.Length);
                z.Write(raw, 0, raw.Length);
            }
            blocksGz = Convert.ToBase64String(ms.ToArray());
        }

        var top = proj.Counts.OrderByDescending(kv => kv.Value).Take(14).Select(kv => new
        {
            name = kv.Key,
            count = kv.Value,
            color = unchecked((int)BlockTextures.FallbackColor(kv.Key)),
        }).ToArray();

        Log.Info("WebBridge", $"投影已加载：{proj.Name} {proj.SizeX}×{proj.SizeY}×{proj.SizeZ} 非空气 {proj.NonAirCount}（{sw.ElapsedMilliseconds}ms）");
        return new
        {
            ok = true,
            name = proj.Name,
            author = proj.Author ?? "",
            format = proj.Format.ToString(),
            formatName = ProjectionFormatVersion.FormatName(proj.Format),
            sizeX = proj.SizeX,
            sizeY = proj.SizeY,
            sizeZ = proj.SizeZ,
            nonAir = proj.NonAirCount,
            totalBlocks = (long)proj.SizeX * proj.SizeY * proj.SizeZ,
            palette,
            colors,
            blocks = blocksGz,
            counts = top,
            entities = Array.Empty<object>(),
            entityCount = 0,
            path,
        };
    }

    /// <summary>把 Rust 投影解析结果（projection_load_json）拼成前端要的 payload；颜色与格式名仍在 C# 侧补齐，字段与 C# 路径一致。</summary>
    private static object BuildNativeProjectionPayload(JsonElement nv, string path, System.Diagnostics.Stopwatch sw)
    {
        string S(string k) => nv.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int I(string k) => nv.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        long L(string k) => nv.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

        var palette = new List<string>();
        if (nv.TryGetProperty("palette", out var pal) && pal.ValueKind == JsonValueKind.Array)
            foreach (var it in pal.EnumerateArray()) palette.Add(it.GetString() ?? "");
        var colors = new int[palette.Count];
        for (var i = 0; i < palette.Count; i++) colors[i] = unchecked((int)BlockTextures.FallbackColor(palette[i]));

        var top = new List<object>();
        if (nv.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Array)
        {
            foreach (var kv in counts.EnumerateArray())
            {
                if (top.Count >= 14) break;
                var name = kv.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var cnt = kv.TryGetProperty("count", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetInt32() : 0;
                top.Add(new { name, count = cnt, color = unchecked((int)BlockTextures.FallbackColor(name)) });
            }
        }

        // 实体（只保留 id 与投影内坐标；前端用标记盒绘制，不画真实模型）
        var entities = new List<object>();
        if (nv.TryGetProperty("entities", out var ents) && ents.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in ents.EnumerateArray())
            {
                double D(string k) => e.TryGetProperty(k, out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                var id = e.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                if (id.Length == 0) continue;
                entities.Add(new { id, x = D("x"), y = D("y"), z = D("z") });
            }
        }

        var format = S("format");
        var formatName = Enum.TryParse<ProjectionFormat>(format, out var fmt) ? ProjectionFormatVersion.FormatName(fmt) : "未知";
        Log.Info("WebBridge", $"投影已加载（Rust 核心）：{S("name")} {I("sizeX")}×{I("sizeY")}×{I("sizeZ")} 非空气 {L("nonAir")} 实体 {entities.Count}（{sw.ElapsedMilliseconds}ms）");
        return new
        {
            ok = true,
            name = S("name"),
            author = S("author"),
            format,
            formatName,
            sizeX = I("sizeX"),
            sizeY = I("sizeY"),
            sizeZ = I("sizeZ"),
            nonAir = L("nonAir"),
            totalBlocks = L("totalBlocks"),
            palette = palette.ToArray(),
            colors,
            blocks = S("blocksGz"),
            counts = top.ToArray(),
            entities = entities.ToArray(),
            entityCount = entities.Count,
            path,
            engine = "rust",
        };
    }

    private object ProjectionFiles(JsonElement p)
    {
        try
        {
            var list = new List<object>();
            var instanceName = Str(p, "instance");
            McInstance? inst = null;
            try { inst = string.IsNullOrWhiteSpace(instanceName) ? null : _app.Instances.FindByName(instanceName); } catch { }
            var dirs = new List<string>();
            if (inst is not null)
            {
                try { if (!string.IsNullOrEmpty(inst.ContentRoot)) dirs.Add(Path.Combine(inst.ContentRoot, "schematics")); } catch { }
                try { if (!string.IsNullOrEmpty(inst.GameDir)) dirs.Add(Path.Combine(inst.GameDir, "schematics")); } catch { }
            }
            dirs.Add(Path.Combine(Paths.PortableGameDir, "schematics"));
            dirs = dirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var d in dirs)
            {
                foreach (var f in Directory.EnumerateFiles(d, "*.*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is not (".schem" or ".litematic" or ".schematic" or ".nbt")) continue;
                    var fi = new FileInfo(f);
                    list.Add(new { name = Path.GetFileNameWithoutExtension(f), file = Path.GetFileName(f), path = f, size = fi.Length, modified = fi.LastWriteTime, ext });
                }
            }
            return new
            {
                ok = true,
                files = list.OrderByDescending(x => ((dynamic)x).modified).Take(60).ToList(),
                dirs,
            };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message, files = Array.Empty<object>() }; }
    }

    /// <summary>投影 3D 预览的方块贴图：复用旧界面的 BlockTextures（客户端 jar 或官方资源镜像缓存）。</summary>
    private async Task<object?> ProjectionTexturesAsync(JsonElement p)
    {
        var names = new List<string>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("names", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var n in arr.EnumerateArray()) { var s = n.GetString(); if (!string.IsNullOrWhiteSpace(s)) names.Add(s); }
        var instName = Str(p, "instance");
        if (names.Count == 0) return new { ok = false, error = "没有方块列表" };
        return await Task.Run<object?>(() =>
        {
            try
            {
                McInstance? inst = null;
                try { if (!string.IsNullOrWhiteSpace(instName)) inst = _app.Instances.FindByName(instName); } catch { }
                string? jar = null;
                try { jar = BlockTextures.FindClientJar(_app.Settings.GameDirs, inst?.VersionId); } catch { }
                if (jar is null) { try { jar = BlockTextures.FindClientJar(Paths.DefaultGameDirs(), inst?.VersionId); } catch { } }
                var cacheDir = Path.Combine(Paths.DataDir, "textures", "block");
                if (jar is null)
                {
                    try { BlockTextures.PrefetchAsync(names, inst?.VersionId, cacheDir).GetAwaiter().GetResult(); }
                    catch (Exception ex) { Log.Warn("WebBridge", "拉取官方方块贴图失败：" + ex.Message); }
                }
                using var textures = BlockTextures.Open(jar, cacheDir);
                var list = new List<object>();
                foreach (var name in names)
                {
                    try
                    {
                        list.Add(new
                        {
                            name,
                            side = TexDataUrl(textures.Get(name, 0)),
                            top = TexDataUrl(textures.Get(name, 2)),
                            bottom = TexDataUrl(textures.Get(name, 3)),
                            tint = unchecked((int)BlockTextures.TintOf(name)),
                        });
                    }
                    catch (Exception ex) { Log.Warn("WebBridge", $"取贴图失败 {name}: {ex.Message}"); list.Add(new { name }); }
                }
                return new
                {
                    ok = true,
                    textures = list,
                    loaded = textures.LoadedCount,
                    missing = textures.MissingCount,
                    source = textures.SourceJar ?? "",
                };
            }
            catch (Exception ex) { return (object)new { ok = false, error = ex.Message }; }
        });
    }

    private static string? TexDataUrl(BlockTex? t)
    {
        if (t is null || t.W <= 0 || t.H <= 0 || t.Rgba.Length < t.W * t.H * 4) return null;
        var argb = new int[t.W * t.H];
        for (var i = 0; i < argb.Length; i++)
        {
            var o = i * 4;
            argb[i] = unchecked((int)(((uint)t.Rgba[o + 3] << 24) | ((uint)t.Rgba[o] << 16) | ((uint)t.Rgba[o + 1] << 8) | t.Rgba[o + 2]));
        }
        return "data:image/png;base64," + Convert.ToBase64String(PngWriter.Encode(argb, t.W, t.H));
    }
}
