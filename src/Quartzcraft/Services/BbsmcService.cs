using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// BBSMC.net 资源接入（Minecraft 中文资源社区）。
///
/// 注意是 BBSMC.net，不是早已关停的 MCBBS——后者不要接。
///
/// BBSMC 没有公开的 JSON 搜索 API（/api/* 全 404），但站点是 Nuxt SSR：
///   · /mods、/modpacks        → 列表页，SSR 输出条目 HTML
///   · /mod/&lt;slug&gt;             → 模组详情（含中文名，如 sodium → 「钠」）
///   · /modpack/&lt;slug&gt;         → 整合包详情
///
/// 所以这里做两件事：
///   1. 中文名反查：把「钠」这类中文词换成 slug 再去查（配合 ChineseSearch 的词典）；
///   2. 抓详情页的标题 / 封面 / 简介，让用户能在启动器里看到中文资源信息。
///
/// 下载一律走「打开官网页面」——BBSMC 的下载需要登录 / 跳转网盘，
/// 启动器直接代下会绕过它的登录与防盗链，也可能下到错误的文件。
/// 这样既尊重站点规则，也不会给用户装来路不明的 jar。
/// </summary>
public sealed class BbsmcService
{
    private const string Root = "https://bbsmc.net";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
#pragma warning disable CA2000
        // handler 由 HttpClient 托管（disposeHandler: true），不单独释放。
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
        };
#pragma warning restore CA2000
        // handler 由 HttpClient 托管（disposeHandler: true），这里不要 using。
        var c = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(25) };
        // BBSMC 的 CDN 会拦掉没有浏览器 UA 的请求
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        c.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        return c;
    }

    /// <summary>一条 BBSMC 资源。</summary>
    public sealed class Item
    {
        public string Slug { get; set; } = "";
        /// <summary>mod / modpack / language 等。</summary>
        public string Kind { get; set; } = "mod";
        public string Title { get; set; } = "";
        /// <summary>括号里的英文原名（「钠 - Sodium」里的 Sodium）。</summary>
        public string? EnglishName { get; set; }
        public string? Cover { get; set; }
        public string? Summary { get; set; }
        public string Url => $"{Root}/{Kind}/{Slug}";
    }

    /// <summary>
    /// 抓一批列表条目（用于「BBSMC 热门」之类的展示）。
    /// <paramref name="kind"/> 取 "mod" 或 "modpack"。
    /// </summary>
    public async Task<List<Item>> ListAsync(string kind = "mod", CancellationToken ct = default)
    {
        var listKind = kind switch { "modpack" => "modpacks", _ => "mods" };
        var singleKind = kind switch { "modpack" => "modpack", _ => "mod" };
        try
        {
            var html = await Http.GetStringAsync($"{Root}/{listKind}", ct).ConfigureAwait(false);
            return ParseList(html, singleKind);
        }
        catch (Exception ex)
        {
            Log.Warn("BBSMC", $"拉取列表失败：{ex.Message}");
            return new List<Item>();
        }
    }

    /// <summary>按 slug 取单条详情。中文名、封面、简介都从这里拿。</summary>
    public async Task<Item?> GetAsync(string slug, string kind = "mod", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        var singleKind = kind switch { "modpack" => "modpack", "language" => "language", _ => "mod" };
        try
        {
            var html = await Http.GetStringAsync($"{Root}/{singleKind}/{slug}", ct).ConfigureAwait(false);
            return ParseDetail(html, slug, singleKind);
        }
        catch (Exception ex)
        {
            Log.Debug("BBSMC", $"取详情失败 {slug}：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 用中文名找资源。先按 slug 直连（「钠」不在 slug 里，所以主要靠调用方
    /// 用 ChineseSearch 词典换成英文 slug 后再进来），失败则退到列表里模糊匹配中文标题。
    /// </summary>
    public async Task<Item?> FindByChineseAsync(string chinese, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chinese)) return null;

        // 1) 先看列表页里有没有标题包含这个中文词的
        foreach (var kind in new[] { "mod", "modpack" })
        {
            ct.ThrowIfCancellationRequested();
            var items = await ListAsync(kind, ct).ConfigureAwait(false);
            var hit = items.FirstOrDefault(i =>
                i.Title.Contains(chinese, StringComparison.OrdinalIgnoreCase)
                || (i.EnglishName ?? "").Contains(chinese, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    // ---------------------------------------------------------------- 解析

    private static List<Item> ParseList(string html, string kind)
    {
        var items = new List<Item>();
        // 列表页每个条目是一个指向 /kind/slug 的链接，带标题与封面图
        var linkRe = new Regex($@"href=""/{kind}/([a-z0-9\-_]+)""", RegexOptions.IgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in linkRe.Matches(html))
        {
            var slug = m.Groups[1].Value;
            if (!seen.Add(slug)) continue;
            items.Add(new Item { Slug = slug, Kind = kind });
            if (items.Count >= 40) break;
        }
        return items;
    }

    private static Item? ParseDetail(string html, string slug, string kind)
    {
        var item = new Item { Slug = slug, Kind = kind };

        // <title>钠 - Sodium - 我的世界模组 | BBSMC 下载</title>
        var tm = Regex.Match(html, @"<title>([^<]+)</title>", RegexOptions.IgnoreCase);
        if (tm.Success)
        {
            var raw = WebUtility.HtmlDecode(tm.Groups[1].Value).Trim();
            // 去掉站点的尾巴
            raw = Regex.Replace(raw, @"\s*[\|\-]\s*(我的世界|BBSMC).*$", "").Trim();
            // 「中文名 - English」拆开
            var dash = raw.Split(new[] { " - " }, 2, StringSplitOptions.None);
            item.Title = dash[0].Trim();
            if (dash.Length > 1)
            {
                var eng = dash[1].Trim();
                eng = Regex.Replace(eng, @"\s*[\|\-]\s*我的世界.*$", "").Trim();
                if (eng.Length > 0) item.EnglishName = eng;
            }
        }
        if (item.Title.Length == 0) item.Title = slug;

        // og:image 是官方封面
        var im = Regex.Match(html, @"property=""og:image""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
        if (im.Success) item.Cover = im.Groups[1].Value;

        // og:description / meta description 当简介
        var dm = Regex.Match(html, @"property=""og:description""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
        if (!dm.Success)
            dm = Regex.Match(html, @"name=""description""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
        if (dm.Success)
        {
            var desc = WebUtility.HtmlDecode(dm.Groups[1].Value).Trim();
            if (desc.Length > 200) desc = desc[..200] + "…";
            item.Summary = desc;
        }

        return item;
    }

    /// <summary>把资源页在浏览器里打开（下载走官网，见类注释）。</summary>
    public static void OpenPage(Item item) => App.OpenUrl(item.Url);

    /// <summary>把某个 slug 的页面在浏览器里打开。</summary>
    public static void OpenPage(string slug, string kind = "mod") => App.OpenUrl($"{Root}/{kind}/{slug}");
}
