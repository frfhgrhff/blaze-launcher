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
/// 联网状态检测。
///
/// 为什么要单独做这个：
/// 之前各个页面各自 catch 异常，然后把「无法连接至 xxx」直接甩给用户。
/// 用户看到的是「正版账号不可用」「资源页未联网」「首页无法连接 Mojang」三条
/// 互不相关的报错，但实际上**它们往往是同一个原因**（网络不通 / 被墙 / 代理配置错）。
///
/// 这里统一探测几个关键端点，给出「哪些能用、哪些不能用、大概率是什么原因」，
/// 各页面复用同一份结论，文案就能保持一致且可操作。
/// </summary>
public static class Connectivity
{
    /// <summary>单个端点的探测结果。</summary>
    public sealed record Probe(string Name, string Url, bool Ok, int ElapsedMs, string? Error);

    /// <summary>整体结论。</summary>
    public sealed record Report(IReadOnlyList<Probe> Probes, DateTime At)
    {
        public bool AnyOk => Probes.Any(p => p.Ok);
        public bool AllOk => Probes.All(p => p.Ok);

        /// <summary>能连通的服务名列表（给界面显示「可用：xxx」）。</summary>
        public IEnumerable<string> OkNames => Probes.Where(p => p.Ok).Select(p => p.Name);

        /// <summary>连不上的服务名列表。</summary>
        public IEnumerable<string> FailedNames => Probes.Where(p => !p.Ok).Select(p => p.Name);

        /// <summary>
        /// 一句话诊断。区分「全不通（本地网络问题）」和「部分不通（特定服务被墙）」，
        /// 因为这两种情况用户该做的事完全不同。
        /// </summary>
        public string Summary()
        {
            if (AllOk) return "网络正常";
            if (!AnyOk) return "所有服务都连不上 —— 检查本机网络、代理或防火墙设置";

            var failed = string.Join("、", FailedNames);
            var ok = string.Join("、", OkNames);
            return $"{failed} 连不上（{ok} 正常）—— 通常是该服务在当前网络下被限制，可尝试切换代理节点或下载源";
        }
    }

    /// <summary>探测的端点：挑各功能真正依赖的那几个。</summary>
    private static readonly (string Name, string Url)[] Endpoints =
    {
        ("Mojang 版本清单", "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"),
        ("Modrinth", "https://api.modrinth.com/v2/search?limit=1"),
        ("GitHub", "https://api.github.com/rate_limit"),
    };

    private static Report? _last;
    private static DateTime _lastAt;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>缓存有效期：同一分钟内不重复探测，避免多个页面同时打开时把网络打满。</summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 探测联网状态。force=false 时优先用 2 分钟内的缓存。
    /// </summary>
    public static async Task<Report> CheckAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && _last is { } cached && DateTime.Now - _lastAt < CacheFor)
            return cached;

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 双检：等锁期间别人可能已经探过了
            if (!force && _last is { } again && DateTime.Now - _lastAt < CacheFor)
                return again;

            var probes = new List<Probe>();
            foreach (var (name, url) in Endpoints)
            {
                ct.ThrowIfCancellationRequested();
                probes.Add(await ProbeAsync(name, url, ct).ConfigureAwait(false));
            }

            var report = new Report(probes, DateTime.Now);
            _last = report;
            _lastAt = DateTime.Now;

            if (!report.AllOk)
                Log.Info("Net", "联网检测：" + report.Summary());

            return report;
        }
        finally { Gate.Release(); }
    }

    private static async Task<Probe> ProbeAsync(string name, string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // 只要响应头就够了，不下载正文
            using var resp = await FastHttp.Http
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            sw.Stop();
            return new Probe(name, url, resp.IsSuccessStatusCode, (int)sw.ElapsedMilliseconds,
                resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new Probe(name, url, false, (int)sw.ElapsedMilliseconds, "超时");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new Probe(name, url, false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>最近一次结果（可能为 null，表示还没探过）。</summary>
    public static Report? Last => _last;
}
