using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 新闻海报缩略图。
///
/// 每条 Minecraft 新闻在 launchercontent.mojang.com 上都带有官方海报图
/// （newsPageImage），它本身就是这一条内容最好的「图标」——比任何分类小图标都直观。
///
/// 做法：
///   · 按 URL 的哈希缓存在 cache/news-thumbs/ 下，下载一次后不再联网；
///   · 解码后缓存在内存（同一个 URL 只解码一次）；
///   · 下载失败 / 离线时返回 null，调用方回落到分类图标，不会撑破布局；
///   · 全部走后台线程，不阻塞 UI。
/// </summary>
public static class NewsThumb
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>内存缓存：URL → 已解码位图（null 表示这条已知取不到，避免反复重试）。</summary>
    private static readonly ConcurrentDictionary<string, Bitmap?> Memory = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>正在下载的 URL，避免同一张图并发下载多次。</summary>
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // Mojang 的 CDN 会拦掉没有 User-Agent 的请求
        c.DefaultRequestHeaders.UserAgent.ParseAdd("BreezeLauncher/1.0 (+https://github.com/frfhgrhff/blaze-launcher)");
        return c;
    }

    private static string CacheDir
    {
        get
        {
            var dir = Path.Combine(Paths.CacheDir, "news-thumbs");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    private static string CachePathFor(string url)
    {
        // 用 SHA256 前 16 字节做文件名，避免 URL 里的特殊字符
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(url));
        var name = Convert.ToHexString(bytes, 0, 16).ToLowerInvariant();
        return Path.Combine(CacheDir, name + ".img");
    }

    /// <summary>
    /// 取一张海报的缩略图。已在内存里就立即返回，否则后台下载。
    /// 返回 null 表示取不到（调用方应回落到分类图标）。
    /// </summary>
    public static async Task<Bitmap?> GetAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        if (Memory.TryGetValue(url, out var cached)) return cached;

        // 同一个 URL 并发请求合并成一次
        var task = InFlight.GetOrAdd(url, u => LoadAsync(u, ct));
        try
        {
            var bmp = await task.ConfigureAwait(false);
            Memory[url] = bmp;
            return bmp;
        }
        catch
        {
            Memory[url] = null;
            return null;
        }
        finally
        {
            InFlight.TryRemove(url, out _);
        }
    }

    private static async Task<Bitmap?> LoadAsync(string url, CancellationToken ct)
    {
        // 1) 本地缓存命中：直接解码
        var path = CachePathFor(url);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 512)
            {
                return Decode(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
            }
        }
        catch (Exception ex) { Log.Debug("News", "读海报缓存失败：" + ex.Message); }

        // 2) 联网下载
        try
        {
            var bytes = await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            if (bytes.Length < 512) return null;

            // 写缓存（失败不影响显示）
            try { await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false); }
            catch (Exception ex) { Log.Debug("News", "写海报缓存失败：" + ex.Message); }

            return Decode(bytes);
        }
        catch (Exception ex)
        {
            Log.Debug("News", $"下载海报失败 {url}：{ex.Message}");
            return null;
        }
    }

    private static Bitmap? Decode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch (Exception ex)
        {
            Log.Debug("News", "解码海报失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>清空本地海报缓存（设置页「清理缓存」用）。</summary>
    public static void ClearCache()
    {
        Memory.Clear();
        try
        {
            var dir = CacheDir;
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch (Exception ex) { Log.Debug("News", "清理海报缓存失败：" + ex.Message); }
    }
}