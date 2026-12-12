using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 实例快照与回滚。
///
/// 解决的问题：玩家装了一堆模组之后游戏崩了，想退回「装之前的状态」，
/// 但已经记不清当时装了哪些、删了哪些。手动一个个卸又容易漏。
///
/// 快照存什么、不存什么 —— 这个取舍很重要：
///   ✅ 存：实例元数据（版本、加载器、内存、Java）、模组列表（文件名 + 大小 + 时间）、
///          可选的 config 目录、可选的存档列表
///   ❌ 不存：模组 jar 本体（几百 MB，存不起）、资源包/光影（体积大且与崩溃无关）
///
/// 所以「回滚」的语义是**恢复配置 + 告诉你缺哪些模组**，而不是把 jar 变回来。
/// 界面上必须把这一点说清楚，否则用户会以为回滚能找回模组文件。
/// </summary>
public static class InstanceSnapshot
{
    /// <summary>一个快照的清单。</summary>
    public sealed class Manifest
    {
        public string Id { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string Name { get; set; } = "";          // 用户写的备注
        public string VersionId { get; set; } = "";
        public string Type { get; set; } = "";
        public List<string> Loaders { get; set; } = new();
        public int? MemoryMb { get; set; }
        public string? JavaPath { get; set; }
        public string? JavaVersion { get; set; }
        public string? Group { get; set; }
        public List<ModEntry> Mods { get; set; } = new();
        public List<string> Worlds { get; set; } = new();
        public long TotalModBytes { get; set; }

        public string Describe() =>
            $"{CreatedAt:yyyy-MM-dd HH:mm} · {VersionId}" +
            (Loaders.Count > 0 ? $" · {string.Join(" + ", Loaders)}" : "") +
            $" · {Mods.Count} 个模组";
    }

    public sealed record ModEntry(string FileName, long Size, bool Enabled);

    private static string SnapshotsRoot => Paths.EnsureDir(Path.Combine(Paths.DataDir, "snapshots"));

    private static string DirFor(McInstance instance)
    {
        // 用实例目录的哈希做键，避免实例重名冲突
        var key = instance.Dir.Replace('\\', '/').ToLowerInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(key)))[..12];
        return Paths.EnsureDir(Path.Combine(SnapshotsRoot, hash));
    }

    /// <summary>列出某个实例的所有快照（新的在前）。</summary>
    public static List<Manifest> List(McInstance instance)
    {
        var dir = DirFor(instance);
        var result = new List<Manifest>();

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var m = JsonSerializer.Deserialize<Manifest>(json);
                if (m is not null) result.Add(m);
            }
            catch (Exception ex) { Log.Debug("Snapshot", $"读取 {file} 失败：{ex.Message}"); }
        }

        return result.OrderByDescending(m => m.CreatedAt).ToList();
    }

    /// <summary>
    /// 创建一个快照。keepCount 控制保留多少个（默认 10），超出的自动删最旧的。
    /// </summary>
    public static Task<Manifest> CreateAsync(
        McInstance instance, string name, int keepCount = 10, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var manifest = new Manifest
            {
                Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
                CreatedAt = DateTime.Now,
                Name = string.IsNullOrWhiteSpace(name) ? "手动快照" : name.Trim(),
                VersionId = instance.VersionId,
                Type = instance.Type,
                Loaders = instance.Loaders.ToList(),
                MemoryMb = instance.MemoryMb,
                JavaPath = instance.JavaPath,
                JavaVersion = instance.JavaVersion,
                Group = instance.Group,
            };

            ct.ThrowIfCancellationRequested();

            // 模组列表：文件名 + 大小 + 是否启用（.disabled 后缀）
            var modsDir = Path.Combine(instance.ContentRoot, "mods");
            if (Directory.Exists(modsDir))
            {
                foreach (var f in Directory.EnumerateFiles(modsDir))
                {
                    var fileName = Path.GetFileName(f);
                    if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                        !fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;

                    var enabled = !fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                    long size = 0;
                    try { size = new FileInfo(f).Length; } catch { }

                    manifest.Mods.Add(new ModEntry(fileName, size, enabled));
                    manifest.TotalModBytes += size;
                }
                manifest.Mods = manifest.Mods.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToList();
            }

            // 存档列表（只记名字，不复制内容）
            var savesDir = Path.Combine(instance.ContentRoot, "saves");
            if (Directory.Exists(savesDir))
            {
                try
                {
                    manifest.Worlds = Directory.EnumerateDirectories(savesDir)
                        .Select(Path.GetFileName)
                        .Where(n => !string.IsNullOrWhiteSpace(n) && !n!.StartsWith('.'))
                        .Select(n => n!)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch { }
            }

            var dir = DirFor(instance);
            var path = Path.Combine(dir, manifest.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(manifest,
                new JsonSerializerOptions { WriteIndented = true }));

            Log.Info("Snapshot", $"已创建快照 {manifest.Id}（{manifest.Mods.Count} 个模组）");

            // 只保留最近 keepCount 个
            var all = List(instance);
            foreach (var old in all.Skip(keepCount))
            {
                try
                {
                    var p = Path.Combine(dir, old.Id + ".json");
                    if (File.Exists(p)) File.Delete(p);
                }
                catch { }
            }

            return manifest;
        }, ct);

    /// <summary>
    /// 把配置部分回滚到快照状态。
    ///
    /// **只恢复配置**（版本号、加载器、内存、Java、分组）。
    /// 模组文件不恢复 —— 快照里只记了文件名，jar 本体没存。
    /// 返回「快照里有、现在缺」的模组列表，让界面提示用户去补装。
    /// </summary>
    public static (bool Ok, List<string> MissingMods, string Message) RollbackConfig(
        AppServices app, McInstance instance, Manifest snapshot)
    {
        try
        {
            instance.VersionId = snapshot.VersionId;
            instance.Type = snapshot.Type;
            instance.Loaders = snapshot.Loaders.ToList();
            instance.MemoryMb = snapshot.MemoryMb;
            instance.JavaPath = snapshot.JavaPath;
            instance.JavaVersion = snapshot.JavaVersion;
            instance.Group = snapshot.Group;

            app.Game.SaveInstanceMetadata(instance);

            // 对比模组：快照里有、现在没有的
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modsDir = Path.Combine(instance.ContentRoot, "mods");
            if (Directory.Exists(modsDir))
            {
                foreach (var f in Directory.EnumerateFiles(modsDir))
                    current.Add(Path.GetFileName(f));
            }

            var missing = snapshot.Mods
                .Where(m => !current.Contains(m.FileName))
                .Select(m => m.FileName)
                .ToList();

            var msg = missing.Count == 0
                ? "配置已回滚，模组文件齐全"
                : $"配置已回滚。快照里有 {missing.Count} 个模组现在不存在，需要重新安装";

            Log.Info("Snapshot", $"回滚到 {snapshot.Id}：{msg}");
            return (true, missing, msg);
        }
        catch (Exception ex)
        {
            Log.Warn("Snapshot", "回滚失败：" + ex.Message);
            return (false, new List<string>(), "回滚失败：" + ex.Message);
        }
    }

    /// <summary>删除一个快照。</summary>
    public static bool Delete(McInstance instance, string id)
    {
        try
        {
            var path = Path.Combine(DirFor(instance), id + ".json");
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch { return false; }
    }
}
