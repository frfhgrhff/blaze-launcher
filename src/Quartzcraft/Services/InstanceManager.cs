using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>实例库：扫描、创建、重命名、复制、删除、导入导出。</summary>
[SuppressMessage("Design", "CA1001", Justification = "拥有扫描用的 SemaphoreSlim，但类型是进程级单例，随 App 一起存活。")]
public sealed class InstanceManager
{
    private readonly AppServices _app;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public List<McInstance> Instances { get; private set; } = new();
    public event Action? Changed;

    public InstanceManager(AppServices app) => _app = app;

    public async Task<List<McInstance>> ScanAsync(CancellationToken ct = default)
    {
        await _scanLock.WaitAsync(ct);
        try
        {
            var dirs = _app.Settings.GameDirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct().ToList();
            var list = new List<McInstance>();
            foreach (var dir in dirs)
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    var found = await Task.Run(() => _app.Game.ScanInstances(dir), ct);
                    list.AddRange(found);
                }
                catch (Exception ex)
                {
                    Log.Warn("Instances", $"扫描 {dir} 失败：{ex.Message}");
                }
            }

            // 「引用原位置」导入的外部版本：不复制文件，扫描原位置
            foreach (var ext in _app.Settings.ExternalVersions.ToList())
            {
                try
                {
                    if (!Directory.Exists(ext))
                    {
                        // 原位置被移动 / 删除：保留注册项但标出问题，避免静默弄丢用户的导入记录
                        continue;
                    }
                    var inst = await Task.Run(() => _app.Game.ScanExternalVersion(ext), ct);
                    if (inst is null) continue;
                    inst.IsExternal = true;
                    inst.DisplayName ??= inst.Name;
                    // 该外部根目录若同时被加进了 GameDirs，常规扫描已覆盖，不重复登记
                    if (!list.Any(i => i.Name == inst.Name && Path.Combine(i.GameDir) == Path.Combine(inst.GameDir)))
                        list.Add(inst);
                }
                catch (Exception ex)
                {
                    Log.Warn("Instances", $"扫描外部版本 {ext} 失败：{ex.Message}");
                }
            }

            Instances = list;
            Changed?.Invoke();
            return list;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    public McInstance? Find(string gameDir, string name) =>
        Instances.FirstOrDefault(i => i.Name == name && Path.GetFullPath(i.GameDir) == Path.GetFullPath(gameDir));

    public McInstance? FindByName(string name) => Instances.FirstOrDefault(i => i.Name == name);

    public async Task<McInstance?> CreateAsync(string gameDir, string name, string baseVersion, string? displayName, CancellationToken ct = default)
    {
        var dir = Path.Combine(gameDir, "versions", name);
        if (Directory.Exists(dir)) throw new InvalidOperationException($"实例「{name}」已存在");

        Directory.CreateDirectory(dir);
        var src = Path.Combine(gameDir, "versions", baseVersion, baseVersion + ".json");
        if (!File.Exists(src)) throw new FileNotFoundException($"找不到基础版本：{baseVersion}");

        var json = await File.ReadAllTextAsync(src, ct);
        await File.WriteAllTextAsync(Path.Combine(dir, name + ".json"), json, ct);

        var meta = new InstanceMetadata
        {
            DisplayName = displayName ?? name,
            CreatedAt = DateTime.Now,
            Isolated = true,
        };
        Json.Save(Path.Combine(dir, "quartzcraft.json"), meta);
        foreach (var sub in new[] { "mods", "resourcepacks", "shaderpacks", "saves", "screenshots", "logs" })
            Directory.CreateDirectory(Path.Combine(dir, sub));

        await ScanAsync(ct);
        var created = Find(gameDir, name);
        Log.Info("Instances", $"创建实例 {name}（基于 {baseVersion}）");
        return created;
    }

    /// <summary>
    /// 确保实例目录具备完整结构：版本 JSON 已存在则只补元数据与子目录，不存在才从 baseVersion 复制。
    /// 安装器自定义实例名时已经写好瘦版本 JSON，这里不能被覆盖，否则会把 inheritsFrom 弄丢。
    /// </summary>
    public async Task<McInstance?> EnsureLayoutAsync(string gameDir, string name, string baseVersion, string? displayName, CancellationToken ct = default)
    {
        var dir = Path.Combine(gameDir, "versions", name);
        var ownJson = Path.Combine(dir, name + ".json");
        var hasVersion = File.Exists(ownJson);

        if (!hasVersion)
            return await CreateAsync(gameDir, name, baseVersion, displayName, ct);

        Directory.CreateDirectory(dir);
        var metaPath = Path.Combine(dir, "quartzcraft.json");
        if (!File.Exists(metaPath))
            Json.Save(metaPath, new InstanceMetadata { DisplayName = displayName ?? name, CreatedAt = DateTime.Now, Isolated = true });
        foreach (var sub in new[] { "mods", "resourcepacks", "shaderpacks", "saves", "screenshots", "logs" })
            Directory.CreateDirectory(Path.Combine(dir, sub));

        await ScanAsync(ct);
        return Find(gameDir, name);
    }

    /// <summary>基于已有实例复制一个新的实例（含模组、存档等，不含缓存）。</summary>
    public async Task<McInstance?> DuplicateAsync(McInstance source, string newName, CancellationToken ct = default)
    {
        var destDir = Path.Combine(source.GameDir, "versions", newName);
        if (Directory.Exists(destDir)) throw new InvalidOperationException($"实例「{newName}」已存在");
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.EnumerateFiles(source.Dir))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".jar") || name.Equals(source.Name + ".json", StringComparison.OrdinalIgnoreCase) || name.Equals("quartzcraft.json", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, name), true);
        }

        var jsonPath = source.JsonPath;
        var text = File.ReadAllText(jsonPath);
        await File.WriteAllTextAsync(Path.Combine(destDir, newName + ".json"), text, ct);

        foreach (var sub in new[] { "mods", "resourcepacks", "shaderpacks", "saves", "config", "screenshots" })
        {
            var srcSub = Path.Combine(source.Dir, sub);
            if (!Directory.Exists(srcSub)) continue;
            CopyDirectory(srcSub, Path.Combine(destDir, sub), ct);
        }

        var meta = Json.Load<InstanceMetadata>(source.InstanceFile) ?? new InstanceMetadata();
        meta.CreatedAt = DateTime.Now;
        meta.DisplayName = newName;
        Json.Save(Path.Combine(destDir, "quartzcraft.json"), meta);

        await ScanAsync(ct);
        return Find(source.GameDir, newName);
    }

    private static void CopyDirectory(string src, string dest, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        }
        foreach (var dir in Directory.EnumerateDirectories(src))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)), ct);
    }

    public async Task DeleteAsync(McInstance instance, bool toRecycleBin = true, CancellationToken ct = default)
    {
        if (instance.IsExternal)
        {
            // 引用原位置的实例：只移除引用，绝不碰原位置文件
            await UnregisterExternalAsync(instance.Dir, ct);
            Log.Info("Instances", $"移除外部版本引用 {instance.Name}（原文件保留于 {instance.Dir}）");
            return;
        }
        if (toRecycleBin) IoEx.MoveToRecycleBin(instance.Dir);
        else
        {
            Directory.Delete(instance.Dir, true);
            var jar = Path.Combine(instance.GameDir, "versions", instance.Name, instance.Name + ".jar");
            if (File.Exists(jar)) File.Delete(jar);
        }
        Log.Info("Instances", $"删除实例 {instance.Name}（回收站={toRecycleBin}）");
        await ScanAsync(ct);
    }

    public async Task RenameAsync(McInstance instance, string newName, CancellationToken ct = default)
    {
        if (instance.IsExternal)
            throw new InvalidOperationException("引用原位置的版本不支持在启动器里重命名；如需改名，请在原位置重命名版本文件夹后重新导入。");
        if (instance.Name == newName) return;
        var dir = instance.Dir;
        var parent = Path.GetDirectoryName(dir)!;
        var newDir = Path.Combine(parent, newName);
        if (Directory.Exists(newDir)) throw new InvalidOperationException($"实例「{newName}」已存在");

        Directory.Move(dir, newDir);
        var oldJson = Path.Combine(newDir, instance.Name + ".json");
        var newJson = Path.Combine(newDir, newName + ".json");
        if (File.Exists(oldJson)) File.Move(oldJson, newJson, true);
        var oldJar = Path.Combine(newDir, instance.Name + ".jar");
        var newJar = Path.Combine(newDir, newName + ".jar");
        if (File.Exists(oldJar)) File.Move(oldJar, newJar, true);

        if (File.Exists(newJson))
        {
            var text = await File.ReadAllTextAsync(newJson, ct);
            try
            {
                var obj = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
                obj["id"] = newName;
                await File.WriteAllTextAsync(newJson, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), ct);
            }
            catch { }
        }

        await ScanAsync(ct);
    }

    // ------------------------------------------------------------- 导入导出

    public async Task<string> ExportAsync(McInstance instance, string targetPath, bool includeMods = true, CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "qc-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.Copy(instance.JsonPath, Path.Combine(tempDir, instance.Name + ".json"), true);
            var jar = Path.Combine(instance.Dir, instance.Name + ".jar");
            if (File.Exists(jar)) File.Copy(jar, Path.Combine(tempDir, instance.Name + ".jar"), true);
            if (File.Exists(instance.InstanceFile)) File.Copy(instance.InstanceFile, Path.Combine(tempDir, "quartzcraft.json"), true);
            if (includeMods && Directory.Exists(Path.Combine(instance.Dir, "mods"))) CopyDirectory(Path.Combine(instance.Dir, "mods"), Path.Combine(tempDir, "mods"), ct);

            await Task.Run(() =>
            {
                if (File.Exists(targetPath)) File.Delete(targetPath);
                System.IO.Compression.ZipFile.CreateFromDirectory(tempDir, targetPath);
            }, ct);
            Log.Info("Instances", $"导出实例 {instance.Name} → {targetPath}");
            return targetPath;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ------------------------------------------------------------- 外部版本导入

    /// <summary>读取一个版本文件夹的关键信息（用于导入预览）；返回 (版本名, 继承自, 是否带隔离数据)。</summary>
    public static (string Name, string? InheritsFrom, string MainClass) PeekVersion(string versionDir)
    {
        var name = Path.GetFileName(versionDir);
        var jsonPath = Path.Combine(versionDir, name + ".json");
        if (!File.Exists(jsonPath)) throw new FileNotFoundException($"文件夹里没有 {name}.json，不是合法的版本目录");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;
        var inherits = root.TryGetProperty("inheritsFrom", out var i) ? i.GetString() : null;
        var main = root.TryGetProperty("mainClass", out var m) ? m.GetString() ?? "" : "";
        return (name, inherits, main);
    }

    /// <summary>「引用原位置」导入：登记外部版本文件夹，不复制任何文件。</summary>
    public async Task<McInstance?> RegisterExternalAsync(string versionDir, CancellationToken ct = default)
    {
        PeekVersion(versionDir); // 校验
        var full = Path.GetFullPath(versionDir);
        _app.Settings.ExternalVersions.RemoveAll(p => Path.GetFullPath(p ?? "") == full);
        _app.Settings.ExternalVersions.Add(full);
        _app.Settings.Save();
        await ScanAsync(ct);
        var inst = Instances.FirstOrDefault(i => i.IsExternal && Path.Combine(i.Dir) == Path.Combine(full));
        Log.Info("Instances", $"引用外部版本 {inst?.Name ?? Path.GetFileName(full)} ← {full}");
        return inst;
    }

    /// <summary>移除外部版本引用（不删除任何文件）。</summary>
    public async Task UnregisterExternalAsync(string versionDir, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(versionDir);
        _app.Settings.ExternalVersions.RemoveAll(p => Path.GetFullPath(p ?? "") == full);
        _app.Settings.Save();
        try { File.Delete(Paths.ExternalMetaFile(full)); } catch { }
        await ScanAsync(ct);
    }

    /// <summary>
    /// 「复制到本启动器目录」导入：把版本文件夹整个复制到目标游戏目录，
    /// 并沿 inheritsFrom 链把父版本的 json + jar 一并复制（缺的库启动时会自动补齐）。
    /// </summary>
    public async Task<McInstance?> ImportCopyAsync(string versionDir, string targetGameDir, Action<string>? log = null, CancellationToken ct = default)
    {
        var (name, _, _) = PeekVersion(versionDir);
        var versionsDir = Path.Combine(targetGameDir, "versions");
        Directory.CreateDirectory(versionsDir);

        var dest = Path.Combine(versionsDir, name);
        if (Directory.Exists(dest))
            throw new InvalidOperationException($"目标目录已有同名版本「{name}」，请先删除它或换一个游戏目录");

        log?.Invoke($"复制版本 {name} …");
        await Task.Run(() => CopyDirectory(versionDir, dest, ct), ct);

        // 清掉原实例的私有元数据，让新实例用干净配置
        var metaPath = Path.Combine(dest, "quartzcraft.json");
        if (File.Exists(metaPath)) File.Delete(metaPath);

        // 父版本链：只需要 json + jar，保证继承可解析；父版本同名冲突时（已安装同版本）跳过
        var current = name;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        while (true)
        {
            var jsonPath = current == name
                ? Path.Combine(dest, current + ".json")
                : Path.Combine(versionsDir, current, current + ".json");
            if (!File.Exists(jsonPath)) break;
            string? parent;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
                parent = doc.RootElement.TryGetProperty("inheritsFrom", out var p) ? p.GetString() : null;
            }
            catch
            {
                log?.Invoke($"警告：{current}.json 解析失败，停止追溯父版本");
                break;
            }
            if (string.IsNullOrEmpty(parent) || !seen.Add(parent)) break;

            var srcParent = Path.Combine(Path.GetDirectoryName(versionDir)!, parent);
            var destParent = Path.Combine(versionsDir, parent);
            var parentJson = Path.Combine(srcParent, parent + ".json");
            if (!File.Exists(parentJson))
            {
                // 父版本就在源游戏目录的其他地方（如 versions 同级）或根本缺失——留给启动时校验报错
                log?.Invoke($"警告：找不到父版本文件夹 {parent}（{srcParent}）");
                break;
            }
            if (Directory.Exists(destParent))
            {
                log?.Invoke($"父版本 {parent} 已存在于目标目录，跳过");
            }
            else
            {
                log?.Invoke($"复制父版本 {parent}（版本继承所需）…");
                await Task.Run(() => CopyDirectory(srcParent, destParent, ct), ct);
                var pm = Path.Combine(destParent, "quartzcraft.json");
                if (File.Exists(pm)) File.Delete(pm);
            }
            current = parent;
        }

        // Modrinth App 实例根格式（根下有 modrinth.index.json）：整合包内容（mods/config/saves…）
        // 铺在实例根而不是版本文件夹里，复制导入时要把它们一起搬进隔离实例目录
        var srcRoot = Path.GetDirectoryName(Path.GetFullPath(versionDir));
        srcRoot = srcRoot is null ? null : Path.GetDirectoryName(srcRoot);
        if (srcRoot is not null && ModpackInstaller.IsModrinthInstanceRoot(srcRoot))
        {
            log?.Invoke("检测到 Modrinth 格式实例，搬运整合包内容…");
            await ModpackInstaller.CopyInstancePayloadAsync(srcRoot, dest, log, ct);
            Json.Save(Path.Combine(dest, "quartzcraft.json"),
                new InstanceMetadata { DisplayName = name, CreatedAt = DateTime.Now, Isolated = true });
        }

        // 目标目录必须是启动器管理的游戏目录，否则扫描不到新实例
        if (!_app.Settings.GameDirs.Contains(targetGameDir))
        {
            _app.Settings.GameDirs.Add(targetGameDir);
            _app.Settings.Save();
        }

        await ScanAsync(ct);
        var created = Find(targetGameDir, name);
        Log.Info("Instances", $"复制导入 {name} → {dest}");
        return created;
    }

    public async Task<McInstance?> ImportAsync(string archivePath, string gameDir, CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "qc-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            DownloadService.ExtractZip(archivePath, tempDir);
            var jsonFile = Directory.EnumerateFiles(tempDir, "*.json", SearchOption.AllDirectories)
                .FirstOrDefault(f => Path.GetFileName(f) != "quartzcraft.json");
            if (jsonFile is null) throw new InvalidDataException("压缩包内没有版本 JSON，无法导入");

            var name = Path.GetFileNameWithoutExtension(jsonFile);
            var target = Path.Combine(gameDir, "versions", name);
            if (Directory.Exists(target)) IoEx.MoveToRecycleBin(target);
            CopyDirectory(tempDir, target, ct);
            if (File.Exists(Path.Combine(target, "quartzcraft.json")))
            {
                var meta = Json.Load<InstanceMetadata>(Path.Combine(target, "quartzcraft.json")) ?? new InstanceMetadata();
                meta.CreatedAt = DateTime.Now;
                Json.Save(Path.Combine(target, "quartzcraft.json"), meta);
            }
            await ScanAsync(ct);
            return Find(gameDir, name);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
