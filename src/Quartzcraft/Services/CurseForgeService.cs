using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// CurseForge 资源接口（官方 v1）。
///
/// 说明：CurseForge 的公开网页接口被 Cloudflare 挡住（403），官方 API 又必须带 API Key，
/// 所以这里做成「有 Key 就用、没 Key 就降级到 Modrinth」。Key 由用户在「设置 → 下载」里填，
/// 只存在本机 settings.json，不会上传到任何地方。
/// </summary>
public sealed class CurseForgeService
{
    private const string OfficialBase = "https://api.curseforge.com/v1";

    /// <summary>
    /// 官方接口必须带 x-api-key，没 key 时走社区镜像。镜像返回的是完全相同的 v1 结构，
    /// 所以上层代码不用分叉。这也是大多数第三方启动器"不填 Key 也能搜资源"的做法。
    /// </summary>
    private const string MirrorBase = "https://mod.mcimirror.top/curseforge/v1";
    private const int MinecraftGameId = 432;

    /// <summary>当前配置的 API Key（没有就是 null，此时所有 CurseForge 请求直接跳过）。</summary>
    public static string? Key =>
        Avalonia.Application.Current is App app ? app.Services?.Settings?.CurseForgeApiKey : null;

    public static bool HasKey => !string.IsNullOrWhiteSpace(Key);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Quartzcraft/1.0.2 (Minecraft launcher)");
        return client;
    }

    /// <summary>资源类型 → CurseForge classId。</summary>
    public static readonly (string Key, string Title, int ClassId)[] Classes =
    {
        ("mod", "模组", 6),
        ("modpack", "整合包", 4471),
        ("resourcepack", "资源包", 12),
        ("shader", "光影", 6552),
        ("world", "地图", 17),
        ("schematic", "投影 / 结构", 4546),
        ("datapack", "数据包", 6945),
    };

    public static int ClassIdOf(string key)
    {
        foreach (var (k, _, id) in Classes)
            if (k == key) return id;
        return 6;
    }

    public static string TitleOf(string key)
    {
        foreach (var (k, title, _) in Classes)
            if (k == key) return title;
        return "模组";
    }

    public sealed class Hit
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string? IconUrl { get; set; }
        public string Author { get; set; } = "";
        public long Downloads { get; set; }
        public string ProjectType { get; set; } = "mod";
        public string? WebsiteUrl { get; set; }
        public int? LatestFileId { get; set; }
    }

    public sealed class CfFile
    {
        public int Id { get; set; }
        public string FileName { get; set; } = "";
        public string? DownloadUrl { get; set; }
        public long FileLength { get; set; }
        public string? DisplayName { get; set; }
    }

    // ---------------------------------------------------------------- 搜索缓存

    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(3);

    private static string CachePath(string url)
    {
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..24];
        return Path.Combine(Paths.CacheDir, "cfsearch", hash + ".json");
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

    private HttpRequestMessage Request(string pathAndQuery, string? key)    {
        var useOfficial = !string.IsNullOrWhiteSpace(key);
        var req = new HttpRequestMessage(HttpMethod.Get, (useOfficial ? OfficialBase : MirrorBase) + pathAndQuery);
        if (useOfficial) req.Headers.TryAddWithoutValidation("x-api-key", key!.Trim());
        return req;
    }

    /// <summary>校验 Key 是否可用（同时能看出是不是网络不通）。</summary>
    public async Task<(bool Ok, string Message)> TestAsync(string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return (false, "还没有填写 CurseForge API Key");
        try
        {
            using var req = Request($"/games/{MinecraftGameId}", key);
            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                return (false, "Key 被拒绝（403）。请确认是从 console.curseforge.com 生成的 API Key");
            if (!resp.IsSuccessStatusCode)
                return (false, $"接口返回 {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var name = doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("name", out var n) ? n.GetString() : null;
            return (true, $"Key 可用（{name ?? "Minecraft"}）");
        }
        catch (Exception ex)
        {
            return (false, "连接失败：" + ex.Message);
        }
    }

    /// <summary>加载器名 → CurseForge 的 modLoaderType（1=Forge 4=Fabric 5=Quilt 6=NeoForge）。</summary>
    public static int? LoaderType(string? loader) => loader?.Trim().ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => null,
    };

    public async Task<List<Hit>> SearchAsync(string query, string projectType, string? gameVersion, int limit = 24,
        int offset = 0, string sort = "popular", string? loader = null, string? key = null, CancellationToken ct = default)
    {
        var classId = ClassIdOf(projectType);
        // sortField: 2=人气 3=最近更新 4=名称 6=总下载
        var sortField = sort switch
        {
            "downloads" => 6,
            "updated" => 3,
            "newest" => 3,
            _ => 2,
        };
        var url = $"/mods/search?gameId={MinecraftGameId}&classId={classId}" +
                  $"&searchFilter={Uri.EscapeDataString(query ?? "")}" +
                  $"&sortField={sortField}&sortOrder=desc" +
                  $"&pageSize={Math.Clamp(limit, 1, 50)}&index={Math.Max(0, offset)}";
        if (!string.IsNullOrWhiteSpace(gameVersion)) url += $"&gameVersion={Uri.EscapeDataString(gameVersion!)}";
        // 加载器过滤只对模组 / 整合包有意义，地图和投影带上会直接搜空
        var loaderType = LoaderType(loader);
        if (loaderType is not null && projectType is "mod" or "modpack")
            url += $"&modLoaderType={loaderType}";

        // 社区镜像拼一页 20 条要 5~18 秒（它得回源抓每个项目），所以结果落盘缓存，
        // 翻回来、切分类、重开启动器都不用再等一次。
        var body = ReadCache(url);
        if (body is null)
        {
            using var req = Request(url, key);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("CurseForge", $"搜索返回 {(int)resp.StatusCode}");
                return new List<Hit>();
            }
            body = await resp.Content.ReadAsStringAsync(ct);
            WriteCache(url, body);
        }

        using var doc = JsonDocument.Parse(body);
        var result = new List<Hit>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return result;

        foreach (var item in arr.EnumerateArray())
        {
            var hit = new Hit { ProjectType = projectType };
            if (item.TryGetProperty("id", out var id) && id.TryGetInt32(out var n)) hit.Id = n;
            hit.Title = Str(item, "name") ?? "";
            hit.Description = Str(item, "summary") ?? "";
            if (item.TryGetProperty("logo", out var logo)) hit.IconUrl = Str(logo, "thumbnailUrl");
            if (item.TryGetProperty("links", out var links)) hit.WebsiteUrl = Str(links, "websiteUrl");
            if (item.TryGetProperty("downloadCount", out var dc) && dc.TryGetInt64(out var d)) hit.Downloads = d;
            if (item.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
                hit.Author = authors.EnumerateArray().Select(a => Str(a, "name") ?? "").FirstOrDefault(s => s.Length > 0) ?? "";
            result.Add(hit);
        }
        return result;
    }

    /// <summary>取项目下最新的一个文件（可带游戏版本 / 加载器过滤）。</summary>
    public async Task<CfFile?> LatestFileAsync(int modId, string? gameVersion, string? key, CancellationToken ct = default)
    {
        // 没有 Key 时走社区镜像，同样能取文件列表，不要在这里拦掉
        var url = $"/mods/{modId}/files?pageSize=20";
        if (!string.IsNullOrWhiteSpace(gameVersion)) url += $"&gameVersion={Uri.EscapeDataString(gameVersion!)}";
        using var req = Request(url, key);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in arr.EnumerateArray())
        {
            var file = ReadFile(item);
            if (file is not null) return file;
        }
        return null;
    }

    public async Task<CfFile?> FileAsync(int modId, int fileId, string? key, CancellationToken ct = default)
    {
        using var req = Request($"/mods/{modId}/files/{fileId}", key);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("data", out var data) ? ReadFile(data) : null;
    }

    /// <summary>作者关闭第三方分发时 downloadUrl 为空，得再问一次接口要临时链接。</summary>
    public async Task<string?> DownloadUrlAsync(int modId, int fileId, string? key, CancellationToken ct = default)
    {
        try
        {
            using var req = Request($"/mods/{modId}/files/{fileId}/download-url", key);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                ? data.GetString()
                : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 从 CurseForge 下载并安装：模组 / 资源包 / 光影 / 地图 / 投影装进实例，
    /// 整合包会新建一个独立实例（和拖入整合包的行为一致）。
    /// </summary>
    public async Task<(bool Ok, string Message)> InstallAsync(AppServices app, Hit hit, McInstance? instance,
        string? gameVersion, Action<string>? log = null, CancellationToken ct = default)
    {
        var key = Key;

        var file = await LatestFileAsync(hit.Id, gameVersion, key, ct);
        if (file is null)
            return (false, $"{hit.Title} 没有适配 {gameVersion ?? "当前版本"} 的文件");

        var url = file.DownloadUrl ?? await DownloadUrlAsync(hit.Id, file.Id, key, ct);
        if (string.IsNullOrWhiteSpace(url))
            return (false, "作者关闭了第三方分发，只能到 CurseForge 网页手动下载");

        var tempDir = Path.Combine(Paths.CacheDir, "cfinstall");
        Directory.CreateDirectory(tempDir);
        var temp = Path.Combine(tempDir, SanitizeFileName(file.FileName));

        log?.Invoke($"下载 {file.FileName}…");
        await app.Downloads.DownloadSingleAsync(app.Download, new DownloadItem
        {
            Url = url!,
            Dest = temp,
            DisplayName = file.FileName,
            ExpectedSize = file.FileLength > 0 ? file.FileLength : null,
            Category = TitleOf(hit.ProjectType),
        }, $"下载 {hit.Title}");

        if (!File.Exists(temp)) return (false, "下载未完成，看看下载任务面板");

        try
        {
            if (hit.ProjectType == "modpack")
            {
                var kind = ModpackInstaller.DetectKind(temp);
                log?.Invoke("开始安装整合包…");
                var result = kind == "mrpack"
                    ? await app.Modpacks.InstallMrpackAsync(temp, log, ct)
                    : await app.Modpacks.InstallCursePackAsync(temp, log, ct);
                return (result.Ok, result.Message);
            }

            if (instance is null) return (false, "还没有实例，先在实例库建一个");

            var ok = DropInstaller.InstallDownloaded(temp, hit.ProjectType, instance);
            return ok
                ? (true, $"{hit.Title} 已装进「{instance.DisplayName ?? instance.Name}」")
                : (false, "文件类型没有识别出来，已跳过");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var clean = new string(chars).Trim();
        return clean.Length == 0 ? "download.bin" : clean;
    }

    private static CfFile? ReadFile(JsonElement item)    {
        var file = new CfFile();
        if (item.TryGetProperty("id", out var id) && id.TryGetInt32(out var n)) file.Id = n;
        file.FileName = Str(item, "fileName") ?? "";
        file.DisplayName = Str(item, "displayName");
        file.DownloadUrl = Str(item, "downloadUrl");
        if (item.TryGetProperty("fileLength", out var len) && len.TryGetInt64(out var l)) file.FileLength = l;
        if (file.Id == 0 || file.FileName.Length == 0) return null;
        // 作者关闭第三方分发时没有 downloadUrl，只能给出提示
        return file;
    }

    private static string? Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
