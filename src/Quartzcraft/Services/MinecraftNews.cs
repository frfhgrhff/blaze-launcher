using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>一条 Minecraft 新闻。</summary>
public sealed record NewsItem(string Title, string Text, string Category, DateTime Date, string? ImageUrl, string? Link);

/// <summary>
/// 抓官方启动器同一份新闻源（launchercontent.mojang.com），摘要 + 跳转原文。
/// 取不到的常见原因：断网、公司网络拦了 mojang 的 CDN、接口改版。
/// 所以这里「缓存优先」：拿网络失败就回放上次成功的 JSON，界面上不会突然空一块。
/// </summary>
public static class MinecraftNews
{
    private const string Endpoint = "https://launchercontent.mojang.com/v2/news.json";
    private const string ImageRoot = "https://launchercontent.mojang.com";
    /// <summary>缓存有效期。缩短到 1 小时：官方头条通常几小时内就换，6 小时太钝。</summary>
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(1);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    private static string CacheFile => Path.Combine(Paths.CacheDir, "minecraft-news.json");

    /// <summary>最近一次成功解析的结果，避免每次刷新都重新读盘。</summary>
    public static IReadOnlyList<NewsItem> Cached { get; private set; } = Array.Empty<NewsItem>();

    public static async Task<IReadOnlyList<NewsItem>> LoadAsync(bool force = false, CancellationToken ct = default)
    {
        var cacheAge = File.Exists(CacheFile) ? DateTime.Now - File.GetLastWriteTime(CacheFile) : TimeSpan.MaxValue;
        if (!force && Cached.Count > 0) return Cached;
        if (!force && cacheAge < RefreshAfter && TryParseCache(out var cachedNow))
            return cachedNow;

        try
        {
            var json = await Http.GetStringAsync(Endpoint, ct).ConfigureAwait(false);
            var list = Parse(json);
            if (list.Count > 0)
            {
                TryWriteCache(json);
                Cached = list;
                return list;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("News", "新闻抓取失败：" + ex.Message);
        }

        // 网络失败 → 回放缓存（哪怕已经过期，也好过一片空白）
        if (TryParseCache(out var cached)) return cached;
        return Cached;
    }

    private static bool TryParseCache(out IReadOnlyList<NewsItem> items)
    {
        items = Array.Empty<NewsItem>();
        try
        {
            if (!File.Exists(CacheFile)) return false;
            var list = Parse(File.ReadAllText(CacheFile));
            if (list.Count == 0) return false;
            items = list;
            Cached = list;
            return true;
        }
        catch { return false; }
    }

    private static void TryWriteCache(string json)
    {
        try
        {
            Directory.CreateDirectory(Paths.CacheDir);
            var tmp = CacheFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, CacheFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn("News", "新闻缓存写入失败：" + ex.Message);
        }
    }

    /// <summary>解析官方 news.json。字段缺失或日期非法就跳过那一条，不让一条脏数据毁掉整块新闻。</summary>
    public static List<NewsItem> Parse(string json)
    {
        var result = new List<NewsItem>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var title = Str(e, "title");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var dateText = Str(e, "date");
                var date = DateTime.TryParse(dateText, out var d) ? d : DateTime.MinValue;

                string? image = null;
                if (e.TryGetProperty("newsPageImage", out var img) && img.ValueKind == JsonValueKind.Object)
                {
                    var url = Str(img, "url");
                    if (!string.IsNullOrWhiteSpace(url))
                        image = url!.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : ImageRoot + url;
                }

                var category = Str(e, "category");
                if (string.IsNullOrWhiteSpace(category)) category = Str(e, "tag");
                var text = Str(e, "text");
                var link = Str(e, "readMoreLink");

                result.Add(new NewsItem(title!, text ?? "", category ?? "", date, image, link));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("News", "新闻解析失败：" + ex.Message);
        }

        // 最新在前。官方 news.json 本身按「头条 → 次要」排，日期能保证这个顺序；
        // 日期缺失的排最后，同日保持原顺序（稳定排序）。
        return result
            .OrderByDescending(n => n.Date == DateTime.MinValue ? DateTime.MinValue : n.Date)
            .ToList();
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>把正文压成一句能放进窄栏摘要：去换行、去多余空格、截到 n 个字符。</summary>
    public static string Summarize(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var flat = string.Join(' ', text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        while (flat.Contains("  ", StringComparison.Ordinal)) flat = flat.Replace("  ", " ");
        return flat.Length <= max ? flat : flat[..Math.Max(0, max - 1)].TrimEnd(' ', '，', ',', '.', '。') + "…";
    }
}
