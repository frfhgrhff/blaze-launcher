using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.Services;

/// <summary>Modrinth 资源搜索与安装（公开 API，无需 Key）。用于「探索」页。</summary>
public sealed class ModrinthService
{
    /// <summary>
    /// JSON 接口复用下载用的 HttpClient：同一个连接池、同一套 IPv4 优先的拨号逻辑。
    /// 以前这里单独 new HttpClient，默认会先试 IPv6，在没有 IPv6 路由的网络上
    /// 一次 API 就要卡满 45 秒超时，安装第一步就直接失败。
    /// </summary>
    private static readonly HttpClient Http = DownloadService.Http;

    /// <summary>
    /// JSON 请求单独限时 30 秒：共享 HttpClient 是「无限超时」的（大文件下载要靠它），
    /// API 调用必须自己掐表，否则一个不回包的节点会把安装流程永远挂住。
    /// </summary>
    private static async Task<string> GetJsonAsync(string url, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Http.GetAsync(url, attempt.Token);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(attempt.Token);
    }

    public sealed class Hit
    {
        public string Id { get; set; } = "";
        public string Slug { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string? IconUrl { get; set; }
        public string Author { get; set; } = "";
        public long Downloads { get; set; }
        public string ProjectType { get; set; } = "mod";
        public List<string> Categories { get; set; } = new();

        /// <summary>资源声明支持的游戏版本（搜索接口的 versions 字段，按适配度排序）。</summary>
        public List<string> Versions { get; set; } = new();
    }

    public static string TypeName(string projectType) => projectType switch
    {
        "resourcepack" => "资源包",
        "shader" => "光影",
        "modpack" => "整合包",
        _ => "模组"
    };

    public static string TargetDir(McInstance instance, string projectType) => projectType switch
    {
        "resourcepack" => Path.Combine(instance.ContentRoot, "resourcepacks"),
        "shader" => Path.Combine(instance.ContentRoot, "shaderpacks"),
        "world" => Path.Combine(instance.ContentRoot, "saves"),
        "schematic" => Path.Combine(instance.ContentRoot, "schematics"),
        "datapack" => Path.Combine(instance.ContentRoot, "datapacks"),
        _ => Path.Combine(instance.ContentRoot, "mods")
    };

    public async Task<List<Hit>> SearchAsync(string query, string projectType, string? loader, string? gameVersion,
        int limit = 24, int offset = 0, string sort = "relevance", CancellationToken ct = default)
    {
        var facets = new List<string> { $"[\"project_type:{projectType}\"]" };
        var facetLoader = NormLoader(loader);
        if (!string.IsNullOrEmpty(facetLoader) && projectType == "mod")
            facets.Add($"[\"categories:{facetLoader}\"]");
        if (!string.IsNullOrEmpty(gameVersion))
            facets.Add($"[\"versions:{gameVersion}\"]");
        var facetsJson = "[" + string.Join(",", facets) + "]";

        var index = sort switch
        {
            "downloads" => "downloads",
            "newest" => "newest",
            "updated" => "updated",
            "follows" => "follows",
            _ => "relevance",
        };

        var url = "https://api.modrinth.com/v2/search" +
                  $"?query={Uri.EscapeDataString(query ?? "")}" +
                  $"&limit={Math.Clamp(limit, 1, 100)}" +
                  $"&offset={Math.Max(0, offset)}" +
                  $"&index={index}" +
                  $"&facets={Uri.EscapeDataString(facetsJson)}";

        var json = await GetJsonAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var result = new List<Hit>();
        if (!doc.RootElement.TryGetProperty("hits", out var hits)) return result;

        foreach (var item in hits.EnumerateArray())
        {
            var hit = new Hit
            {
                Id = item.TryGetProperty("project_id", out var pid) ? pid.GetString() ?? "" : "",
                Slug = item.TryGetProperty("slug", out var slug) ? slug.GetString() ?? "" : "",
                Title = item.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
                Description = item.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
                IconUrl = item.TryGetProperty("icon_url", out var icon) ? icon.GetString() : null,
                Author = item.TryGetProperty("author", out var author) ? author.GetString() ?? "" : "",
                ProjectType = projectType,
            };
            if (item.TryGetProperty("downloads", out var dl) && dl.TryGetInt64(out var n)) hit.Downloads = n;
            if (item.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
                hit.Categories = cats.EnumerateArray().Select(c => c.GetString() ?? "").Where(c => c.Length > 0).ToList();
            if (item.TryGetProperty("versions", out var vers) && vers.ValueKind == JsonValueKind.Array)
                hit.Versions = vers.EnumerateArray().Select(c => c.GetString() ?? "").Where(c => c.Length > 0).ToList();
            if (hit.Id.Length > 0) result.Add(hit);
        }
        return result;
    }

    /// <summary>
    /// Modrinth 的 loader 标识全是小写（fabric / quilt / forge / neoforge），
    /// 而实例里存的是 "Fabric" / "NeoForge" 这种展示名。直接拼进查询会一条都搜不到，
    /// 所以统一在这里归一化。
    /// </summary>
    public static string NormLoader(string? loader) => loader?.Trim().ToLowerInvariant() switch
    {
        "fabric" => "fabric",
        "quilt" => "quilt",
        "forge" => "forge",
        "neoforge" => "neoforge",
        "optifine" => "optifine",
        "liteloader" => "liteloader",
        "rift" => "rift",
        _ => "",
    };

    /// <summary>找到匹配加载器 / 游戏版本的最新文件，并加入下载任务中心。</summary>
    public async Task<bool> InstallAsync(AppServices app, Hit hit, McInstance instance, string? loader, string? gameVersion,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        var normLoader = NormLoader(loader);
        if (!string.IsNullOrEmpty(normLoader) && hit.ProjectType == "mod")
            query.Add($"loaders={Uri.EscapeDataString($"[\"{normLoader}\"]")}");
        if (!string.IsNullOrEmpty(gameVersion) && hit.ProjectType != "shader")
            query.Add($"game_versions={Uri.EscapeDataString($"[\"{gameVersion}\"]")}");

        var url = $"https://api.modrinth.com/v2/project/{hit.Id}/version";
        if (query.Count > 0) url += "?" + string.Join("&", query);

        log?.Invoke($"查询 {hit.Title} 的可用版本…");
        var file = await ResolveFileAsync(url, hit, loader, gameVersion, log, ct);
        if (file is null) return false;

        var dir = TargetDir(instance, hit.ProjectType);
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, file.FileName);
        log?.Invoke($"下载 {file.FileName}…");

        await app.Downloads.DownloadSingleAsync(app.Download, new DownloadItem
        {
            Url = file.Url,
            Dest = dest,
            DisplayName = file.FileName,
            Sha1 = file.Sha1,
            ExpectedSize = file.Size > 0 ? file.Size : null,
            Category = TypeName(hit.ProjectType),
        }, $"安装 {hit.Title}");

        var ok = File.Exists(dest);
        log?.Invoke(ok ? $"已安装到 {dir}" : "下载未完成");

        // 记下「这个文件属于哪个项目、哪个版本」，之后「更新资源」才能精确比对，
        // 不用去猜一个 jar 是从哪来的。
        if (ok)
        {
            app.Updater.Remember(instance, new ResourceUpdater.InstalledRecord
            {
                FileName = file.FileName,
                Kind = NormKind(hit.ProjectType),
                ProjectId = string.IsNullOrEmpty(hit.Id) ? hit.Slug : hit.Id,
                VersionId = file.VersionId,
                ProjectTitle = hit.Title,
                Source = "modrinth",
            });
        }
        return ok;
    }

    /// <summary>把项目类型收窄成清单 / 更新器认的四种。</summary>
    private static string NormKind(string projectType) => projectType switch
    {
        "resourcepack" => "resourcepack",
        "shader" => "shader",
        "datapack" => "datapack",
        _ => "mod",
    };

    private sealed record PackFile(string Url, string FileName, string? Sha1, long Size, string? VersionId = null, string? VersionLabel = null);

    /// <summary>找到项目里最新且匹配加载器 / 版本的文件；所有安装路径共用这段解析。</summary>
    private async Task<PackFile?> ResolveFileAsync(string url, Hit hit, string? loader, string? gameVersion,
        Action<string>? log, CancellationToken ct)
    {
        string json;
        try { json = await GetJsonAsync(url, ct); }
        catch (HttpRequestException ex)
        {
            log?.Invoke("查询失败：" + ex.Message);
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            log?.Invoke($"{hit.Title} 没有适用于当前实例的版本（{loader} / {gameVersion}）。");
            return null;
        }

        var version = doc.RootElement[0];
        if (!version.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array ||
            files.GetArrayLength() == 0)
        {
            log?.Invoke("没有找到可下载的文件");
            return null;
        }

        JsonElement chosen = files[0];
        foreach (var f in files.EnumerateArray())
        {
            if (f.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True)
            {
                chosen = f;
                break;
            }
        }

        var fileUrl = chosen.TryGetProperty("url", out var u) ? u.GetString() : null;
        var fileName = chosen.TryGetProperty("filename", out var f2) ? f2.GetString() : null;
        var sha1 = chosen.TryGetProperty("hashes", out var hashes) && hashes.TryGetProperty("sha1", out var s)
            ? s.GetString()
            : null;
        var size = chosen.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var l) ? l : 0;

        if (string.IsNullOrEmpty(fileUrl) || string.IsNullOrEmpty(fileName)) return null;

        var versionId = version.TryGetProperty("id", out var vid) ? vid.GetString() : null;
        var versionLabel = version.TryGetProperty("version_number", out var vnum) ? vnum.GetString() : versionId;
        return new PackFile(fileUrl!, fileName!, sha1, size, versionId, versionLabel);
    }

    /// <summary>整合包：先把 .mrpack 下到缓存，再交给 ModpackInstaller 建实例并铺文件。</summary>
    public async Task<(bool Ok, string Message)> InstallModpackAsync(AppServices app, Hit hit, string? gameVersion,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var url = $"https://api.modrinth.com/v2/project/{hit.Id}/version";
        if (!string.IsNullOrEmpty(gameVersion))
            url += $"?game_versions={Uri.EscapeDataString($"[\"{gameVersion}\"]")}";

        log?.Invoke($"查询 {hit.Title} 的整合包版本…");
        var file = await ResolveFileAsync(url, hit, null, gameVersion, log, ct);
        if (file is null) return (false, $"{hit.Title} 没有可用的整合包文件");

        var dir = Path.Combine(Paths.CacheDir, "packs");
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, file.FileName);

        log?.Invoke($"下载 {file.FileName}…");
        await app.Downloads.DownloadSingleAsync(app.Download, new DownloadItem
        {
            Url = file.Url,
            Dest = dest,
            DisplayName = file.FileName,
            Sha1 = file.Sha1,
            ExpectedSize = file.Size > 0 ? file.Size : null,
            Category = "整合包",
        }, $"下载 {hit.Title}");

        if (!File.Exists(dest)) return (false, "整合包下载未完成");

        try
        {
            var result = file.FileName.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
                ? await app.Modpacks.InstallMrpackAsync(dest, log, ct)
                : await app.Modpacks.InstallCursePackAsync(dest, log, ct);
            return (result.Ok, result.Message);
        }
        finally
        {
            try { if (File.Exists(dest)) File.Delete(dest); } catch { }
        }
    }
}
