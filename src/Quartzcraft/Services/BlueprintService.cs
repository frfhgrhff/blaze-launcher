using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// MCS 蓝图站（mcschematic.top）接入：投影 / 蓝图资源。
///
/// 站点提供公开 JSON API（不需要登录）：
///   GET /api/v1/blueprints?page=1&amp;pageSize=N
///   → { items[]: { id, slug, title, description, previewUrl, author,
///                  category, contentTags, sourceGameVersion, engagement, ... },
///       totalCount, page, pageSize, totalPages }
///
/// 注意：page 从 1 开始，传 0 会返回 400。
///
/// 蓝图是 Litematica / 投影模组用的 .litematic 结构文件，和 Java 版实例的
/// schematics 目录对应。下载走官方接口，页面详情用浏览器打开。
/// </summary>
public sealed class BlueprintService
{
    private const string Root = "https://www.mcschematic.top";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // handler 由 HttpClient 托管（disposeHandler: true 为默认），不要单独释放。
#pragma warning disable CA2000
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var c = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(25) };
#pragma warning restore CA2000
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return c;
    }

    /// <summary>一条蓝图。</summary>
    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Slug { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string? PreviewUrl { get; set; }
        public string? Author { get; set; }
        public string? Category { get; set; }
        /// <summary>标注的 Java 版本，例如 1.18.2。</summary>
        public string? GameVersion { get; set; }
        public long Views { get; set; }
        public long Downloads { get; set; }
        public DateTime? CreatedAt { get; set; }

        /// <summary>详情页地址。</summary>
        public string PageUrl => $"{Root}/blueprints/{Id}/{Slug}";
    }

    public sealed class Page
    {
        public List<Item> Items { get; } = new();
        public int Total { get; set; }
        public int PageIndex { get; set; }
        public int TotalPages { get; set; }
        public string? Error { get; set; }
        /// <summary>允许用户翻页的条件：还有下一页。</summary>
        public bool HasMore => PageIndex < TotalPages;
    }

    /// <summary>
    /// 拉一页蓝图。<paramref name="pageIndex"/> 从 1 开始（站点限制）。
    /// </summary>
    public async Task<Page> ListAsync(int pageIndex = 1, int pageSize = 20, CancellationToken ct = default)
    {
        var result = new Page { PageIndex = Math.Max(1, pageIndex) };
        try
        {
            // 2026-12 起站点只认 limit（pageSize 会返回 400 INVALID_REQUEST）
            var url = $"{Root}/api/v1/blueprints?page={result.PageIndex}&limit={pageSize}";
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("totalCount", out var tc) && tc.TryGetInt32(out var total))
                result.Total = total;
            if (root.TryGetProperty("totalPages", out var tp) && tp.TryGetInt32(out var pages))
                result.TotalPages = pages;

            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in items.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var item = ParseItem(e);
                    if (item is not null) result.Items.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            Log.Warn("Blueprint", $"拉取蓝图失败：{ex.Message}");
        }
        return result;
    }

    private static Item? ParseItem(JsonElement e)
    {
        try
        {
            var item = new Item
            {
                Id = Str(e, "id") ?? "",
                Slug = Str(e, "slug") ?? "",
                Title = Str(e, "title") ?? "",
                Description = Str(e, "description") ?? "",
                PreviewUrl = Str(e, "previewUrl"),
                Author = Str(e, "author") ?? Str(e, "creatorHandle"),
                Category = Str(e, "category"),
            };

            // 版本信息在 sourceGameVersion.release
            if (e.TryGetProperty("sourceGameVersion", out var v) && v.ValueKind == JsonValueKind.Object)
                item.GameVersion = Str(v, "release");

            // 播放 / 下载量在 engagement 里
            if (e.TryGetProperty("engagement", out var eng) && eng.ValueKind == JsonValueKind.Object)
            {
                if (eng.TryGetProperty("views", out var vw) && vw.TryGetInt64(out var vv)) item.Views = vv;
                if (eng.TryGetProperty("downloads", out var dl) && dl.TryGetInt64(out var dd)) item.Downloads = dd;
            }

            if (DateTime.TryParse(Str(e, "createdAt"), out var created)) item.CreatedAt = created;

            // author 现在可能是对象 { displayName, ... }，兼容两种形状
            if (e.TryGetProperty("author", out var au) && au.ValueKind == JsonValueKind.Object)
                item.Author = Str(au, "displayName") ?? item.Author;

            return string.IsNullOrWhiteSpace(item.Id) ? null : item;
        }
        catch { return null; }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>在浏览器里打开蓝图详情（下载在官网完成）。</summary>
    public static void OpenPage(Item item) => App.OpenUrl(item.PageUrl);

    /// <summary>打开蓝图站首页。</summary>
    public static void OpenSite() => App.OpenUrl($"{Root}/topics/litematica-blueprints");
}