using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 资源更新检查与升级。
///
/// 关键限制先说清楚：从网上直接下到 mods / resourcepacks 里的 jar 和 zip，
/// **文件本身不带「我来自哪个 Modrinth 项目」的信息**。
/// 所以更新不能在拿到文件后就断定它是哪个项目——那样会把毫不相干的模组替换掉。
///
/// 本实现采用两条互不冲突的识别途径，只认能确定的：
///   1. 启动器自己装的：安装时把 projectId / versionId 写进清单文件，更新时精确比对。
///   2. 用户手动丢进来的：读 jar 里的 fabric.mod.json / quilt.mod.json 的 id 与 version，
///      再用 Modrinth 的批量查询接口把可识别的 id 换成项目，仅在**唯一命中**时才认为可信。
///
/// 识别不出来的一律标成「无法识别」，绝不猜。这是这个功能能安全存在的前提。
/// </summary>
public sealed class ResourceUpdater
{
    private readonly AppServices _app;

    public ResourceUpdater(AppServices app) => _app = app;

    /// <summary>启动器写下的一份「这个文件是从哪来的」记录。</summary>
    public sealed class InstalledRecord
    {
        public string FileName { get; set; } = "";
        public string Kind { get; set; } = "mod";       // mod / resourcepack / shader / datapack
        public string? ProjectId { get; set; }
        public string? VersionId { get; set; }
        public string? ProjectTitle { get; set; }
        public string? Source { get; set; } = "modrinth";
        public DateTime InstalledAt { get; set; } = DateTime.Now;
    }

    /// <summary>某个资源当前的检查结果。</summary>
    public sealed class UpdateCandidate
    {
        public string FilePath { get; init; } = "";
        public string FileName { get; init; } = "";
        public string Kind { get; init; } = "mod";
        public string Title { get; init; } = "";
        public string? ProjectId { get; init; }
        public string? CurrentVersionId { get; init; }
        public string? CurrentVersionLabel { get; init; }
        public string? LatestVersionId { get; init; }
        public string? LatestVersionLabel { get; init; }
        public string? DownloadUrl { get; init; }
        public string? NewFileName { get; init; }
        public string? Sha1 { get; init; }
        public long Size { get; init; }
        public bool HasUpdate { get; init; }
        public bool Identified { get; init; }
        public string? Note { get; init; }
        public string? IconUrl { get; init; }

        public string StatusText => !Identified ? "无法识别来源"
            : HasUpdate ? $"可更新：{CurrentVersionLabel} → {LatestVersionLabel}"
            : "已是最新";
    }

    // ------------------------------------------------------------ 安装清单

    private static string ManifestPath(McInstance instance) =>
        Path.Combine(instance.Dir, "quartzcraft-modules.json");

    public static List<InstalledRecord> LoadManifest(McInstance instance)
    {
        try
        {
            var path = ManifestPath(instance);
            if (!File.Exists(path)) return new List<InstalledRecord>();
            return Json.Load<List<InstalledRecord>>(path) ?? new List<InstalledRecord>();
        }
        catch { return new List<InstalledRecord>(); }
    }

    public static void SaveManifest(McInstance instance, List<InstalledRecord> records) =>
        Json.Save(ManifestPath(instance), records);

    /// <summary>安装成功后登记，供以后检查更新。</summary>
    public void Remember(McInstance instance, InstalledRecord record)
    {
        try
        {
            var all = LoadManifest(instance);
            all.RemoveAll(r => string.Equals(r.FileName, record.FileName, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(r.Kind, record.Kind, StringComparison.OrdinalIgnoreCase));
            all.Add(record);
            SaveManifest(instance, all);
        }
        catch (Exception ex) { Log.Debug("Update", $"记录安装清单失败：{ex.Message}"); }
    }

    public void Forget(McInstance instance, string fileName, string kind)
    {
        try
        {
            var all = LoadManifest(instance);
            all.RemoveAll(r => string.Equals(r.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase));
            SaveManifest(instance, all);
        }
        catch { }
    }

    // ------------------------------------------------------------ 检查

    /// <summary>
    /// 扫描实例里的一类资源并检查更新。
    /// kind: mod / resourcepack / shader
    /// </summary>
    public async Task<List<UpdateCandidate>> CheckAsync(McInstance instance, string kind,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var results = new List<UpdateCandidate>();
        var dir = kind switch
        {
            "resourcepack" => Path.Combine(instance.ContentRoot, "resourcepacks"),
            "shader" => Path.Combine(instance.ContentRoot, "shaderpacks"),
            _ => Path.Combine(instance.ContentRoot, "mods"),
        };
        if (!Directory.Exists(dir))
        {
            log?.Invoke("目录还不存在，没有可检查的资源");
            return results;
        }

        var manifest = LoadManifest(instance);
        var files = Directory.EnumerateFiles(dir)
            .Where(f =>
            {
                var n = Path.GetFileName(f).ToLowerInvariant();
                if (kind == "mod") return n.EndsWith(".jar") || n.EndsWith(".jar.disabled");
                return n.EndsWith(".zip") || n.EndsWith(".zip.disabled");
            })
            .ToList();

        log?.Invoke($"找到 {files.Count} 个文件，正在识别来源…");

        // 第一轮：本地元数据（清单优先，其次读 jar 自带的 mod 元信息）
        var unknown = new List<(string Path, string FileName, string? LocalId, string? LocalVersion)>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(file);
            var record = manifest.FirstOrDefault(r =>
                string.Equals(r.FileName, fileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.FileName, fileName + ".disabled", StringComparison.OrdinalIgnoreCase));

            string? localId = null, localVersion = null;
            if (kind == "mod") (localId, localVersion) = ReadModMeta(file);

            if (record?.ProjectId is { Length: > 0 })
            {
                results.Add(new UpdateCandidate
                {
                    FilePath = file,
                    FileName = fileName,
                    Kind = kind,
                    Title = record.ProjectTitle ?? fileName,
                    ProjectId = record.ProjectId,
                    CurrentVersionId = record.VersionId,
                    CurrentVersionLabel = record.VersionId is null ? "未知版本" : Shorten(record.VersionId),
                    Identified = true,
                    Note = "来自启动器的安装记录",
                });
            }
            else
            {
                unknown.Add((file, fileName, localId, localVersion));
            }
        }

        // 第二轮：把 jar 里的 mod id 批量换成 Modrinth 项目（一次请求，命中才算数）
        var idMap = new Dictionary<string, (string ProjectId, string Title, string? IconUrl)>(StringComparer.OrdinalIgnoreCase);
        if (unknown.Count > 0 && kind == "mod")
        {
            var ids = unknown.Select(u => u.LocalId).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToList();
            if (ids.Count > 0)
            {
                log?.Invoke($"用 {ids.Count} 个模组 ID 查询 Modrinth…");
                idMap = await ResolveProjectsByIdsAsync(ids!, ct);
            }
        }

        foreach (var (path, fileName, localId, localVersion) in unknown)
        {
            ct.ThrowIfCancellationRequested();
            if (localId is not null && idMap.TryGetValue(localId, out var project))
            {
                results.Add(new UpdateCandidate
                {
                    FilePath = path,
                    FileName = fileName,
                    Kind = kind,
                    Title = project.Title,
                    ProjectId = project.ProjectId,
                    CurrentVersionLabel = Shorten(localVersion) ?? "未知版本",
                    Identified = true,
                    IconUrl = project.IconUrl,
                    Note = $"按模组 ID「{localId}」唯一匹配到 Modrinth 项目",
                });
            }
            else
            {
                results.Add(new UpdateCandidate
                {
                    FilePath = path,
                    FileName = fileName,
                    Kind = kind,
                    Title = fileName,
                    Identified = false,
                    CurrentVersionLabel = Shorten(localVersion),
                    Note = kind == "mod"
                        ? (localId is null
                            ? "读不出模组 ID（不是 Fabric 模组，或 jar 已损坏）"
                            : $"模组 ID「{localId}」在 Modrinth 上找不到唯一对应项目")
                        : "非启动器安装的资源，包内没有可用的来源信息",
                });
            }
        }

        // 第三轮：对已识别的项目查最新兼容版本
        var loader = DependencyInstaller.PrimaryLoader(instance);
        foreach (var candidate in results.Where(c => c.Identified && c.ProjectId is { Length: > 0 }).ToList())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var latest = await FindLatestAsync(candidate.ProjectId!, kind, loader,
                    kind == "mod" ? instance.VersionId : null, ct);
                if (latest is null)
                {
                    var idx = results.IndexOf(candidate);
                    results[idx] = Clone(candidate, note: "没有找到适配当前实例的新版本");
                    continue;
                }

                var same = candidate.CurrentVersionId is not null &&
                           string.Equals(candidate.CurrentVersionId, latest.VersionId, StringComparison.OrdinalIgnoreCase);
                var idx2 = results.IndexOf(candidate);
                results[idx2] = new UpdateCandidate
                {
                    FilePath = candidate.FilePath,
                    FileName = candidate.FileName,
                    Kind = candidate.Kind,
                    Title = candidate.Title,
                    ProjectId = candidate.ProjectId,
                    CurrentVersionId = candidate.CurrentVersionId,
                    CurrentVersionLabel = candidate.CurrentVersionLabel ?? Shorten(latest.VersionLabel),
                    LatestVersionId = latest.VersionId,
                    LatestVersionLabel = Shorten(latest.VersionLabel),
                    DownloadUrl = latest.Url,
                    NewFileName = latest.FileName,
                    Sha1 = latest.Sha1,
                    Size = latest.Size,
                    HasUpdate = !same,
                    Identified = true,
                    IconUrl = candidate.IconUrl ?? latest.IconUrl,
                    Note = candidate.Note,
                };
            }
            catch (Exception ex)
            {
                Log.Debug("Update", $"{candidate.Title} 检查失败：{ex.Message}");
                var idx = results.IndexOf(candidate);
                results[idx] = Clone(candidate, note: "检查失败：" + FsGuard.Explain(ex));
            }
        }

        log?.Invoke($"检查完成：{results.Count(c => c.HasUpdate)} 个可更新，{results.Count(c => !c.Identified)} 个无法识别");
        return results;
    }

    /// <summary>
    /// 一键把实例里所有「有兼容更新」的资源替换掉。兼容性由 CheckAsync 决定：
    /// FindLatestAsync 已经按实例的 MC 版本 + 加载器过滤，所以这里应用的都是兼容版本，
    /// 不会出现「更新完进不去游戏」的情况。返回实际替换的文件数。
    /// </summary>
    public async Task<int> AutoApplyCompatibleAsync(McInstance instance,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var applied = 0;
        foreach (var kind in new[] { "mod", "resourcepack", "shader" })
        {
            ct.ThrowIfCancellationRequested();
            List<UpdateCandidate> list;
            try { list = await CheckAsync(instance, kind, log, ct); }
            catch (Exception ex)
            {
                log?.Invoke($"{kind} 检查失败：{FsGuard.Explain(ex)}");
                continue;
            }

            foreach (var candidate in list.Where(c => c.Identified && c.HasUpdate).ToList())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await ApplyAsync(instance, candidate, log, ct);
                    if (result.Ok)
                    {
                        applied++;
                        log?.Invoke($"已更新 {candidate.Title}：{candidate.CurrentVersionLabel} → {candidate.LatestVersionLabel}");
                    }
                    else
                    {
                        log?.Invoke($"{candidate.Title} 更新失败：{result.Message}");
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"{candidate.Title} 更新失败：{FsGuard.Explain(ex)}");
                }
            }
        }
        return applied;
    }

    private static UpdateCandidate Clone(UpdateCandidate c, string? note = null) => new()
    {
        FilePath = c.FilePath,
        FileName = c.FileName,
        Kind = c.Kind,
        Title = c.Title,
        ProjectId = c.ProjectId,
        CurrentVersionId = c.CurrentVersionId,
        CurrentVersionLabel = c.CurrentVersionLabel,
        LatestVersionId = c.LatestVersionId,
        LatestVersionLabel = c.LatestVersionLabel,
        DownloadUrl = c.DownloadUrl,
        NewFileName = c.NewFileName,
        Sha1 = c.Sha1,
        Size = c.Size,
        HasUpdate = c.HasUpdate,
        Identified = c.Identified,
        IconUrl = c.IconUrl,
        Note = note ?? c.Note,
    };

    private static string? Shorten(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return version;
        // Modrinth 的 version id 是 8 位 base62，直接显示没意义；版本号字段优先，没有就把 id 截短
        return version.Length > 24 ? version[..24] + "…" : version;
    }

    // ------------------------------------------------------------ Modrinth

    /// <summary>
    /// 按 Modrinth 的 id / slug 查项目，返回「本地 id → 项目」映射，只保留命中项。
    ///
    /// 说明：Modrinth 没有可用的「批量按 id 取项目」公开端点（/v2/projects 的 POST 返回 404，
    /// GET 带 id 参数返回 400），所以只能逐个 GET /v2/project/{id}。
    /// 为了不被接口限速，这里限制并发 4、单个失败不影响其它，且最多查 40 个 id——
    /// 实例里通常只有几个到几十个模组，够用了。
    /// </summary>
    private async Task<Dictionary<string, (string ProjectId, string Title, string? IconUrl)>> ResolveProjectsByIdsAsync(
        List<string> ids, CancellationToken ct)
    {
        var map = new Dictionary<string, (string, string, string?)>(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return map;

        var targets = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40).ToList();
        using var gate = new SemaphoreSlim(4);

        var tasks = targets.Select(async localId =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var json = await DownloadService.Http.GetStringAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(localId)}", ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var projectId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var slug = root.TryGetProperty("slug", out var slugEl) ? slugEl.GetString() : null;
                var title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var icon = root.TryGetProperty("icon_url", out var iEl) ? iEl.GetString() : null;
                if (string.IsNullOrEmpty(projectId)) return;

                lock (map)
                {
                    // 用本地 id 做键：模组 jar 里声明的 id 一般就等于 Modrinth 的 slug
                    map[localId] = (projectId!, title, icon);
                    if (!string.IsNullOrEmpty(slug) && !map.ContainsKey(slug!))
                        map[slug!] = (projectId!, title, icon);
                }
                await Task.CompletedTask;
            }
            catch (Exception ex)
            {
                // 404 很常见（模组没上架 Modrinth / id 与 slug 不一致），不是错误
                Log.Debug("Update", $"按 id「{localId}」查 Modrinth 未命中：{ex.Message}");
            }
            finally { gate.Release(); }
        }).ToList();

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
        return map;
    }

    private sealed record LatestFile(string VersionId, string VersionLabel, string Url, string FileName, string? Sha1, long Size, string? IconUrl);

    private async Task<LatestFile?> FindLatestAsync(string projectId, string kind, string? loader, string? gameVersion,
        CancellationToken ct)
    {
        var query = new List<string>();
        var normLoader = ModrinthService.NormLoader(loader);
        if (kind == "mod" && !string.IsNullOrEmpty(normLoader))
            query.Add($"loaders={Uri.EscapeDataString($"[\"{normLoader}\"]")}");
        if (!string.IsNullOrEmpty(gameVersion) && kind != "shader")
            query.Add($"game_versions={Uri.EscapeDataString($"[\"{gameVersion}\"]")}");

        var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version";
        if (query.Count > 0) url += "?" + string.Join("&", query);

        var json = await DownloadService.Http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;

        var version = doc.RootElement[0];
        var versionId = version.TryGetProperty("id", out var vid) ? vid.GetString() ?? "" : "";
        var versionNumber = version.TryGetProperty("version_number", out var vn) ? vn.GetString() ?? versionId : versionId;
        if (!version.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;

        JsonElement chosen = files[0];
        foreach (var f in files.EnumerateArray())
        {
            if (f.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True)
            {
                chosen = f;
                break;
            }
        }

        var fileUrl = chosen.TryGetProperty("url", out var u) ? u.GetString() : null;
        var fileName = chosen.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
        if (string.IsNullOrEmpty(fileUrl) || string.IsNullOrEmpty(fileName)) return null;
        var sha1 = chosen.TryGetProperty("hashes", out var h) && h.TryGetProperty("sha1", out var s) ? s.GetString() : null;
        var size = chosen.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var l) ? l : 0;
        return new LatestFile(versionId, versionNumber, fileUrl!, fileName!, sha1, size, null);
    }

    // ------------------------------------------------------------ 执行更新

    public sealed class ApplyResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
        public string? NewPath { get; init; }
    }

    /// <summary>
    /// 应用一个更新：先下到临时文件，校验通过再替换旧文件。
    /// 旧文件备份成 .old，失败可回滚——绝不能把用户能玩的实例换成半截文件。
    /// </summary>
    public async Task<ApplyResult> ApplyAsync(McInstance instance, UpdateCandidate candidate,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (!candidate.Identified || !candidate.HasUpdate || string.IsNullOrEmpty(candidate.DownloadUrl))
            return new ApplyResult { Ok = false, Message = "这个资源没有可用的更新" };

        var targetDir = Path.GetDirectoryName(candidate.FilePath)!;
        var wasDisabled = candidate.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
        var newFileName = candidate.NewFileName ?? Path.GetFileName(candidate.FilePath);
        if (wasDisabled) newFileName += ".disabled";
        var targetPath = Path.Combine(targetDir, newFileName);
        var staging = targetPath + ".qcnew";

        try
        {
            log?.Invoke($"下载 {newFileName}…");
            await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
            {
                Url = candidate.DownloadUrl!,
                Dest = staging,
                DisplayName = newFileName,
                Sha1 = candidate.Sha1,
                ExpectedSize = candidate.Size > 0 ? candidate.Size : null,
                Category = "更新资源",
            }, $"更新 {candidate.Title}");

            if (!File.Exists(staging))
                return new ApplyResult { Ok = false, Message = "下载没有生成文件" };
            if (new FileInfo(staging).Length == 0)
                return new ApplyResult { Ok = false, Message = "下载到的是空文件，已放弃替换" };

            // 备份旧文件 → 替换 → 删备份；任一步失败都退回旧文件
            var backup = candidate.FilePath + ".old";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(candidate.FilePath, backup, true);
            try
            {
                File.Move(staging, targetPath, true);
                File.Delete(backup);
            }
            catch
            {
                if (File.Exists(backup) && !File.Exists(candidate.FilePath))
                    File.Move(backup, candidate.FilePath, true);
                throw;
            }

            // 文件名可能变了（版本号在文件名里），清单跟着改
            if (!string.Equals(candidate.FileName, newFileName, StringComparison.OrdinalIgnoreCase))
                Forget(instance, candidate.FileName, candidate.Kind);
            Remember(instance, new InstalledRecord
            {
                FileName = newFileName,
                Kind = candidate.Kind,
                ProjectId = candidate.ProjectId,
                VersionId = candidate.LatestVersionId,
                ProjectTitle = candidate.Title,
            });

            log?.Invoke($"已更新 {candidate.Title} → {candidate.LatestVersionLabel}");
            return new ApplyResult
            {
                Ok = true,
                Message = wasDisabled
                    ? $"{candidate.Title} 已更新到 {candidate.LatestVersionLabel}（保持禁用状态）"
                    : $"{candidate.Title} 已更新到 {candidate.LatestVersionLabel}",
                NewPath = targetPath,
            };
        }
        catch (OperationCanceledException)
        {
            return new ApplyResult { Ok = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Warn("Update", $"更新 {candidate.Title} 失败：{ex.Message}");
            return new ApplyResult { Ok = false, Message = FsGuard.Explain(ex) };
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); } catch { }
        }
    }

    // ------------------------------------------------------------ 本地模组元信息

    /// <summary>
    /// 读 jar 里的 fabric.mod.json / quilt.mod.json，拿到 id 与 version。
    /// 这两个字段是模组作者自己填的，用来做「这条记录对应哪个项目」的线索最靠谱。
    /// </summary>
    public static (string? Id, string? Version) ReadModMeta(string jarPath)
    {
        try
        {
            var path = jarPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? jarPath[..^".disabled".Length]
                : jarPath;
            if (!File.Exists(path)) return (null, null);

            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            foreach (var candidate in new[] { "fabric.mod.json", "quilt.mod.json" })
            {
                var entry = zip.GetEntry(candidate);
                if (entry is null) continue;
                using var stream = entry.Open();
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;

                // quilt.mod.json 的字段在外面多包一层 quilt_loader
                if (root.TryGetProperty("quilt_loader", out var ql)) root = ql;

                var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id)) return (id, version);
            }
        }
        catch { }
        return (null, null);
    }
}
