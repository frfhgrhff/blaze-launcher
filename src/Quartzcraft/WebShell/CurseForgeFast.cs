using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>
/// CurseForge 搜索的「快速通道」。
///
/// 为什么要有它：现有的 CurseForgeService 自己 new 了一个 HttpClient（30 秒超时、
/// 没有 IPv4 优先的 ConnectCallback、没有自动解压）。在网络「通 IPv6 但 IPv6 没路由」
/// 的环境里，一次搜索会先在 IPv6 上卡到超时，实测比 Modrinth 慢一个数量级。
///
/// 这里不改动原来的 CurseForgeService（后端原样保留），只是 Web 壳这一层复用
/// 下载服务已经在用的 FastHttp（IPv4 优先、连接池、gzip/br 自动解压、HTTP/2），
/// 并加上与 Modrinth 同量级的超时与结果缓存。
/// </summary>
internal static class CurseForgeFast
{
    private const string OfficialBase = "https://api.curseforge.com/v1";
    private const string MirrorBase = "https://mod.mcimirror.top/curseforge/v1";
    private const int MinecraftGameId = 432;
    /// <summary>带本地过滤时每次向镜像要的原始条数（镜像最多 50）。</summary>
    private const int RawPageSize = 50;
    /// <summary>为了凑满一页过滤后的结果，最多向后翻的原始页数，避免一次搜索无限请求。</summary>
    private const int MaxRawPages = 8;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(3);
    private static readonly HttpClient Http = DownloadService.Http;

    private static string? Key => CurseForgeService.Key;

    private static string CachePath(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24];
        return Path.Combine(Paths.CacheDir, "cfsearch-fast", hash + ".json");
    }

    private static string? ReadCache(string url)
    {
        try
        {
            var file = CachePath(url);
            if (!File.Exists(file)) return null;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > CacheTtl) return null;
            var text = File.ReadAllText(file);
            return text.Length > 32 ? text : null;
        }
        catch { return null; }
    }

    private static void WriteCache(string url, string body)
    {
        try
        {
            var file = CachePath(url);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, body);
            // 顺手清理过期缓存，避免 cfsearch-fast 目录无限增长
            try
            {
                var dir = Path.GetDirectoryName(file)!;
                foreach (var old in Directory.EnumerateFiles(dir, "*.json"))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > CacheTtl) { try { File.Delete(old); } catch { } }
                }
            }
            catch { }
        }
        catch { }
    }

    public static async Task<List<CurseForgeService.Hit>> SearchAsync(string query, string projectType,
        string? gameVersion, int limit = 24, int offset = 0, string sort = "popular", string? loader = null,
        CancellationToken ct = default)
    {
        var classId = CurseForgeService.ClassIdOf(projectType);
        var sortField = sort switch { "downloads" => 6, "updated" => 3, "newest" => 3, _ => 2 };
        // 镜像（mod.mcimirror.top）对带 gameVersion / modLoaderType 的查询会卡到 15 秒后直接断开，
        // 不带筛选 4 秒内就返回 200。所以这里只把关键词 / 排序 / 分页发给镜像，
        // 版本与加载器的过滤在拿到结果后用 latestFilesIndexes 在本地做。
        int? loaderType = projectType is "mod" or "modpack" ? CurseForgeService.LoaderType(loader) : null;
        var wantFilter = !string.IsNullOrWhiteSpace(gameVersion) || loaderType is not null;
        var take = Math.Clamp(limit, 1, 50);
        offset = Math.Max(0, offset);

        if (!wantFilter)
        {
            var (_, hits) = await FetchPageAsync(classId, query ?? "", sortField, take, offset, projectType, null, null, null, ct);
            return hits.Take(take).ToList();
        }

        // 过滤后一页原始结果（50 条）通常不够 24 条，而且条数不固定：
        // 从原始偏移 0 开始按固定 50 条一页向后取，本地过滤 + 去重，凑够 offset+limit 条或取完为止，再切片。
        // 每一页原始结果独立缓存 3 小时，翻下一页时前面的页直接命中缓存，不会再打网络。
        var collected = new List<CurseForgeService.Hit>();
        var seen = new HashSet<int>();
        var need = offset + take;
        var rawIndex = 0;
        for (var pageNo = 0; pageNo < MaxRawPages && collected.Count < need; pageNo++)
        {
            var (rawCount, hits) = await FetchPageAsync(classId, query ?? "", sortField, RawPageSize, rawIndex, projectType, gameVersion, loaderType, loader, ct);
            foreach (var h in hits)
                if (seen.Add(h.Id)) collected.Add(h);
            if (rawCount < RawPageSize) break;   // 已经是最后一页原始结果
            rawIndex += RawPageSize;
        }
        return collected.Skip(offset).Take(take).ToList();
    }

    /// <summary>取一页原始结果并转成 Hit；给了 gameVersion / loaderType 时只返回本地过滤后的条目。返回 (原始条数, 命中列表)。</summary>
    private static async Task<(int RawCount, List<CurseForgeService.Hit> Hits)> FetchPageAsync(int classId, string query, int sortField,
        int pageSize, int index, string projectType, string? gameVersion, int? loaderType, string? loader, CancellationToken ct)
    {
        var url = $"/mods/search?gameId={MinecraftGameId}&classId={classId}" +
                  $"&searchFilter={Uri.EscapeDataString(query ?? "")}" +
                  $"&sortField={sortField}&sortOrder=desc" +
                  $"&pageSize={Math.Clamp(pageSize, 1, 50)}&index={Math.Max(0, index)}";

        var body = ReadCache(url);
        if (body is null)
        {
            var key = Key;
            var useOfficial = !string.IsNullOrWhiteSpace(key);
            using var req = new HttpRequestMessage(HttpMethod.Get, (useOfficial ? OfficialBase : MirrorBase) + url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (useOfficial) req.Headers.TryAddWithoutValidation("x-api-key", key!.Trim());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var resp = await Http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("CF-Fast", $"搜索返回 {(int)resp.StatusCode}");
                throw new InvalidOperationException($"镜像返回 HTTP {(int)resp.StatusCode}");
            }
            body = await resp.Content.ReadAsStringAsync(cts.Token);
            WriteCache(url, body);
        }

        using var doc = JsonDocument.Parse(body);
        var result = new List<CurseForgeService.Hit>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return (0, result);
        var rawCount = arr.GetArrayLength();

        var filter = !string.IsNullOrWhiteSpace(gameVersion) || loaderType is not null;
        foreach (var item in arr.EnumerateArray())
        {
            var hit = new CurseForgeService.Hit { ProjectType = projectType };
            if (item.TryGetProperty("id", out var id) && id.TryGetInt32(out var n)) hit.Id = n;
            hit.Title = Str(item, "name") ?? "";
            hit.Description = Str(item, "summary") ?? "";
            if (item.TryGetProperty("logo", out var logo)) hit.IconUrl = Str(logo, "thumbnailUrl");
            if (item.TryGetProperty("links", out var links)) hit.WebsiteUrl = Str(links, "websiteUrl");
            if (item.TryGetProperty("downloadCount", out var dc) && dc.TryGetInt64(out var d)) hit.Downloads = d;
            if (item.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
                hit.Author = authors.EnumerateArray().Select(a => Str(a, "name") ?? "").FirstOrDefault(s => s.Length > 0) ?? "";
            if (filter && !Fits(item, gameVersion, loaderType, loader)) continue;
            result.Add(hit);
        }
        return (rawCount, result);
    }

    /// <summary>本地版本/加载器过滤：优先看 latestFilesIndexes（gameVersion + modLoader），再退到 gameVersions 字符串数组。</summary>
    private static bool Fits(JsonElement item, string? gameVersion, int? loaderType, string? loader)
    {
        var needVer = !string.IsNullOrWhiteSpace(gameVersion);
        var gameVersions = new List<string>();
        if (item.TryGetProperty("gameVersions", out var gvs) && gvs.ValueKind == JsonValueKind.Array)
            foreach (var g in gvs.EnumerateArray()) { var s = g.GetString(); if (!string.IsNullOrEmpty(s)) gameVersions.Add(s); }

        if (item.TryGetProperty("latestFilesIndexes", out var idx) && idx.ValueKind == JsonValueKind.Array && idx.GetArrayLength() > 0)
        {
            var sawVersion = false;
            foreach (var e in idx.EnumerateArray())
            {
                var gv = Str(e, "gameVersion");
                if (!string.IsNullOrWhiteSpace(gv)) sawVersion = true;
                var ml = e.TryGetProperty("modLoader", out var m) && m.TryGetInt32(out var mlv) ? mlv : -1;
                var vOk = !needVer || string.Equals(gv, gameVersion, StringComparison.OrdinalIgnoreCase);
                var lOk = loaderType is null || ml <= 0 || ml == loaderType.Value;
                if (vOk && lOk) return true;
            }
            if (sawVersion) return false;
        }

        if (needVer && !gameVersions.Any(v => string.Equals(v, gameVersion, StringComparison.OrdinalIgnoreCase))) return false;
        if (loaderType is not null && loader is not null)
        {
            // gameVersions 里加载器是名字（Fabric / Forge / NeoForge / Quilt），需要精确区分 Forge 与 NeoForge
            var want = loader.ToLowerInvariant() switch { "neoforge" => "neoforge", "fabric" => "fabric", "quilt" => "quilt", "forge" => "forge", _ => loader.ToLowerInvariant() };
            if (gameVersions.Count > 0 && !gameVersions.Any(v =>
                    want == "forge" ? v.Equals("forge", StringComparison.OrdinalIgnoreCase) || v.Equals("forgeapi", StringComparison.OrdinalIgnoreCase)
                                    : v.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0))
                return false;
        }
        return true;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
