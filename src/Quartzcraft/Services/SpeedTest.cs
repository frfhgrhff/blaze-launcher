using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 下载源测速。
///
/// 玩家最常问的问题是「为什么我下载这么慢」，但启动器之前只默默在后台切源，
/// 用户看不到到底在走哪条线、哪条快。这里实测各源对同一个文件的响应速度，
/// 让「换源」变成用户可判断的事，而不是黑盒。
///
/// 测的不是「带宽」（那要下几 MB），而是**首字节时间 + 小段吞吐**：
///   · 首字节时间反映 DNS + TLS + 服务器排队 → 决定「点了之后多久开始动」
///   · 2 秒内能拉多少字节 → 粗略反映带宽
/// 对玩家来说这两个数字比「理论峰值带宽」更有参考价值。
/// </summary>
public static class SpeedTest
{
    /// <summary>一个源的测速结果。</summary>
    public sealed record Result(
        string Name,
        string Url,
        bool Ok,
        int FirstByteMs,
        long BytesInWindow,
        int ElapsedMs,
        string? Error)
    {
        /// <summary>估算速度（MB/s）。窗口太短时不报，避免误导。</summary>
        public double Mbps => ElapsedMs >= 300 && BytesInWindow > 0
            ? BytesInWindow / 1024.0 / 1024.0 / (ElapsedMs / 1000.0)
            : 0;

        public string Describe()
        {
            if (!Ok) return $"{Name}：失败（{Error}）";
            var speed = Mbps > 0 ? $" · {Mbps:0.0} MB/s" : "";
            return $"{Name}：{FirstByteMs} ms{speed}";
        }
    }

    /// <summary>内置的候选源。</summary>
    private static readonly (string Name, string Host)[] Sources =
    {
        ("官方", "https://piston-meta.mojang.com"),
        ("BMCLAPI", "https://bmclapi2.bangbang93.com"),
        ("MCIM", "https://mod.mcimirror.top"),
    };

    /// <summary>
    /// 测所有内置源。用一个固定的测试文件（Mojang 版本清单，约 200KB），
    /// 各源测量的是「同一份内容」才有可比性。
    /// </summary>
    public static async Task<List<Result>> TestAllAsync(
        IProgress<Result>? progress = null,
        CancellationToken ct = default)
    {
        var results = new List<Result>();

        // 官方源直连；镜像用同一个路径（BMCLAPI 支持 /mc/game/... 转发）
        var path = "/mc/game/version_manifest_v2.json";

        foreach (var (name, host) in Sources)
        {
            ct.ThrowIfCancellationRequested();
            var r = await TestOneAsync(name, host + path, ct).ConfigureAwait(false);
            results.Add(r);
            progress?.Report(r);
        }

        return results.OrderByDescending(r => r.Ok).ThenBy(r => r.FirstByteMs).ToList();
    }

    private static async Task<Result> TestOneAsync(string name, string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await FastHttp.Http
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            var firstByteMs = (int)sw.ElapsedMilliseconds;
            if (!resp.IsSuccessStatusCode)
                return new Result(name, url, false, firstByteMs, 0, firstByteMs, $"HTTP {(int)resp.StatusCode}");

            // 2 秒窗口内尽量多读，用于估算吞吐
            var window = Stopwatch.StartNew();
            var buffer = new byte[81920];
            var total = 0L;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            while (window.ElapsedMilliseconds < 2000)
            {
                var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }
            window.Stop();

            return new Result(name, url, true, firstByteMs, total, (int)window.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new Result(name, url, false, (int)sw.ElapsedMilliseconds, 0, (int)sw.ElapsedMilliseconds, "超时");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new Result(name, url, false, (int)sw.ElapsedMilliseconds, 0, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }
}