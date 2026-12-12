using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 自动更新：查 GitHub Releases 的 latest，和当前版本比，提示用户去下载。
///
/// 设计取舍（很重要）：
///   · **不自作主张下载替换 exe**。启动器正在运行，替换自己的可执行文件在
///     Windows 上会失败（文件被占用），而且静默替换是危险动作 —— 万一新版本有问题，
///     用户连回退的余地都没有。
///   · 只做「发现新版本 → 弹一句提示 → 点按钮进 Release 页」。简单、可控、不会翻车。
///   · 检查失败一律静默（网络问题不该打扰用户），只在日志里留一条。
/// </summary>
public static class UpdateChecker
{
    private const string ApiUrl = "https://api.github.com/repos/frfhgrhff/blaze-launcher/releases/latest";
    private const string ReleasePage = "https://github.com/frfhgrhff/blaze-launcher/releases/latest";

    /// <summary>手动检查时给用户看的检查结果。</summary>
    public sealed record Result(bool HasUpdate, string LatestTag, string CurrentVersion, string? DownloadUrl, string? Notes);

    private static readonly HttpClient Http = CreateClient();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "handler 所有权交给 HttpClient（disposeHandler: true），由它释放。")]
    private static HttpClient CreateClient()
    {
        // 复用 FastHttp 的 handler：IPv4 优先。GitHub API 在国内常被 IPv6 无路由拖到超时。
        var c = new HttpClient(FastHttp.CreateHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("BreezeLauncher/" + Views.Ui.AppVersion);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>
    /// 查最新版本。失败返回 null（不抛异常，调用方决定要不要提示）。
    /// </summary>
    public static async Task<Result?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(ApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Debug("Update", $"检查更新失败：HTTP {(int)resp.StatusCode}");
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;

            string? download = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // 优先 zip（含原生库，解压即用）；没有就退回 Release 页面
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    download = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (download is not null) break;
                }
            }

            var current = Views.Ui.AppVersion;
            return new Result(IsNewer(tag, current), tag, current, download ?? ReleasePage, notes);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Debug("Update", "检查更新出错：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 比较版本号。tag 形如 v2.6.0，当前是 2.6.0，去掉前缀后按数字逐段比。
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
        // 去掉 v 前缀和预发布后缀（v2.6.0-beta.1 → 2.6.0）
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
