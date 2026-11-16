using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>纹理包 / 光影包读取（扫描 + 从 pack.mcmeta / shaders 目录判断信息）。</summary>
public sealed class TextureService
{
    public sealed class PackInfo
    {
        public string Path { get; set; } = "";
        public string FileName { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public int? PackFormat { get; set; }
        public long SizeBytes { get; set; }
        public string Kind { get; set; } = "resourcepack"; // resourcepack / shader
        public bool Enabled { get; set; }
        public string? ThumbnailPath { get; set; }
        public Bitmap? Thumbnail { get; set; }
        public List<string> Tags { get; set; } = new();

        /// <summary>包内声明的最低游戏版本（来自 pack.mcmeta 的 supported_formats，可能为空）。</summary>
        public string? DeclaredVersionRange { get; set; }

        /// <summary>文件的修改时间，用来判断「资源更新」时哪些包有新版本。</summary>
        public DateTime LastModified { get; set; }

        /// <summary>如果是 Modrinth 安装的资源，记下项目 id，便于一键检查更新。</summary>
        public string? ProjectId { get; set; }

        /// <summary>本地记录的已安装版本 id（Modrinth 的 version id）。</summary>
        public string? InstalledVersionId { get; set; }
    }

    public List<PackInfo> ScanPacks(McInstance instance, string subDir)
    {
        var dirs = new List<string> { Path.Combine(instance.Dir, subDir) };
        var global = Path.Combine(instance.GameDir, subDir);
        if (Directory.Exists(global) && !Path.GetFullPath(global).Equals(Path.GetFullPath(dirs[0]), StringComparison.OrdinalIgnoreCase))
            dirs.Add(global);

        var list = new List<PackInfo>();
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var info = new PackInfo { Path = entry, FileName = Path.GetFileName(entry) };
                if (Directory.Exists(entry))
                {
                    if (info.FileName.StartsWith(".") || File.Exists(Path.Combine(entry, ".qc-ignore"))) continue;
                    info.Name = info.FileName + "（文件夹）";
                    var mcmeta = Path.Combine(entry, "pack.mcmeta");
                    if (File.Exists(mcmeta)) ReadMcMeta(info, mcmeta);
                }
                else
                {
                    var ext = Path.GetExtension(entry).ToLowerInvariant();
                    if (ext is not (".zip" or ".jar")) continue;
                    info.Name = Path.GetFileNameWithoutExtension(entry);
                    info.SizeBytes = new FileInfo(entry).Length;
                    try
                    {
                        using var zip = System.IO.Compression.ZipFile.OpenRead(entry);
                        var meta = zip.GetEntry("pack.mcmeta");
                        if (meta is not null)
                        {
                            using var stream = meta.Open();
                            info.ThumbnailPath = null;
                            ReadMcMetaStream(info, stream);
                        }
                        else
                        {
                            // 没有 pack.mcmeta 的 zip，可能是光影包或整合资源包
                            if (zip.Entries.Any(e => e.FullName.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase)))
                                info.Kind = "shader";
                            else if (zip.Entries.Any(e => e.FullName.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)))
                                info.Kind = "resourcepack";
                            else info.Kind = subDir.Contains("shader") ? "shader" : "resourcepack";
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Texture", $"读取 {entry} 失败：{ex.Message}");
                    }
                }

                info.SizeBytes = info.SizeBytes > 0 ? info.SizeBytes : DirSize(entry);
                if (info.Kind == "shader" && subDir.Contains("resourcepack", StringComparison.OrdinalIgnoreCase)) info.Kind = "resourcepack";
                info.Enabled = !info.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                try
                {
                    info.LastModified = File.Exists(entry) ? File.GetLastWriteTime(entry) : Directory.GetLastWriteTime(entry);
                }
                catch { info.LastModified = DateTime.MinValue; }

                // 提取包图标：资源包取包根 icon.png / pack.png，光影包取 shaders 里的预览图
                info.ThumbnailPath = TryExtractIcon(entry, info.Kind);
                info.Thumbnail = LoadThumbnail(info.ThumbnailPath, 96);
                list.Add(info);
            }
        }

        // 已启用的资源包顺序从 options.txt 读取
        if (subDir == "resourcepacks")
            ApplyEnabledOrder(instance, list);

        return list;
    }

    private static void ReadMcMeta(PackInfo info, string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            ReadMcMetaStream(info, fs);
        }
        catch { }
    }

    private static void ReadMcMetaStream(PackInfo info, Stream stream)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.TryGetProperty("pack", out var pack))
            {
                if (pack.TryGetProperty("description", out var desc))
                {
                    if (desc.ValueKind == System.Text.Json.JsonValueKind.String) info.Description = desc.GetString();
                    else if (desc.ValueKind == System.Text.Json.JsonValueKind.Object && desc.TryGetProperty("text", out var t))
                        info.Description = t.GetString();
                }
                if (pack.TryGetProperty("pack_format", out var pf) && pf.TryGetInt32(out var fmt)) info.PackFormat = fmt;

                // supported_formats 可以是 [int,int] 或 {min_inclusive,max_inclusive}，只取来做人话提示
                if (pack.TryGetProperty("supported_formats", out var sf))
                {
                    if (sf.ValueKind == System.Text.Json.JsonValueKind.Array && sf.GetArrayLength() >= 2 &&
                        sf[0].TryGetInt32(out var lo) && sf[1].TryGetInt32(out var hi))
                        info.DeclaredVersionRange = $"支持格式 {lo}–{hi}";
                    else if (sf.ValueKind == System.Text.Json.JsonValueKind.Object)
                        info.DeclaredVersionRange = "声明了格式范围";
                }
            }
            if (root.TryGetProperty("shaders", out _)) info.Kind = "shader";
            if (!string.IsNullOrEmpty(info.Description)) info.Name = info.Description!.Length > 40 ? info.Name : info.Description!;
            info.Tags.Clear();
            if (info.PackFormat is { } f)
                info.Tags.Add(f >= 22 ? $"格式 {f}（新版）" : $"格式 {f}");
        }
        catch { }
    }

    private static void ApplyEnabledOrder(McInstance instance, List<PackInfo> list)
    {
        var optionsFile = Path.Combine(instance.Dir, "options.txt");
        if (!File.Exists(optionsFile)) return;
        try
        {
            foreach (var line in File.ReadAllLines(optionsFile))
            {
                if (!line.StartsWith("resourcePacks:")) continue;
                var raw = line["resourcePacks:".Length..];
                var items = raw.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim().Trim('"')).ToList();
                foreach (var item in items)
                {
                    var normalized = item.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                    var pack = list.FirstOrDefault(p => p.FileName.Equals(Path.GetFileName(normalized), StringComparison.OrdinalIgnoreCase));
                    if (pack is not null) pack.Enabled = !item.Contains("file/") ? true : !item.StartsWith("file/") ;
                }
            }
        }
        catch { }
    }

    private static long DirSize(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    public static void SetEnabled(PackInfo pack, bool enabled)
    {
        if (enabled == pack.Enabled) return;
        try
        {
            var newPath = enabled
                ? pack.Path[..^".disabled".Length]
                : pack.Path + ".disabled";
            if (Directory.Exists(pack.Path)) Directory.Move(pack.Path, newPath);
            else File.Move(pack.Path, newPath, true);
            pack.Path = newPath;
            pack.Enabled = enabled;
        }
        catch (Exception ex)
        {
            Log.Warn("Texture", $"切换状态失败：{ex.Message}");
        }
    }

    public static (int Width, int Height)? ReadImageSize(string path) => ImageUtil.ReadPngSize(path);

    // ---------------------------------------------------------------- 包图标

    /// <summary>
    /// 从资源包 / 光影包里提取一张能当图标看的图，解到缓存目录后返回路径。
    ///
    /// 资源包的标准图标是包根目录的 pack.png（打包器几乎都会带上），
    /// 退一步用 icon.png；光影包没有统一约定，常见的是 shaders/ 下的某张预览图，
    /// 再退一步拿包名去匹配 "*preview*" / "*screenshot*"。都找不到就返回 null，界面回落到内置图标。
    ///
    /// 只解出第一张成功的图，且按文件名排序取最短的，避免把含多张图的包整套解出来。
    /// </summary>
    public static string? TryExtractIcon(string packPath, string kind)
    {
        try
        {
            var cacheDir = Paths.EnsureDir(Path.Combine(Paths.CacheDir, "packicons"));
            // 缓存键只是把「包名 + 路径」压成一个短文件名，用 SHA256 而不是 MD5：
            // 这里不涉及安全，但没必要为了省几个字节去用已被攻破的摘要算法。
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(packPath) + "|" + packPath))).ToLowerInvariant();
            var cached = Path.Combine(cacheDir, key + ".png");
            if (File.Exists(cached)) return cached;

            var candidates = new List<string>
            {
                "pack.png", "icon.png", "logo.png", "preview.png", "preview.jpg", "banner.png",
            };

            if (Directory.Exists(packPath))
            {
                foreach (var name in candidates)
                {
                    var p = Path.Combine(packPath, name);
                    if (File.Exists(p))
                    {
                        File.Copy(p, cached, true);
                        return cached;
                    }
                }
                if (kind == "shader")
                {
                    var shaders = Path.Combine(packPath, "shaders");
                    var found = Directory.Exists(shaders)
                        ? Directory.EnumerateFiles(shaders, "*.png", SearchOption.AllDirectories)
                            .OrderBy(f => f.Length).FirstOrDefault()
                        : null;
                    if (found is not null)
                    {
                        File.Copy(found, cached, true);
                        return cached;
                    }
                }
                return null;
            }

            using var zip = System.IO.Compression.ZipFile.OpenRead(packPath);
            System.IO.Compression.ZipArchiveEntry? entry = null;
            foreach (var name in candidates)
            {
                entry = zip.GetEntry(name)
                        ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
                if (entry is not null) break;
            }

            // 光影包 / 命名不规范的包：找一张像预览图的 png
            if (entry is null)
            {
                var patterns = kind == "shader"
                    ? new[] { "preview", "screenshot", "thumbnail", "logo", "icon" }
                    : new[] { "preview", "logo", "icon" };
                foreach (var pattern in patterns)
                {
                    entry = zip.Entries
                        .Where(e => e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        .Where(e => e.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => e.FullName.Length)
                        .FirstOrDefault();
                    if (entry is not null) break;
                }
            }

            if (entry is null) return null;
            using (var src = entry.Open())
            using (var dst = File.Create(cached))
                src.CopyTo(dst);
            return cached;
        }
        catch (Exception ex)
        {
            Log.Debug("Texture", $"提取包图标失败 {Path.GetFileName(packPath)}：{ex.Message}");
            return null;
        }
    }

    /// <summary>截图/图标缩略图</summary>

    public Bitmap? LoadThumbnail(string path, int width = 400)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        return ImageUtil.LoadThumbnail(path, width);
    }
}
