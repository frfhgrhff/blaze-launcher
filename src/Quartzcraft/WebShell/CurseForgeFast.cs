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
/// 并加上和 Modrinth 相同量级的超时与结果缓存，让两边搜索体感一致。
/// </summary>
internal static class CurseForgeFast
{
    private const string OfficialBase = "https://api.curseforge.com/v1";
    private const string MirrorBase = "https://mod.mcimirror.top/curseforge/v1";
    private const int MinecraftGameId = 432;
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
        var url = $"/mods/search?gameId={MinecraftGameId}&classId={classId}" +
                  $"&searchFilter={Uri.EscapeDataString(query ?? "")}" +
                  $"&sortField={sortField}&sortOrder=desc" +
                  $"&pageSize={(wantFilter ? 50 : Math.Clamp(limit, 1, 50))}&index={Math.Max(0, offset)}";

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
                return new List<CurseForgeService.Hit>();
            }
            body = await resp.Content.ReadAsStringAsync(cts.Token);
            WriteCache(url, body);
        }

        using var doc = JsonDocument.Parse(body);
        var result = new List<CurseForgeService.Hit>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return result;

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
            if (wantFilter && !Fits(item, gameVersion, loaderType, loader)) continue;
            result.Add(hit);
        }
        if (wantFilter && result.Count > limit) result = result.Take(limit).ToList();
        return result;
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
            var want = loader.ToLowerInvariant() switch { "neoforge" => "neoforge", "fabric" => "fabric", "quilt" => "quilt", "forge" => "forge", _ => loader.ToLowerInvariant() };
            if (gameVersions.Count > 0 && !gameVersions.Any(v => v.ToLowerInvariant().Contains(want))) return false;
        }
        return true;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
