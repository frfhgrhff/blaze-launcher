using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 整合包安装：支持 Modrinth 的 .mrpack 与 CurseForge 的整合包 zip。
///
/// 流程统一是三步：先按包内声明装好对应加载器的游戏版本，再建一个隔离实例，
/// 最后把包里的文件与 overrides 铺进实例目录 —— 这样每个整合包都有自己的一套模组，
/// 不会互相打架。
/// </summary>
public sealed class ModpackInstaller
{
    private readonly AppServices _app;

    public ModpackInstaller(AppServices app) => _app = app;

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string InstanceName { get; init; } = "";
        public string Message { get; init; } = "";
    }

    /// <summary>判断一个 zip 是不是整合包，返回 "mrpack" / "curse" / null。</summary>
    public static string? DetectKind(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.GetEntry("modrinth.index.json") is not null) return "mrpack";
            if (zip.GetEntry("manifest.json") is not null &&
                zip.Entries.Any(e => e.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) ||
                                     e.FullName.Equals("minecraftinstance.json", StringComparison.OrdinalIgnoreCase)))
                return "curse";
            if (zip.GetEntry("manifest.json") is not null) return "curse";
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Modrinth App 的实例目录格式：根下有 modrinth.index.json（版本、模组都在这个目录里），
    /// 与传统 .minecraft 根（只认 launcher_profiles.json / versions）是两种格式。
    /// </summary>
    public static bool IsModrinthInstanceRoot(string dir) =>
        Directory.Exists(dir) && File.Exists(Path.Combine(dir, "modrinth.index.json"));

    /// <summary>
    /// Modrinth App 实例的「整合包内容」都铺在实例根下（mods/config/saves…），
    /// 复制导入时要跟着版本一起搬进隔离实例目录。
    /// </summary>
    public static readonly string[] InstancePayloadDirs =
    {
        "mods", "config", "resourcepacks", "shaderpacks", "saves", "kubejs",
        "defaultconfigs", "scripts", "openloader", "patchedMods", "global_data_packs",
    };
    private static readonly string[] InstancePayloadFiles = { "options.txt", "servers.dat" };

    public static async Task CopyInstancePayloadAsync(string instanceRoot, string destDir, Action<string>? log, CancellationToken ct)
    {
        var moved = 0;
        foreach (var name in InstancePayloadDirs)
        {
            var src = Path.Combine(instanceRoot, name);
            if (!Directory.Exists(src)) continue;
            log?.Invoke($"搬运实例内容：{name}/ …");
            await CopyDirAsync(src, Path.Combine(destDir, name), ct);
            moved++;
        }
        foreach (var name in InstancePayloadFiles)
        {
            var src = Path.Combine(instanceRoot, name);
            if (!File.Exists(src)) continue;
            Directory.CreateDirectory(destDir);
            File.Copy(src, Path.Combine(destDir, name), true);
            moved++;
        }
        if (moved > 0) log?.Invoke($"已搬运 {moved} 项实例内容到隔离实例目录");
    }

    // ---------------------------------------------------------------- mrpack

    public async Task<Result> InstallMrpackAsync(string archive, Action<string>? log, CancellationToken ct = default)
    {
        var gameDir = _app.CurrentGameDir;
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("还没有设置游戏目录");
        return await InstallMrpackInDirAsync(archive, gameDir, log, ct);
    }

    /// <summary>把 .mrpack 安装到指定的游戏目录（导入弹窗用，可以选目标目录）。</summary>
    public async Task<Result> InstallMrpackInDirAsync(string archive, string gameDir, Action<string>? log, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("还没有设置游戏目录");

        var temp = NewTemp("mrpack");
        try
        {
            log?.Invoke("解包整合包…");
            DownloadService.ExtractZip(archive, temp);

            var indexFile = Path.Combine(temp, "modrinth.index.json");
            if (!File.Exists(indexFile)) return Fail("不是有效的 Modrinth 整合包（缺 modrinth.index.json）");

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(indexFile, ct));
            var root = doc.RootElement;
            var packName = Str(root, "name") ?? Path.GetFileNameWithoutExtension(archive);
            var packVersion = Str(root, "versionId") ?? "";

            var mcVersion = "";
            var loaderType = "vanilla";
            string? loaderVersion = null;
            if (root.TryGetProperty("dependencies", out var deps))
            {
                mcVersion = Str(deps, "minecraft") ?? "";
                if (Str(deps, "fabric-loader") is { Length: > 0 } fabric) { loaderType = "fabric"; loaderVersion = fabric; }
                else if (Str(deps, "quilt-loader") is { Length: > 0 } quilt) { loaderType = "quilt"; loaderVersion = quilt; }
                else if (Str(deps, "neoforge") is { Length: > 0 } neo) { loaderType = "neoforge"; loaderVersion = neo; }
                else if (Str(deps, "forge") is { Length: > 0 } forge) { loaderType = "forge"; loaderVersion = forge; }
            }
            if (mcVersion.Length == 0) return Fail("整合包没有声明 Minecraft 版本");

            log?.Invoke($"整合包：{packName} {packVersion}（{mcVersion} / {LoaderText(loaderType, loaderVersion)}）");

            var instanceName = await PrepareInstanceAsync(gameDir, packName, mcVersion, loaderType, loaderVersion, log, ct);
            if (instanceName is null) return Fail("创建实例失败");

            var instance = _app.Instances.Find(gameDir, instanceName);
            if (instance is null) return Fail("实例创建后没有扫描到，请重试");

            // 包里声明的文件（模组、资源包、配置……）
            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                var task = _app.Download.CreateTask($"安装整合包：{packName}", $"{files.GetArrayLength()} 个文件");
                task.MaxConcurrency = 32;
                foreach (var file in files.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Str(file, "path");
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    // 只装客户端需要的东西
                    if (file.TryGetProperty("env", out var env) && Str(env, "client") is "unsupported") continue;
                    var url = file.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Array
                        ? dl.EnumerateArray().Select(e => e.GetString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                        : null;
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    var sha1 = file.TryGetProperty("hashes", out var hashes) ? Str(hashes, "sha1") : null;
                    long size = 0;
                    if (file.TryGetProperty("fileSize", out var fs) && fs.TryGetInt64(out var n)) size = n;
                    // manifest 里的 path 是远端内容：写成 ../../AppData/... 就能把文件放到实例目录之外
                    if (!TryResolveInside(instance.Dir, rel, out var dest))
                    {
                        Log.Warn("Modpack", $"跳过越界的整合包条目：{rel}");
                        continue;
                    }
                    task.Items.Add(new DownloadItem
                    {
                        Url = url!,
                        Dest = dest,
                        DisplayName = Path.GetFileName(rel),
                        Sha1 = sha1,
                        ExpectedSize = size > 0 ? size : null,
                        Category = "整合包",
                    });
                }
                if (task.Items.Count > 0)
                {
                    log?.Invoke($"下载 {task.Items.Count} 个整合包文件…");
                    await _app.Downloads.RunWithRetryAsync(_app.Download, task, retries: 2, log);
                    if (task.State == DownloadState.Failed)
                        log?.Invoke($"有文件下载失败：{task.Error}（可到下载面板重试）");
                }
            }

            // overrides 直接铺进实例目录
            await CopyOverridesAsync(temp, instance.Dir, log, ct);

            await FinishAsync(instance, packName, packVersion, ct);
            return new Result { Ok = true, InstanceName = instanceName, Message = $"已安装 {packName}" };
        }
        finally { TryDelete(temp); }
    }

    // ---------------------------------------------------------------- CurseForge

    public async Task<Result> InstallCursePackAsync(string archive, Action<string>? log, CancellationToken ct = default)
    {
        var gameDir = _app.CurrentGameDir;
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("还没有设置游戏目录");

        var key = _app.Settings.CurseForgeApiKey;
        var temp = NewTemp("cfpack");
        try
        {
            log?.Invoke("解包整合包…");
            DownloadService.ExtractZip(archive, temp);
            var manifestFile = Path.Combine(temp, "manifest.json");
            if (!File.Exists(manifestFile)) return Fail("不是有效的 CurseForge 整合包（缺 manifest.json）");

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestFile, ct));
            var root = doc.RootElement;
            var packName = Str(root, "name") ?? Path.GetFileNameWithoutExtension(archive);
            var packVersion = Str(root, "version") ?? "";
            var overridesName = Str(root, "overrides") ?? "overrides";

            var mcVersion = "";
            var loaderType = "vanilla";
            string? loaderVersion = null;
            if (root.TryGetProperty("minecraft", out var mc))
            {
                mcVersion = Str(mc, "version") ?? "";
                if (mc.TryGetProperty("modLoaders", out var loaders) && loaders.ValueKind == JsonValueKind.Array)
                {
                    var primary = loaders.EnumerateArray()
                        .FirstOrDefault(l => l.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True);
                    JsonElement chosen = primary.ValueKind == JsonValueKind.Undefined
                        ? loaders.EnumerateArray().FirstOrDefault()
                        : primary;
                    var id = Str(chosen, "id");
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        var dash = id.IndexOf('-');
                        var prefix = dash > 0 ? id[..dash].ToLowerInvariant() : "";
                        loaderVersion = dash > 0 ? id[(dash + 1)..] : null;
                        loaderType = prefix switch
                        {
                            "fabric" => "fabric",
                            "quilt" => "quilt",
                            "neoforge" => "neoforge",
                            "forge" => "forge",
                            _ => "vanilla",
                        };
                    }
                }
            }
            if (mcVersion.Length == 0) return Fail("整合包没有声明 Minecraft 版本");

            log?.Invoke($"整合包：{packName} {packVersion}（{mcVersion} / {LoaderText(loaderType, loaderVersion)}）");

            var instanceName = await PrepareInstanceAsync(gameDir, packName, mcVersion, loaderType, loaderVersion, log, ct);
            if (instanceName is null) return Fail("创建实例失败");
            var instance = _app.Instances.Find(gameDir, instanceName);
            if (instance is null) return Fail("实例创建后没有扫描到，请重试");

            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    await CopyOverridesAsync(temp, instance.Dir, log, ct, overridesName);
                    await FinishAsync(instance, packName, packVersion, ct);
                    return new Result
                    {
                        Ok = true,
                        InstanceName = instanceName,
                        Message = "游戏本体与配置已装好；模组需要 CurseForge API Key 才能自动下载（设置 → 下载 里填）",
                    };
                }

                var cf = new CurseForgeService();
                var task = _app.Download.CreateTask($"安装整合包：{packName}", "从 CurseForge 拉取模组");
                task.MaxConcurrency = 32;
                var missing = 0;
                foreach (var file in files.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!file.TryGetProperty("projectID", out var pidEl) || !pidEl.TryGetInt32(out var projectId)) continue;
                    if (!file.TryGetProperty("fileID", out var fidEl) || !fidEl.TryGetInt32(out var fileId)) continue;
                    var info = await cf.FileAsync(projectId, fileId, key, ct);
                    if (info?.DownloadUrl is null) { missing++; continue; }
                    // CurseForge 返回的文件名同样不可信，只取最后一段，避免带出路径分隔符
                    var fileName = Path.GetFileName(info.FileName);
                    if (string.IsNullOrWhiteSpace(fileName)) { missing++; continue; }
                    task.Items.Add(new DownloadItem
                    {
                        Url = info.DownloadUrl,
                        Dest = Path.Combine(instance.Dir, "mods", fileName),
                        DisplayName = fileName,
                        ExpectedSize = info.FileLength > 0 ? info.FileLength : null,
                        Category = "整合包",
                    });
                }
                if (task.Items.Count > 0)
                {
                    log?.Invoke($"下载 {task.Items.Count} 个模组…");
                    await _app.Downloads.RunWithRetryAsync(_app.Download, task, retries: 2, log);
                }
                if (missing > 0) log?.Invoke($"有 {missing} 个模组作者关闭了第三方下载，需要手动补");
            }

            await CopyOverridesAsync(temp, instance.Dir, log, ct, overridesName);
            await FinishAsync(instance, packName, packVersion, ct);
            return new Result { Ok = true, InstanceName = instanceName, Message = $"已安装 {packName}" };
        }
        catch (Exception ex)
        {
            Log.Error("Modpack", ex.ToString());
            return Fail("安装失败：" + ex.Message);
        }
        finally { TryDelete(temp); }
    }

    // ---------------------------------------------------------------- 公共步骤

    private async Task<string?> PrepareInstanceAsync(string gameDir, string packName, string mcVersion,
        string loaderType, string? loaderVersion, Action<string>? log, CancellationToken ct)
    {
        var instanceName = UniqueName(gameDir, packName);
        log?.Invoke($"安装游戏本体：{mcVersion} {LoaderText(loaderType, loaderVersion)}…");

        // fabric / quilt 可以直接把实例名当版本 id；forge 系安装器只认它自己的目录名，
        // 装完再生成一个瘦版本指向它。
        var directNaming = loaderType is "vanilla" or "fabric" or "quilt";
        var installedId = await _app.Installer.InstallAsync(new VersionInstaller.InstallRequest
        {
            GameDir = gameDir,
            McVersion = mcVersion,
            Type = loaderType,
            LoaderVersion = loaderVersion ?? "latest",
            CustomName = directNaming ? instanceName : null,
        }, log, ct);

        if (!directNaming)
            installedId = await VersionInstaller.CreateVariantAsync(gameDir, installedId, instanceName, log, ct);

        await _app.Instances.ScanAsync(ct);
        var instance = _app.Instances.Find(gameDir, installedId);
        if (instance is null) return null;

        // 整合包必须隔离，否则多个包的模组会挤在同一个 mods 目录里
        instance.Isolated = true;
        instance.DisplayName = packName;
        Directory.CreateDirectory(Path.Combine(instance.Dir, "mods"));
        try { _app.Game.SaveInstanceMetadata(instance); } catch (Exception ex) { Log.Warn("Modpack", "保存实例信息失败：" + ex.Message); }
        return installedId;
    }

    private async Task FinishAsync(McInstance instance, string packName, string packVersion, CancellationToken ct)
    {
        instance.Isolated = true;
        instance.DisplayName = packName;
        instance.Description = string.IsNullOrEmpty(packVersion) ? "整合包" : $"整合包 {packVersion}";
        try { _app.Game.SaveInstanceMetadata(instance); } catch { }
        await _app.Instances.ScanAsync(ct);
    }

    private static async Task CopyOverridesAsync(string temp, string instanceDir, Action<string>? log, CancellationToken ct, string overridesName = "overrides")
    {
        foreach (var dirName in new[] { overridesName, "client-overrides" })
        {
            var dir = Path.Combine(temp, dirName);
            if (!Directory.Exists(dir)) continue;
            log?.Invoke($"铺开整合包自带文件（{dirName}）…");
            await CopyDirAsync(dir, instanceDir, ct);
        }
    }

    private static async Task CopyDirAsync(string source, string dest, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, rel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
            catch (Exception ex) { Log.Warn("Modpack", $"复制 {rel} 失败：{ex.Message}"); }
        }
        await Task.CompletedTask;
    }

    private static string LoaderText(string type, string? version) =>
        type == "vanilla" ? "原版" : $"{type}{(string.IsNullOrEmpty(version) ? "" : " " + version)}";

    private static string UniqueName(string gameDir, string packName)
    {
        var baseName = Sanitize(packName);
        var name = baseName;
        var index = 2;
        while (Directory.Exists(Path.Combine(gameDir, "versions", name)))
        {
            name = $"{baseName} ({index})";
            index++;
        }
        return name;
    }

    private static string Sanitize(string raw)
    {
        var cleaned = Regex.Replace(raw ?? "", @"[\\/:*?""<>|]", " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        if (cleaned.Length == 0) cleaned = "整合包";
        if (cleaned.Length > 48) cleaned = cleaned[..48];
        return cleaned;
    }

    /// <summary>
    /// 把整合包声明的相对路径安全地拼到实例目录下。
    /// manifest / API 返回的 path 都是不可信输入，写成 <c>..\..\Windows\...</c>
    /// 就能把文件铺到实例目录之外，必须整段校验前缀。
    /// </summary>
    private static bool TryResolveInside(string root, string relative, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(relative)) return false;
        var rootFull = Path.GetFullPath(root);
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        full = candidate;
        return true;
    }

    private static Result Fail(string message) => new() { Ok = false, Message = message };

    private static string NewTemp(string tag)
    {
        // 优先用启动器自己的缓存目录：系统 Temp 有时会被安全软件 / 企业策略拒绝写入，
        // 而 Breeze Data\cache 本来就有写权限，解压失败率更低。
        string dir;
        try
        {
            var root = Path.Combine(Paths.CacheDir, "tmp");
            Directory.CreateDirectory(root);
            dir = Path.Combine(root, $"qc-{tag}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
        }
        catch
        {
            dir = Path.Combine(Path.GetTempPath(), $"qc-{tag}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
        }
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
