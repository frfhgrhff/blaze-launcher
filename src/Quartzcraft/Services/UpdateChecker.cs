using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 自动更新：查 GitHub Releases 的 latest，和当前版本比，提示用户。
///
/// 关于「全球同步」：
/// GitHub 直连在部分地区不稳定（api.github.com 经常连不上）。所以这里不是
/// 单点依赖 GitHub，而是**多源依次尝试**：
///
///   1. 直连 GitHub（海外用户最快）
///   2. gh-proxy.com 镜像（实测能代理 api.github.com 与 release 下载）
///   3. ghproxy.net 镜像（备用）
///
/// 谁先成功用谁。这样无论用户在哪个国家，都能拿到更新信息。
///
/// 设计取舍：
///   · 检查失败一律静默（网络问题不该打扰用户），只在日志里留一条
///   · 只接受 zip 附件，其他格式不自动处理
/// </summary>
public static class UpdateChecker
{
    /// <summary>GitHub Release 的 latest 页面（给用户手动打开用）。</summary>
    public const string ReleasePage = "https://github.com/frfhgrhff/blaze-launcher/releases/latest";

    private const string Repo = "frfhgrhff/blaze-launcher";

    /// <summary>
    /// 候选源。空字符串表示直连。
    ///
    /// 顺序有讲究：直连放第一（海外最快），镜像在后（国内靠它们）。
    /// 实测 gh-proxy.com 能代理 api.github.com；ghproxy.net 对 API 可能 403，放最后。
    /// </summary>
    /// <summary>
    /// 候选源（按尝试顺序）。空字符串表示直连。
    ///
    /// 顺序：用户自定义源（如果有）→ 直连 GitHub → 公共镜像。
    /// 自定义源放最前是因为用户配它通常就是为了避开不稳定的公共镜像。
    /// </summary>
    /// <summary>由 App 启动时注入，读取设置里的自定义源。</summary>
    public static Func<string?>? CustomSource { get; set; }

    private static string[] BuildProxies()
    {
        var list = new List<string>();

        var custom = CustomSource?.Invoke()?.Trim();
        if (!string.IsNullOrWhiteSpace(custom))
        {
            // 容错：用户可能忘了结尾的斜杠
            if (!custom.EndsWith("/", StringComparison.Ordinal)) custom += "/";
            list.Add(custom);
        }

        list.Add("");                          // 直连 GitHub
        list.Add("https://gh-proxy.com/");     // 实测可用（API + 下载都通）
        list.Add("https://ghproxy.net/");      // 备用
        return list.ToArray();
    }

    /// <summary>手动检查时给用户看的检查结果。</summary>
    public sealed record Result(
        bool HasUpdate,
        string LatestTag,
        string CurrentVersion,
        string? DownloadUrl,
        string? Notes,
        string? Source = null);

    private static readonly HttpClient Http = CreateClient();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "handler 所有权交给 HttpClient（disposeHandler: true），由它释放。")]
    private static HttpClient CreateClient()
    {
        // 复用 FastHttp 的 handler：IPv4 优先。GitHub 在国内常被 IPv6 无路由拖到超时。
        var c = new HttpClient(FastHttp.CreateHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("BreezeLauncher/" + Views.Ui.AppVersion);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>
    /// 查最新版本。多源依次尝试，任一成功即返回。全部失败返回 null（不抛异常）。
    /// </summary>
    public static async Task<Result?> CheckAsync(CancellationToken ct = default)
    {
        var apiPath = $"https://api.github.com/repos/{Repo}/releases/latest";

        foreach (var prefix in BuildProxies())
        {
            ct.ThrowIfCancellationRequested();
            var url = prefix.Length == 0 ? apiPath : prefix + apiPath;

            try
            {
                using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Debug("Update", $"源 {(prefix.Length == 0 ? "直连" : prefix)} 返回 HTTP {(int)resp.StatusCode}");
                    continue;
                }

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var root = doc.RootElement;
                var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(tag)) continue;

                var notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;

                // 优先 zip（含原生库，解压即用）；没有就退回 Release 页面
                string? assetUrl = null;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                        assetUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (assetUrl is not null) break;
                    }
                }

                var current = Views.Ui.AppVersion;
                var sourceName = prefix.Length == 0 ? "GitHub 直连" : prefix.TrimEnd('/');
                Log.Info("Update", $"从 {sourceName} 获取版本信息：{tag}");

                return new Result(
                    IsNewer(tag, current),
                    tag,
                    current,
                    assetUrl ?? ReleasePage,
                    notes,
                    sourceName);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Debug("Update", $"源 {(prefix.Length == 0 ? "直连" : prefix)} 失败：{ex.Message}");
            }
        }

        Log.Info("Update", "所有更新源都不可达（检查网络或代理设置）");
        return null;
    }

    /// <summary>
    /// 把下载地址展开成多个候选（直连 + 各镜像）。
    /// 下载器会逐个尝试，第一个成功的即用。
    /// </summary>
    public static IEnumerable<string> ExpandDownloadUrls(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) yield break;

        // Release 页面不是文件，不展开
        if (!url.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            yield return url;
            yield break;
        }

        yield return url;
        foreach (var prefix in BuildProxies())
        {
            if (prefix.Length == 0) continue;
            yield return prefix + url;
        }
    }

    /// <summary>
    /// 比较版本号。tag 形如 v3.0.0，当前是 3.0.0，去掉前缀后按数字逐段比。
    /// 解析不出来时保守返回 false（宁可不提示，也不要误报有新版本）。
    /// </summary>
    private static bool IsNewer(string tag, string current)
    {
        var a = ParseParts(tag);
        var b = ParseParts(current);
        if (a is null || b is null) return false;

        var len = Math.Max(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    private static int[]? ParseParts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // 去掉 v 前缀和预发布后缀（v3.0.0-beta.1 → 3.0.0）
        var s = text.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s[..cut];
        var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var result = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out result[i])) return null;
        return result;
    }
}
