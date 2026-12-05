using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>版本安装：原版、Fabric、Quilt、Forge、NeoForge、OptiFine（安装器方式）。</summary>
public sealed class VersionInstaller
{
    private readonly AppServices _app;

    public VersionInstaller(AppServices app) => _app = app;

    public sealed class InstallRequest
    {
        public string GameDir { get; set; } = "";
        public string McVersion { get; set; } = "";
        public string Type { get; set; } = "vanilla";
        public string? LoaderVersion { get; set; }
        public string? CustomName { get; set; }
    }

    public async Task<string> InstallAsync(InstallRequest request, Action<string>? log = null, CancellationToken ct = default)
    {
        FsGuard.EnsureOrThrow(Path.Combine(request.GameDir, "versions"));

        // 同一个游戏目录的安装必须串行：以前这里 GetOrAdd 了一个 lock 对象却从没 lock，
        // 两个安装（例如先点原版再点 Forge）会同时往 versions/<id>/<id>.json 和同一批
        // libraries 里写，出现半写文件或互相覆盖。改成按目录的 SemaphoreSlim，异步等待。
        var gateKey = Path.GetFullPath(request.GameDir);
        var gate = InstallGates.GetOrAdd(gateKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            switch (request.Type.ToLowerInvariant())
            {
                case "fabric":
                    return await InstallFabricAsync(request, log, ct);
                case "quilt":
                    return await InstallQuiltAsync(request, log, ct);
                case "forge":
                    return await InstallForgeAsync(request, "forge", log, ct);
                case "neoforge":
                    return await InstallForgeAsync(request, "neoforge", log, ct);
                case "optifine":
                    return await InstallOptifineAsync(request, log, ct);
                default:
                    return await InstallVanillaAsync(request, log, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.SemaphoreSlim> InstallGates = new();

    // ------------------------------------------------------------ 原版

    public async Task<string> InstallVanillaAsync(InstallRequest request, Action<string>? log = null, CancellationToken ct = default)
    {
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        log?.Invoke("获取版本清单…");
        var manifest = await _app.Game.LoadManifestAsync(false, ct);
        var entry = manifest.Versions?.FirstOrDefault(v => v.Id == request.McVersion)
                     ?? throw new InvalidDataException($"版本清单中没有 {request.McVersion}");

        log?.Invoke($"下载 {entry.Id} 的版本信息…");
        var jsonText = await _app.Download.GetStringAsync(entry.Url!, ct);

        var dir = Path.Combine(request.GameDir, "versions", entry.Id);
        FsGuard.EnsureOrThrow(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, entry.Id + ".json"), jsonText, ct);

        // 下载客户端 jar
        string? clientSha = null;
        long clientSize = 0;
        var jarPath = Path.Combine(dir, entry.Id + ".jar");
        using var doc = System.Text.Json.JsonDocument.Parse(jsonText);
        if (doc.RootElement.TryGetProperty("downloads", out var downloads) && downloads.TryGetProperty("client", out var client))
        {
            var url = client.GetProperty("url").GetString()!;
            clientSha = client.TryGetProperty("sha1", out var s) ? s.GetString() : null;
            clientSize = client.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var size) ? size : 0;
            var needJar = !File.Exists(jarPath)
                          || (clientSize > 0 && new FileInfo(jarPath).Length != clientSize)
                          || (clientSha is not null && !await DownloadService.VerifySha1Async(jarPath, clientSha, ct));
            if (needJar)
            {
                log?.Invoke($"下载 {entry.Id}.jar…");
                await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
                {
                    Url = url, Dest = jarPath, DisplayName = entry.Id + ".jar", Sha1 = clientSha, ExpectedSize = clientSize > 0 ? clientSize : null,
                }, $"下载 {entry.Id} 客户端");
            }
        }

        // 立即校验并补齐全部依赖文件（不给用户留“启动时才下载”的坑）
        try
        {
            var instance = new McInstance { Name = entry.Id, GameDir = request.GameDir };
            var resolved = await _app.Game.ResolveAsync(instance, ct);
            log?.Invoke("校验游戏文件…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await EnsureFilesFastAsync(request.GameDir, resolved, jarPath, clientSha, clientSize, log, ct);
            log?.Invoke($"文件补全完成，用时 {sw.Elapsed.TotalSeconds:F1}s");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log?.Invoke($"文件校验失败：{ex.Message}");
            Log.Warn("Install", $"游戏文件预校验失败：{ex.Message}");
        }

        log?.Invoke($"安装完成，总用时 {totalSw.Elapsed.TotalSeconds:F1}s");
        return await CreateNamedVariantAsync(request, entry.Id, log, ct);
    }

    /// <summary>
    /// 版本文件补全（libraries + 资源对象 + 客户端 jar）。
    ///
    /// 与旧的串行补全相比：
    ///   * libraries / assets 各作为「一个任务」并发下发，32 路并发，不再每 500 个文件 await 一轮；
    ///   * 已存在的文件先按大小筛掉（毫秒级 stat），大小对得上就不开连接，更不做全量哈希；
    ///   * 单个大文件（客户端 jar）走分片并发，小文件走单流，由 FastHttp 自动判断；
    ///   * 补全失败会明确抛出并计数，不会静默吞掉。
    /// </summary>
    private async Task EnsureFilesFastAsync(string gameDir, ResolvedVersion resolved, string? clientJarPath,
        string? clientSha, long clientSize, Action<string>? log, CancellationToken ct)
    {
        // 1.6 之前的 legacy 资源需要生成 virtual 目录，交给原实现处理
        if (resolved.AssetIndex?.Id is "legacy" or "pre-1.6" or "pre_1.6")
        {
            var inst = new McInstance { Name = resolved.Id, GameDir = gameDir };
            await _app.Launch.EnsureGameFilesAsync(inst, resolved, gameDir, ct);
            return;
        }

        var task = _app.Download.CreateTask($"补全游戏文件：{resolved.Id}");
        task.MaxConcurrency = 32;

        if (clientJarPath is not null &&
            (!File.Exists(clientJarPath) || (clientSize > 0 && new FileInfo(clientJarPath).Length != clientSize)))
        {
            var info = resolved.ClientDownloads is not null && resolved.ClientDownloads.TryGetValue("client", out var c) ? c : null;
            if (info?.Url is { Length: > 0 })
                task.Items.Add(new DownloadItem
                {
                    Url = info.Url, Dest = clientJarPath, DisplayName = Path.GetFileName(clientJarPath),
                    Sha1 = clientSha, ExpectedSize = clientSize > 0 ? clientSize : null,
                });
        }

        if (resolved.AssetIndex is { Id.Length: > 0, Url.Length: > 0 } index)
        {
            var indexDest = Path.Combine(gameDir, "assets", "indexes", index.Id + ".json");
            if (!File.Exists(indexDest))
                task.Items.Add(new DownloadItem
                {
                    Url = index.Url!, Dest = indexDest, DisplayName = $"资源索引 {index.Id}", Sha1 = index.Sha1,
                    ExpectedSize = index.Size > 0 ? index.Size : null,
                });
        }

        var libsMissing = 0;
        var libsSkipped = 0;
        foreach (var lib in resolved.Libraries)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryLibraryDownload(gameDir, lib, out var path, out var url, out var sha, out var size)) continue;
            if (File.Exists(path))
            {
                // 快速跳过：大小能对上就认为完整，不在安装阶段做全量 SHA1（几千个小文件会拖慢几十秒）
                var len = 0L;
                try { len = new FileInfo(path).Length; } catch { }
                if (size <= 0 || len == size) { libsSkipped++; continue; }
            }
            if (string.IsNullOrEmpty(url)) continue;
            task.Items.Add(new DownloadItem
            {
                Url = url, Dest = path, DisplayName = "libraries/" + Path.GetFileName(path),
                Sha1 = sha, ExpectedSize = size > 0 ? size : null,
            });
            libsMissing++;
        }

        if (task.Items.Count > 0)
        {
            LaunchService.DedupeByDest(task);
            Log.Info("Install", $"补全 {task.Items.Count} 个文件（库缺失 {libsMissing}，已跳过 {libsSkipped}），32 路并发");
            await _app.Downloads.RunWithRetryAsync(_app.Download, task, retries: 2, log);
            if (task.State == DownloadState.Failed)
                throw new IOException(task.Error ?? "部分文件下载失败");
        }
        else
        {
            Log.Info("Install", $"版本文件已齐全，跳过 {libsSkipped} 个库文件");
        }

        // 资源对象：一次性并发下发，缺多少下多少
        if (resolved.AssetIndex?.Id is { Length: > 0 } indexId)
        {
            var indexFile = Path.Combine(gameDir, "assets", "indexes", indexId + ".json");
            if (!File.Exists(indexFile)) return;

            var missing = await CollectMissingAssetsAsync(indexFile, gameDir, ct);
            if (missing.Count == 0)
            {
                log?.Invoke("游戏资源已齐全，跳过下载");
                return;
            }

            log?.Invoke($"下载 {missing.Count} 个游戏资源…");
            var at = _app.Download.CreateTask($"下载游戏资源（{missing.Count} 个）");
            at.MaxConcurrency = 32;
            foreach (var m in missing)
                at.Items.Add(new DownloadItem
                {
                    Url = $"https://resources.download.minecraft.net/{m.Hash[..2]}/{m.Hash}",
                    Dest = Path.Combine(gameDir, "assets", "objects", m.Hash[..2], m.Hash),
                    DisplayName = m.Hash[..8], Sha1 = m.Hash, ExpectedSize = m.Size,
                });

            await _app.Downloads.RunWithRetryAsync(_app.Download, at, retries: 2, log);
            var failed = at.Items.Count(i => i.State is DownloadState.Failed or DownloadState.Cancelled);
            if (failed > 0)
                throw new IOException($"{failed} 个游戏资源文件下载失败，可在「设置 → 下载」换源后重试");
        }
    }

    private sealed record MissingAsset(string Hash, long Size);

    private static async Task<List<MissingAsset>> CollectMissingAssetsAsync(string indexFile, string gameDir, CancellationToken ct)
    {
        AssetIndexFile? index;
        try
        {
            await using var fs = File.OpenRead(indexFile);
            index = await System.Text.Json.JsonSerializer.DeserializeAsync<AssetIndexFile>(fs, Json.Options, ct);
        }
        catch { return new(); }
        if (index?.Objects is null) return new();

        var objectsDir = Path.Combine(gameDir, "assets", "objects");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<MissingAsset>();
        foreach (var (_, obj) in index.Objects)
        {
            if (obj.Hash.Length < 2) continue;
            if (!seen.Add(obj.Hash)) continue;      // 多个别名指向同一个对象，只下一次
            var dest = Path.Combine(objectsDir, obj.Hash[..2], obj.Hash);
            if (File.Exists(dest))
            {
                try { if (new FileInfo(dest).Length == obj.Size) continue; } catch { }
            }
            missing.Add(new MissingAsset(obj.Hash, obj.Size));
        }
        return missing;
    }

    /// <summary>库条目 → 本地路径与下载信息（含 natives 分类器）。</summary>
    private static bool TryLibraryDownload(string gameDir, MinecraftLibrary lib, out string path,
        out string? url, out string? sha, out long size)
    {
        path = ""; url = null; sha = null; size = 0;

        string? local;
        if (lib.Downloads?.Artifact?.Path is { Length: > 0 } p)
            local = Path.Combine(gameDir, "libraries", p.Replace('/', Path.DirectorySeparatorChar));
        else if (lib.Downloads?.Classifiers is not null && lib.Natives is not null &&
                 lib.Natives.TryGetValue(GameService.PlatformName, out var key) &&
                 lib.Downloads.Classifiers.TryGetValue(key, out var nativeCls) && nativeCls.Path is { Length: > 0 })
            local = Path.Combine(gameDir, "libraries", nativeCls.Path.Replace('/', Path.DirectorySeparatorChar));
        else
        {
            var parts = lib.Name.Split(':');
            if (parts.Length < 3) return false;
            var classifier = parts.Length > 3 ? parts[3] : null;
            var ext = parts.Length > 4 ? parts[4] : "jar";
            var file = classifier is null ? $"{parts[1]}-{parts[2]}.{ext}" : $"{parts[1]}-{parts[2]}-{classifier}.{ext}";
            local = Path.Combine(gameDir, "libraries", parts[0].Replace('.', '/'), parts[1], parts[2], file);
        }
        if (string.IsNullOrEmpty(local)) return false;
        path = local;

        if (lib.Natives is not null && lib.Downloads?.Classifiers is not null &&
            lib.Natives.TryGetValue(GameService.PlatformName, out var nk) &&
            lib.Downloads.Classifiers.TryGetValue(nk, out var cls))
        {
            url = cls.Url; sha = cls.Sha1; size = cls.Size;
            return !string.IsNullOrEmpty(url);
        }
        var art = lib.Downloads?.Artifact;
        if (art is null) return false;
        url = art.Url; sha = art.Sha1; size = art.Size;
        return !string.IsNullOrEmpty(url);
    }

    /// <summary>
    /// 原版装完后如果用户指定了自定义实例名，就在 versions/&lt;自定义名&gt;/ 下生成一个「瘦版本 JSON」：
    /// 只声明 id 与 inheritsFrom，jar 与依赖全部继承基版本。
    /// 这样同一个游戏版本可以并存多个互不干扰的实例（不同模组组合），而不是共用一个目录。
    /// </summary>
    private static Task<string> CreateNamedVariantAsync(InstallRequest request, string baseId, Action<string>? log, CancellationToken ct) =>
        CreateVariantAsync(request.GameDir, baseId, request.CustomName, log, ct);

    /// <summary>基于已有版本生成一个「瘦版本」实例目录（forge / neoforge 这类安装器自带名字的版本也能用）。</summary>
    public static async Task<string> CreateVariantAsync(string gameDir, string baseId, string? customName, Action<string>? log, CancellationToken ct)
    {
        var custom = customName?.Trim();
        if (string.IsNullOrEmpty(custom) || string.Equals(custom, baseId, StringComparison.OrdinalIgnoreCase))
            return baseId;
        if (custom.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"实例名包含非法字符：{custom}");

        var dir = Path.Combine(gameDir, "versions", custom);
        FsGuard.EnsureOrThrow(dir);
        var jsonPath = Path.Combine(dir, custom + ".json");
        if (File.Exists(jsonPath))
        {
            log?.Invoke($"实例 {custom} 已存在，沿用现有配置");
            return custom;
        }

        var thin = new Dictionary<string, object?>
        {
            ["id"] = custom,
            ["inheritsFrom"] = baseId,
            ["type"] = "release",
            ["time"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["releaseTime"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        };
        await File.WriteAllTextAsync(jsonPath, System.Text.Json.JsonSerializer.Serialize(thin,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), ct);
        log?.Invoke($"已创建独立实例 {custom}（基于 {baseId}，模组与存档互不影响）");
        return custom;
    }

    // ------------------------------------------------------------ Fabric / Quilt

    /// <summary>
    /// Fabric 安装：完全自己走官方元数据接口，不依赖任何外部安装器进程。
    ///
    /// 流程与 Fabric 官方安装器的行为一致，但只做服务端能验证的部分：
    ///   1. /v2/versions/loader/{mc}      取加载器列表，挑一个稳定版
    ///   2. /v2/versions/loader/{mc}/{loader}/profile/json
    ///      拿到一份「带 inheritsFrom 的瘦版本 JSON」，里面已经写好 mainClass、libraries 与启动参数
    ///   3. 该 JSON 直接落到 versions/{id}/{id}.json
    ///   4. 确保被继承的原版版本已完整装好（jar + libraries + assets）
    ///
    /// 这样即使 meta 接口只返回 unstable 版本、或者用户选的加载器没有 stable 标记，也能装下去。
    /// </summary>
    private async Task<string> InstallFabricAsync(InstallRequest request, Action<string>? log, CancellationToken ct)
    {
        log?.Invoke("获取 Fabric 加载器列表…");
        var loadersJson = await _app.Download.GetStringAsync(
            $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(request.McVersion)}", ct);

        var candidates = new List<(string Version, bool Stable)>();
        using (var loadersDoc = System.Text.Json.JsonDocument.Parse(loadersJson))
        {
            if (loadersDoc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array ||
                loadersDoc.RootElement.GetArrayLength() == 0)
                throw new InvalidOperationException($"Fabric 没有支持 {request.McVersion} 的加载器版本");

            foreach (var entry in loadersDoc.RootElement.EnumerateArray())
            {
                if (!entry.TryGetProperty("loader", out var loader)) continue;
                var ver = loader.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (string.IsNullOrWhiteSpace(ver)) continue;
                var stable = loader.TryGetProperty("stable", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.True;
                candidates.Add((ver!, stable));
            }
        }
        if (candidates.Count == 0) throw new InvalidOperationException($"Fabric 没有支持 {request.McVersion} 的加载器版本");

        var wanted = request.LoaderVersion;
        string loaderVersion;
        if (!string.IsNullOrWhiteSpace(wanted) && wanted != "latest")
        {
            loaderVersion = candidates.Any(c => c.Version == wanted)
                ? wanted!
                : throw new InvalidOperationException($"Fabric 加载器 {wanted} 不支持 {request.McVersion}");
            log?.Invoke($"使用指定加载器 {loaderVersion}");
        }
        else
        {
            loaderVersion = candidates.FirstOrDefault(c => c.Stable).Version
                            ?? candidates[0].Version;
            log?.Invoke($"选择最新稳定加载器 {loaderVersion}");
        }

        log?.Invoke("拉取 Fabric 版本描述…");
        var profileJson = await _app.Download.GetStringAsync(
            $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(request.McVersion)}" +
            $"/{Uri.EscapeDataString(loaderVersion)}/profile/json", ct);

        // 落盘前先校验：这份 JSON 必须有 mainClass 与 libraries，否则写进去也启动不了
        using (var check = System.Text.Json.JsonDocument.Parse(profileJson))
        {
            var root = check.RootElement;
            if (!root.TryGetProperty("mainClass", out var mcEl) || string.IsNullOrWhiteSpace(mcEl.GetString()))
                throw new InvalidDataException("Fabric 返回的版本描述缺少 mainClass，已中止安装（未写入任何文件）");
            if (!root.TryGetProperty("libraries", out var libsEl) ||
                libsEl.ValueKind != System.Text.Json.JsonValueKind.Array || libsEl.GetArrayLength() == 0)
                throw new InvalidDataException("Fabric 返回的版本描述缺少 libraries，已中止安装（未写入任何文件）");
        }

        var defaultId = $"fabric-loader-{loaderVersion}-{request.McVersion}";
        var id = string.IsNullOrWhiteSpace(request.CustomName) ? defaultId : request.CustomName!.Trim();
        var dir = Path.Combine(request.GameDir, "versions", id);
        FsGuard.EnsureOrThrow(dir);

        // 自定义实例名时把 profile 里的 id 一起改掉，否则游戏里显示的版本名会对不上
        var finalJson = id == defaultId ? profileJson : RetitleProfileJson(profileJson, id);
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), finalJson, ct);
        log?.Invoke($"已写入 Fabric 版本 {id}（加载器 {loaderVersion}）");

        // 被继承的原版必须完整，否则 Fabric 起不来；这里在写完之后补，避免原版装失败时留下半成品
        await EnsureInheritedBaseAsync(request.GameDir, request.McVersion, log, ct);
        return id;
    }

    /// <summary>Quilt 安装：与 Fabric 同构，走 Quilt 官方 meta v3。</summary>
    private async Task<string> InstallQuiltAsync(InstallRequest request, Action<string>? log, CancellationToken ct)
    {
        log?.Invoke("获取 Quilt 加载器列表…");
        var loaderJson = await _app.Download.GetStringAsync("https://meta.quiltmc.org/v3/versions/loader", ct);

        var versions = new List<string>();
        using (var doc = System.Text.Json.JsonDocument.Parse(loaderJson))
        {
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    // Quilt 的条目形如 {"separator":"...","build":1,"maven":"...","version":"0.27.0"}
                    var ver = entry.TryGetProperty("version", out var v) ? v.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(ver)) versions.Add(ver!);
                }
            }
        }
        if (versions.Count == 0) throw new InvalidOperationException("无法获取 Quilt 加载器列表（meta.quiltmc.org 无响应）");

        var wanted = request.LoaderVersion;
        var loaderVersion = string.IsNullOrWhiteSpace(wanted) || wanted == "latest"
            ? PickHighestVersion(versions)
            : wanted!;
        log?.Invoke($"选择 Quilt 加载器 {loaderVersion}");

        log?.Invoke("拉取 Quilt 版本描述…");
        var profile = await _app.Download.GetStringAsync(
            $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(request.McVersion)}" +
            $"/{Uri.EscapeDataString(loaderVersion)}/profile/json", ct);

        using (var check = System.Text.Json.JsonDocument.Parse(profile))
        {
            var root = check.RootElement;
            if (!root.TryGetProperty("mainClass", out var mcEl) || string.IsNullOrWhiteSpace(mcEl.GetString()))
                throw new InvalidDataException("Quilt 返回的版本描述缺少 mainClass，已中止安装（未写入任何文件）");
            if (!root.TryGetProperty("libraries", out var libsEl) ||
                libsEl.ValueKind != System.Text.Json.JsonValueKind.Array || libsEl.GetArrayLength() == 0)
                throw new InvalidDataException("Quilt 返回的版本描述缺少 libraries，已中止安装（未写入任何文件）");
        }

        var defaultId = $"quilt-loader-{loaderVersion}-{request.McVersion}";
        var id = string.IsNullOrWhiteSpace(request.CustomName) ? defaultId : request.CustomName!.Trim();
        var dir = Path.Combine(request.GameDir, "versions", id);
        FsGuard.EnsureOrThrow(dir);

        var finalJson = id == defaultId ? profile : RetitleProfileJson(profile, id);
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), finalJson, ct);
        log?.Invoke($"已写入 Quilt 版本 {id}（加载器 {loaderVersion}）");

        await EnsureInheritedBaseAsync(request.GameDir, request.McVersion, log, ct);
        return id;
    }

    /// <summary>把 profile JSON 的 id 换成自定义实例名，其余字段原样保留。</summary>
    private static string RetitleProfileJson(string json, string newId)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (node is System.Text.Json.Nodes.JsonObject obj) obj["id"] = newId;
            return node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? json;
        }
        catch
        {
            return json;
        }
    }

    /// <summary>从一堆版本号里挑最大的（按数字段比较，避免 0.9 vs 0.27 的字典序陷阱）。</summary>
    private static string PickHighestVersion(IEnumerable<string> versions)
    {
        var best = "";
        var bestParts = Array.Empty<int>();
        foreach (var v in versions)
        {
            var core = v.Split('-', '+')[0];
            var parts = core.Split('.')
                .Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out var n) ? n : 0)
                .ToArray();
            if (CompareParts(parts, bestParts) > 0)
            {
                best = v;
                bestParts = parts;
            }
        }
        return string.IsNullOrEmpty(best) ? versions.First() : best;
    }

    private static int CompareParts(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>确保被继承的原版版本存在且文件完整；已装好则直接跳过（不重复下载）。</summary>
    private async Task EnsureInheritedBaseAsync(string gameDir, string mcVersion, Action<string>? log, CancellationToken ct)
    {
        var baseJson = Path.Combine(gameDir, "versions", mcVersion, mcVersion + ".json");
        if (!File.Exists(baseJson))
        {
            log?.Invoke($"补齐被继承的原版版本 {mcVersion}…");
            await InstallVanillaAsync(new InstallRequest { GameDir = gameDir, McVersion = mcVersion }, log, ct);
            return;
        }

        // JSON 在但 jar 不在（用户手删过 / 装的时候断了）：也补一遍
        var baseJar = Path.Combine(gameDir, "versions", mcVersion, mcVersion + ".jar");
        if (!File.Exists(baseJar))
        {
            log?.Invoke($"原版 {mcVersion} 缺少客户端 jar，正在补齐…");
            await InstallVanillaAsync(new InstallRequest { GameDir = gameDir, McVersion = mcVersion }, log, ct);
        }
        else
        {
            log?.Invoke($"原版基座 {mcVersion} 已就绪，跳过重复下载");
        }
    }

    // ------------------------------------------------------------ Forge / NeoForge

    private async Task<string> InstallForgeAsync(InstallRequest request, string kind, Action<string>? log, CancellationToken ct)
    {
        string url;
        string loaderVersion = request.LoaderVersion ?? "latest";
        if (kind == "neoforge")
        {
            var xml = await _app.Download.GetStringAsync("https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml", ct);
            var all = System.Text.RegularExpressions.Regex.Matches(xml, "<version>([^<]+)</version>").Select(m => m.Groups[1].Value).ToList();
            // NeoForge 的版本号是把游戏版本前面的 "1." 去掉：1.20.6 → 20.6.x，1.21.11 → 21.11.x。
            // 以前只判断了 1.21，1.20.x 会拿完整版本号去匹配，永远找不到。
            var prefix = request.McVersion.StartsWith("1.", StringComparison.Ordinal) ? request.McVersion[2..] : request.McVersion;
            if (loaderVersion == "latest")
                loaderVersion = all.LastOrDefault(v => v.StartsWith(prefix + ".", StringComparison.Ordinal))
                                ?? throw new InvalidOperationException($"找不到适配 {request.McVersion} 的 NeoForge");
            url = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
        }
        else
        {
            var promos = await _app.Download.GetStringAsync("https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json", ct);
            using var doc = System.Text.Json.JsonDocument.Parse(promos);
            var promosEl = doc.RootElement.GetProperty("promos");
            if (loaderVersion == "latest")
            {
                if (promosEl.TryGetProperty(request.McVersion + "-recommended", out var rec)) loaderVersion = rec.GetString()!;
                else if (promosEl.TryGetProperty(request.McVersion + "-latest", out var lat)) loaderVersion = lat.GetString()!;
                else throw new InvalidOperationException($"找不到适配 {request.McVersion} 的 Forge");
            }
            url = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{request.McVersion}-{loaderVersion}/forge-{request.McVersion}-{loaderVersion}-installer.jar";
        }

        log?.Invoke($"下载安装器：{Path.GetFileName(url)}");
        var installerName = Path.GetFileName(url);
        var cacheDir = Paths.EnsureDir(Path.Combine(Paths.CacheDir, "installers"));
        var installerPath = Path.Combine(cacheDir, installerName);
        if (!File.Exists(installerPath))
            await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
            {
                Url = url, Dest = installerPath, DisplayName = installerName
            }, $"下载 {kind} 安装器 {loaderVersion}");

        if (!Directory.Exists(Path.Combine(request.GameDir, "versions", request.McVersion)))
            await InstallVanillaAsync(new InstallRequest { GameDir = request.GameDir, McVersion = request.McVersion }, log, ct);

        // Forge / NeoForge 官方安装器硬性要求目标目录里有 launcher_profiles.json，
        // 否则直接以 “There is no launcher_profiles.json” 退出——全新便携目录必然踩到。
        EnsureLauncherProfiles(request.GameDir);

        var java = JavaService.Select(await _app.Java.DiscoverAsync(), 17)
                   ?? throw new InvalidOperationException($"{kind} 安装需要 Java 17 或更高版本，请先在设置中安装 / 指定 Java。");

        log?.Invoke($"运行安装器（Java {java.Major}，可能需要几分钟）…");
        var rp = ProcessLauncher.StartJava(java.Path, new[] { "-jar", installerPath, "--installClient", request.GameDir }, request.GameDir, log);
        var exitCode = await WaitInstallerAsync(rp, ct);
        ct.ThrowIfCancellationRequested();
        log?.Invoke($"安装器退出码：{exitCode}");
        if (exitCode != 0) throw new InvalidOperationException($"{kind} 安装器返回 {exitCode}，请查看上方输出");

        var expected = kind == "neoforge"
            ? $"neoforge-{loaderVersion}"
            : $"forge-{request.McVersion}-{loaderVersion}";
        var versionsDir = Path.Combine(request.GameDir, "versions");
        var found = Directory.Exists(versionsDir)
            ? Directory.EnumerateDirectories(versionsDir).Select(Path.GetFileName)
                .FirstOrDefault(n => n is not null && n.Contains(loaderVersion) && (kind == "neoforge" ? n.StartsWith("neoforge", StringComparison.OrdinalIgnoreCase) : n.StartsWith("forge", StringComparison.OrdinalIgnoreCase)))
            : null;
        log?.Invoke($"安装完成：{found ?? expected}");
        return found ?? expected;
    }

    /// <summary>等安装器进程退出；用户点取消时真的把子进程杀掉，而不是让它继续在后台写盘。</summary>
    private static async Task<int> WaitInstallerAsync(ProcessLauncher.RunningProcess rp, CancellationToken ct)
    {
        try
        {
            await rp.Process.WaitForExitAsync(ct).ConfigureAwait(false);
            return rp.Process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            // 老写法 Task.Run(() => WaitForExit()) 的取消令牌根本不生效：委托已经阻塞在
            // WaitForExit 里，取消只能让 await 提前返回，安装器还在跑，之后还会被当成成功。
            try { rp.Kill(); } catch { }
            throw;
        }
    }

    /// <summary>Forge / NeoForge 安装器要求目标目录存在 launcher_profiles.json，缺了就补一个最小文件。</summary>
    private static void EnsureLauncherProfiles(string gameDir)
    {
        try
        {
            Directory.CreateDirectory(gameDir);
            var path = Path.Combine(gameDir, "launcher_profiles.json");
            if (!File.Exists(path))
                File.WriteAllText(path, "{\"profiles\":{},\"settings\":{},\"version\":3}");
        }
        catch (Exception ex)
        {
            Log.Warn("Install", "创建 launcher_profiles.json 失败：" + ex.Message);
        }
    }

    // ------------------------------------------------------------ OptiFine

    private async Task<string> InstallOptifineAsync(InstallRequest request, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.LoaderVersion))
            throw new InvalidOperationException("OptiFine 需要提供安装包下载地址或本地路径");
        var source = request.LoaderVersion!;
        var installerPath = source;
        if (source.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var cacheDir = Paths.EnsureDir(Path.Combine(Paths.CacheDir, "installers"));
            installerPath = Path.Combine(cacheDir, Path.GetFileName(new Uri(source).AbsolutePath));
            if (!File.Exists(installerPath))
                await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem { Url = source, Dest = installerPath, DisplayName = "OptiFine 安装器" }, "下载 OptiFine 安装器");
        }
        if (!File.Exists(installerPath)) throw new FileNotFoundException("找不到 OptiFine 安装包", installerPath);

        var java = JavaService.Select(await _app.Java.DiscoverAsync(), 8)
                   ?? throw new InvalidOperationException("需要 Java 8 或更高版本");
        var rp = ProcessLauncher.StartJava(java.Path, new[] { "-jar", installerPath }, request.GameDir, log);
        var code = await WaitInstallerAsync(rp, ct);
        ct.ThrowIfCancellationRequested();
        log?.Invoke($"OptiFine 安装器退出码：{code}");
        if (code != 0) throw new InvalidOperationException($"OptiFine 安装器返回 {code}，请查看上方输出");

        // 安装器自己会生成 1.21.11-OptiFine_HD_U_J1 这样的版本目录。
        // 以前这里硬编码返回 "optifine"，调用方按这个名字去 versions/ 里找不到实例，
        // 整合包和实例创建都会失败（还看不出版本到底装没装成）。
        var versionsDir = Path.Combine(request.GameDir, "versions");
        var found = Directory.Exists(versionsDir)
            ? Directory.EnumerateDirectories(versionsDir).Select(Path.GetFileName)
                .FirstOrDefault(n => n is not null
                    && n.StartsWith(request.McVersion + "-", StringComparison.OrdinalIgnoreCase)
                    && n.Contains("OptiFine", StringComparison.OrdinalIgnoreCase))
            : null;
        if (found is null)
            throw new InvalidOperationException("OptiFine 安装器没有生成版本目录，请检查安装日志");
        log?.Invoke($"安装完成：{found}");
        return found;
    }

    // ------------------------------------------------------------ 列表数据

    public async Task<List<string>> GetFabricLoaderVersionsAsync(string mcVersion, CancellationToken ct = default)
    {
        var json = await _app.Download.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}", ct);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("loader").GetProperty("version").GetString() ?? "")
            .Where(v => v.Length > 0).ToList();
    }

    /// <summary>Quilt 加载器版本列表（供创建实例对话框下拉用）。</summary>
    public async Task<List<string>> GetQuiltLoaderVersionsAsync(CancellationToken ct = default)
    {
        var json = await _app.Download.GetStringAsync("https://meta.quiltmc.org/v3/versions/loader", ct);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => e.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "")
            .Where(v => v.Length > 0)
            .ToList();
    }

    /// <summary>该游戏版本在 Fabric 元数据里是否存在（用来提前判断「不支持」而不是等安装失败）。</summary>
    public async Task<bool> FabricSupportsAsync(string mcVersion, CancellationToken ct = default)
    {
        try
        {
            var json = await _app.Download.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}", ct, 1);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0;
        }
        catch { return false; }
    }

    public async Task<List<string>> GetGameVersionsAsync(CancellationToken ct = default)
    {
        var manifest = await _app.Game.LoadManifestAsync(false, ct);
        return manifest.Versions?.Select(v => v.Id).ToList() ?? new List<string>();
    }
}
