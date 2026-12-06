using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 全局令牌桶。所有下载连接（分片连接 + 单流连接）共用同一个桶，
/// 因此「限速 10MB/s」不会被 16 个分片连接叠加成 160MB/s。
/// 桶容量固定为 200ms 的额度，既能填满链路又不会攒出巨大的突发。
/// </summary>
public sealed class GlobalRateLimiter
{
    private const int BurstMs = 200;
    private readonly object _gate = new();
    private double _rate;          // 字节/秒，0 = 不限速
    private double _tokens;
    private long _lastTicks = Stopwatch.GetTimestamp();

    /// <summary>当前限速（字节/秒），0 表示不限。</summary>
    public double Rate
    {
        get { lock (_gate) return _rate; }
    }

    /// <summary>按 MB/s 设置限速，0 或负数表示关闭限速。</summary>
    public void SetLimit(double megabytesPerSecond)
    {
        lock (_gate)
        {
            _rate = Math.Max(0, megabytesPerSecond) * 1024 * 1024;
            _lastTicks = Stopwatch.GetTimestamp();
            _tokens = Math.Min(_tokens, Capacity);
        }
    }

    private double Capacity => _rate > 0 ? Math.Max(_rate * BurstMs / 1000.0, 64 * 1024) : 0;

    /// <summary>取走 bytes 个令牌，不够就等。不限速时直接返回。</summary>
    public async ValueTask AcquireAsync(int bytes, CancellationToken ct)
    {
        if (bytes <= 0) return;
        if (Rate <= 0) return;

        while (true)
        {
            int waitMs;
            lock (_gate)
            {
                if (_rate <= 0) return;
                var now = Stopwatch.GetTimestamp();
                var dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
                _lastTicks = now;
                _tokens = Math.Min(Capacity, _tokens + dt * _rate);

                if (_tokens >= bytes)
                {
                    _tokens -= bytes;
                    return;
                }
                waitMs = (int)Math.Ceiling((bytes - _tokens) / _rate * 1000.0);
            }
            if (waitMs < 1) waitMs = 1;
            // 单次最多睡 50ms：限速中途被调高/关闭时能立刻生效，不会卡住旧额度
            await Task.Delay(Math.Min(waitMs, 50), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// 速度采样：滑动窗口（默认最近 1 秒的字节差）。
///
/// 不用「累计平均」——累计平均在限速/换源之后会长时间停留在旧值，
/// 用户看到的 0.1MB/s 可能只是开头 3 秒的拖累，完全反映不了当前速度。
/// </summary>
internal sealed class SpeedWindow
{
    private readonly Queue<(long Ticks, long Bytes)> _samples = new();
    private readonly double _windowSeconds;

    public SpeedWindow(double windowSeconds = 1.0) => _windowSeconds = windowSeconds;

    /// <summary>喂入累计字节数，返回最近窗口内的平均速度（字节/秒）。</summary>
    public double Sample(long bytes)
    {
        var now = Stopwatch.GetTimestamp();
        _samples.Enqueue((now, bytes));
        var windowTicks = (long)(_windowSeconds * Stopwatch.Frequency);
        while (_samples.Count > 2 && now - _samples.Peek().Ticks > windowTicks) _samples.Dequeue();

        var (t0, b0) = _samples.Peek();
        var dt = (now - t0) / (double)Stopwatch.Frequency;
        if (dt <= 0.05) return 0;
        return Math.Max(0, (bytes - b0) / dt);
    }

    public void Reset() => _samples.Clear();
}

/// <summary>一个分段在 .qcpart 里的状态。Done 由多个线程读写，统一走 Interlocked。</summary>
internal sealed class PartSegment{
    public long Start;
    public long End;      // 含端点
    public long Done;     // 已写字节
    public long Length => End - Start + 1;
    public bool Complete => Interlocked.Read(ref Done) >= Length;
}

/// <summary>.qcpart.fast.json 的结构：记录分段进度与校验器，用于断点续传。</summary>
internal sealed class PartState
{
    public long Total { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<long[]> Segments { get; set; } = new();
}

public enum SegmentedOutcome
{
    /// <summary>整文件已经落进 .qcpart。</summary>
    Completed,
    /// <summary>这个文件不适合分段（太小 / 服务器不支持 Range / 长度未知）。</summary>
    NotApplicable,
    /// <summary>分段尝试全部失败，调用方可以退回单流下载。</summary>
    Failed,
}

/// <summary>
/// 高速下载引擎：HTTP Range 分片并发 + 多镜像探测竞速 + 全局令牌桶 + 大缓冲顺序写。
///
/// 设计要点：
///   * 只有 ≥8MB 且服务器声明支持 Range 的文件才走分段：模组/资源包这种 1~5MB 的
///     「普通资源」单请求直连最快（10 秒目标靠的是连接复用，不是拆包）。
///   * 分段数 = ceil(总大小 / 4MB)，上限 16，与设置里的 DownloadThreads（85）解耦，
///     不会把 85 条连接全砸在一个小文件上。
///   * 分段状态落在 .qcpart.fast.json，暂停 / 断网后能按已完成字节续传，不重下。
///   * 每个分段独立文件句柄写自己的区间，不抢锁；16 个分段 ≈ 16 条连接。
///   * 分段失败自动换镜像 URL 重试，最多 3 次；整文件失败的最终兜底是单流下载（有界次数）。
/// </summary>
public static class FastHttp
{
    /// <summary>
    /// 低于这个大小不值得分段（握手与预分配成本超过收益）。
    /// 实测很多家宽/校园网对**单条连接**限速 100~200KB/s，2~5MB 的模组单流要 20~30 秒，
    /// 拆成几条并发反而能在 10 秒内下完，所以阈值定在 1MB 而不是 8MB。
    /// </summary>
    public const long MinSegmentedBytes = 1L * 1024 * 1024;

    /// <summary>
    /// 分段粒度：小文件 512KB 一段（多开几条连接吃满被单连接限速的带宽），
    /// 大文件 4MB 一段（连接数上限 16，避免几百条连接打爆对端）。
    /// </summary>
    private const long SmallSegmentUnitBytes = 512L * 1024;
    private const long LargeSegmentUnitBytes = 4L * 1024 * 1024;
    private const long LargeFileBoundary = 8L * 1024 * 1024;
    private const int MinSegments = 2;
    private const int MaxSegments = 16;
    private const int MaxSegmentAttempts = 3;
    private const int ReadBuffer = 256 * 1024;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>全局令牌桶（所有连接共享）。</summary>
    public static readonly GlobalRateLimiter Limiter = new();

    /// <summary>全局分片连接预算：再多任务同时下载也不会把网卡/路由器打爆。</summary>
    private static readonly SemaphoreSlim ConnectionBudget = new(64, 64);

    private static readonly HttpClient Client = CreateClient();

    public static HttpClient Http => Client;

    [SuppressMessage("Reliability", "CA2000", Justification = "SocketsHttpHandler 的所有权交给 HttpClient，由它的 Dispose 释放。")]
    /// <summary>
    /// 给别的服务复用的 handler：IPv4 优先、连接池合理、自动解压。
    ///
    /// 关键在 ConnectCallback —— 很多网络「通告了 IPv6 但没有 IPv6 路由」，
    /// 系统默认先试 IPv6 会白白卡满超时才回退 IPv4。
    /// 实测：同一台机器 curl 1.5 秒拿到 Adoptium 的 JSON，裸 HttpClient 30 秒都拿不到。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "handler 的所有权交给调用方构造的 HttpClient，由它的 Dispose 释放。")]
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(12),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 64,
        AllowAutoRedirect = true,
        ConnectCallback = ConnectAsync,
    };


    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "CreateHandler() 的 handler 所有权交给 HttpClient（disposeHandler: true），由它释放。")]
    private static HttpClient CreateClient()
    {
        // 复用 CreateHandler()，避免两处各写一份 handler 配置（容易漂移）。
        var client = new HttpClient(CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        // HTTP/2 优先：同一主机的分片请求能复用一条连接，握手成本摊薄；服务器只支持 1.1 会自动降级。
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QuartzcraftLauncher/1.0 (C# Avalonia)");
        // 不主动要 100-continue：部分镜像与 CDN 的边缘节点会把它当成「等客户端说继续」，
        // 白白多一个 RTT，甚至直接 417。
        client.DefaultRequestHeaders.ExpectContinue = false;
        return client;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "成功时 socket 交给 NetworkStream（ownsSocket: true），失败分支里已显式 Dispose。")]
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
        var ordered = addresses
            .OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1)
            .ToList();
        Exception? last = null;
        foreach (var addr in ordered)
        {
            var socket = new System.Net.Sockets.Socket(addr.AddressFamily,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
            { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(addr, ctx.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                last = ex;
                socket.Dispose();
            }
        }
        throw new HttpRequestException($"无法连接 {ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port}", last);
    }


    // ------------------------------------------------------------------ 预热

    /// <summary>
    /// DNS + TLS 预热：对一批 URL 的主机名并行解析并握一次手。
    /// 只影响第一个请求的 1~3 秒观感，失败无所谓，所以整体吞异常、限时。
    /// </summary>
    public static void Prewarm(IEnumerable<string> urls)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in urls)
        {
            if (string.IsNullOrWhiteSpace(u)) continue;
            try { hosts.Add(new Uri(u).GetLeftPart(UriPartial.Authority)); } catch { }
            if (hosts.Count >= 8) break;
        }
        foreach (var host in hosts)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await Dns.GetHostAddressesAsync(new Uri(host).Host, cts.Token).ConfigureAwait(false);
                    using var req = new HttpRequestMessage(HttpMethod.Head, host + "/");
                    using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                }
                catch { }
            }, CancellationToken.None);
        }
    }

    // ------------------------------------------------------------------ 清理

    /// <summary>同时清掉数据文件与分段状态，避免旧状态把「已预分配的空洞」当成已下完。</summary>
    public static void CleanPart(string part)
    {
        try { if (File.Exists(part)) File.Delete(part); } catch { }
        try { var s = SidecarPath(part); if (File.Exists(s)) File.Delete(s); } catch { }
    }

    public static string SidecarPath(string part) => part + ".fast.json";

    // ------------------------------------------------------------------ 探测

    private sealed record Probe(string Url, long Length, bool Ranges, string? ETag, string? LastModified, double LatencyMs);

    /// <summary>HEAD 探测；服务器不给长度 / 不支持 HEAD 时退化成 Range: bytes=0-0。</summary>
    private static async Task<Probe?> ProbeAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        var sw = Stopwatch.StartNew();
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await Client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var len = resp.Content.Headers.ContentLength ?? -1;
                var ranges = resp.Headers.AcceptRanges.Contains("bytes");
                if (len > 0)
                    return new Probe(url, len, ranges, resp.Headers.ETag?.Tag,
                        resp.Content.Headers.LastModified?.ToString("R"), sw.Elapsed.TotalMilliseconds);
            }
        }
        catch { }

        try
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            get.Headers.Range = new RangeHeaderValue(0, 0);
            using var resp = await Client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                var total = resp.Content.Headers.ContentRange?.Length ?? -1;
                if (total > 0)
                    return new Probe(url, total, true, resp.Headers.ETag?.Tag,
                        resp.Content.Headers.LastModified?.ToString("R"), sw.Elapsed.TotalMilliseconds);
            }
            else if (resp.IsSuccessStatusCode)
            {
                var len = resp.Content.Headers.ContentLength ?? -1;
                if (len > 0)
                    return new Probe(url, len, false, resp.Headers.ETag?.Tag,
                        resp.Content.Headers.LastModified?.ToString("R"), sw.Elapsed.TotalMilliseconds);
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 多镜像探测竞速：并行探 4 个候选源，按「首字节延迟」排序，最快的排第一。
    /// 返回的候选顺序同时用于分段失败后的自动切换。
    /// </summary>
    private static async Task<List<Probe>> ProbeRaceAsync(IReadOnlyList<string> urls, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var take = urls.Where(u => !string.IsNullOrWhiteSpace(u) && seen.Add(u)).Take(4).ToList();
        if (take.Count == 0) return new();
        var probes = await Task.WhenAll(take.Select(u => ProbeAsync(u, ct))).ConfigureAwait(false);
        return probes.Where(p => p is not null).Select(p => p!).OrderBy(p => p.LatencyMs).ToList();
    }

    // ------------------------------------------------------------------ 分片下载

    public static async Task<SegmentedOutcome> TrySegmentedDownloadAsync(
        DownloadItem item, IReadOnlyList<string> urls, Func<double, double, Task> onProgress, CancellationToken ct)
    {
        if (urls.Count == 0) return SegmentedOutcome.NotApplicable;

        // 已知大小且太小：直接交给单流，省掉一次 HEAD 往返
        if (item.ExpectedSize is > 0 and < MinSegmentedBytes) return SegmentedOutcome.NotApplicable;

        var probes = await ProbeRaceAsync(urls, ct).ConfigureAwait(false);
        var usable = probes.Where(p => p.Ranges && p.Length >= MinSegmentedBytes).ToList();
        if (usable.Count == 0) return SegmentedOutcome.NotApplicable;

        // 竞速结果：延迟最低的源排第一，其余作为失败切换的备选
        var best = usable[0];
        var candidates = usable.Select(p => p.Url).ToList();
        item.Mirror = new Uri(best.Url).Host;

        var total = best.Length;
        item.Total = total;
        var part = item.Dest + ".qcpart";
        Directory.CreateDirectory(Path.GetDirectoryName(item.Dest)!);

        var segments = LoadOrPlan(part, total, best);
        // 分段各写自己的区间：文件必须先存在且定长，否则 FileMode.Open 会直接报「找不到文件」。
        // 必须放在 LoadOrPlan 之后——那一步要用「已有残片长度」判断从哪个字节续传。
        EnsurePartSize(part, total);
        SaveState(part, total, best, segments);
        item.Segments = segments.Count;
        Log.Info("Download", $"分片下载 range=true：{Path.GetFileName(item.Dest)} " +
                             $"{total / 1024 / 1024.0:F1}MB / {segments.Count} 段 / 源 {item.Mirror}");

        using var pumpCts = new CancellationTokenSource();
        var reported = 0L;
        var active = 0;

        var pump = Task.Run(async () =>
        {
            var speed = new SpeedWindow(1.0);
            while (!pumpCts.IsCancellationRequested)
            {
                var done = segments.Sum(s => Interlocked.Read(ref s.Done));
                item.Received = done;
                item.Speed = speed.Sample(done);
                item.Segments = segments.Count;
                item.Connections = Math.Max(1, Volatile.Read(ref active));
                if (done - reported > 64 * 1024 || done >= total)
                {
                    reported = done;
                    try { await onProgress(done, total).ConfigureAwait(false); } catch { }
                }
                try { await Task.Delay(200, pumpCts.Token).ConfigureAwait(false); } catch { break; }
            }
        }, CancellationToken.None);

        try
        {
            await Task.WhenAll(segments.Select((seg, i) =>
                RunSegmentAsync(seg, i, part, candidates, best,
                    () => Interlocked.Increment(ref active),
                    () => Interlocked.Decrement(ref active), ct))).ConfigureAwait(false);

            var size = new FileInfo(part).Length;
            if (size != total)
            {
                Log.Warn("Download", $"分片完成后大小不符（{size}/{total}）：{Path.GetFileName(item.Dest)}");
                return SegmentedOutcome.Failed;
            }
            item.Received = total;
            item.Speed = 0;
            item.Segments = 0;
            item.Connections = 0;
            return SegmentedOutcome.Completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RangeMismatchException ex)
        {
            Log.Debug("Download", $"服务器不接受分段 Range，退回单流：{ex.Message}");
            CleanPart(part);
            return SegmentedOutcome.NotApplicable;
        }
        catch (Exception ex)
        {
            Log.Warn("Download", $"分片下载失败，退回单流：{Path.GetFileName(item.Dest)}：{ex.Message}");
            return SegmentedOutcome.Failed;
        }
        finally
        {
            pumpCts.Cancel();
            try { await pump.ConfigureAwait(false); } catch { }
            SaveState(part, total, best, segments);
            item.Speed = 0;
        }
    }

    private sealed class RangeMismatchException : IOException
    {
        public RangeMismatchException() : base("服务器忽略了 Range 请求") { }
    }

    private static async Task RunSegmentAsync(PartSegment seg, int index, string part, List<string> urls, Probe best,
        Action enter, Action leave, CancellationToken ct)
    {
        if (seg.Complete) return;
        await ConnectionBudget.WaitAsync(ct).ConfigureAwait(false);
        enter();
        try
        {
            for (var attempt = 0; attempt < MaxSegmentAttempts; attempt++)
            {
                var url = urls[Math.Min(attempt, urls.Count - 1)];
                try
                {
                    await TransferSegmentAsync(seg, url, part, best, ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (RangeMismatchException) { throw; }
                catch (Exception ex)
                {
                    if (attempt == MaxSegmentAttempts - 1)
                        throw new IOException($"分段 {index} 三次重试仍失败：{ex.Message}", ex);
                    Log.Debug("Download", $"分段 {index} 第 {attempt + 1} 次失败，换源重试：{ex.Message}");
                    await Task.Delay(250 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            leave();
            ConnectionBudget.Release();
        }
    }

    private static async Task TransferSegmentAsync(PartSegment seg, string url, string part, Probe best, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(seg.Start + Interlocked.Read(ref seg.Done), seg.End);
        if (!string.IsNullOrEmpty(best.ETag)) req.Headers.TryAddWithoutValidation("If-Range", best.ETag);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.OK)
            throw new RangeMismatchException();
        if (resp.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        await using var input = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        // 每个分段自己的句柄：写到互不相交的区间，不需要跨线程抢同一把文件锁
        await using var fs = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
            1 << 20, FileOptions.Asynchronous | FileOptions.RandomAccess);
        fs.Seek(seg.Start + Interlocked.Read(ref seg.Done), SeekOrigin.Begin);

        var buffer = new byte[ReadBuffer];
        while (true)
        {
            var done = Interlocked.Read(ref seg.Done);
            if (done >= seg.Length) break;
            stall.CancelAfter(StallTimeout);
            var want = (int)Math.Min(buffer.Length, seg.Length - done);
            int n;
            try
            {
                n = await input.ReadAsync(buffer.AsMemory(0, want), stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"分段停滞超过 {StallTimeout.TotalSeconds:F0} 秒");
            }
            if (n <= 0) break;
            await Limiter.AcquireAsync(n, ct).ConfigureAwait(false);
            await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            Interlocked.Add(ref seg.Done, n);
        }
        await fs.FlushAsync(ct).ConfigureAwait(false);

        if (Interlocked.Read(ref seg.Done) < seg.Length)
            throw new IOException($"分段不完整（{Interlocked.Read(ref seg.Done)}/{seg.Length}）");
    }

    // ------------------------------------------------------------------ 断点状态

    /// <summary>把 .qcpart 定长到目标大小（缺则新建）。分段句柄都按「文件已存在」打开。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "using 语句块内即释放。")]
    private static void EnsurePartSize(string part, long total)
    {
        using var fs = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        if (fs.Length != total) fs.SetLength(total);
    }

    private static List<PartSegment> LoadOrPlan(string part, long total, Probe best)
    {
        var sidecar = SidecarPath(part);
        if (File.Exists(part) && File.Exists(sidecar))
        {
            try
            {
                var state = JsonSerializer.Deserialize<PartState>(File.ReadAllText(sidecar));
                if (state is not null && state.Total == total && state.Segments.Count > 0 && ValidatorMatches(state, best))
                {
                    var resumed = new List<PartSegment>();
                    foreach (var s in state.Segments)
                    {
                        if (s.Length < 3) { resumed.Clear(); break; }
                        long start = s[0], end = s[1], done = s[2];
                        if (start < 0 || end < start || end >= total) { resumed.Clear(); break; }
                        done = Math.Clamp(done, 0, end - start + 1);
                        resumed.Add(new PartSegment { Start = start, End = end, Done = done });
                    }
                    if (resumed.Count > 0)
                    {
                        Log.Info("Download", $"续传 {Path.GetFileName(part)}：" +
                                             $"{resumed.Sum(s => Interlocked.Read(ref s.Done)) / 1024 / 1024}MB / {total / 1024 / 1024}MB");
                        return resumed;
                    }
                }
            }
            catch { }
            // 状态不可信：别在空洞文件上续传
            CleanPart(part);
        }

        long existing = 0;
        if (File.Exists(part))
        {
            try { existing = new FileInfo(part).Length; } catch { existing = 0; }
            if (existing > total) existing = 0;
            // 没有 sidecar 却是「全长」的残片：可能是上次分段预分配后崩在写状态之前，
            // 里面全是空洞。不能按「已下完」算，直接清掉重来（宁可多下一次，不能交出残缺文件）。
            if (existing == total && !File.Exists(sidecar))
            {
                CleanPart(part);
                existing = 0;
            }
        }

        var unit = total < LargeFileBoundary ? SmallSegmentUnitBytes : LargeSegmentUnitBytes;
        var count = (int)Math.Clamp((total + unit - 1) / unit, MinSegments, MaxSegments);
        var chunk = total / count;
        var segments = new List<PartSegment>(count);
        for (var i = 0; i < count; i++)
        {
            var start = i * chunk;
            var end = i == count - 1 ? total - 1 : (i + 1) * chunk - 1;
            var done = existing > start ? Math.Min(existing - start, end - start + 1) : 0;
            segments.Add(new PartSegment { Start = start, End = end, Done = done });
        }
        return segments;
    }

    private static bool ValidatorMatches(PartState state, Probe best)
    {
        if (!string.IsNullOrEmpty(state.ETag) && !string.IsNullOrEmpty(best.ETag))
            return string.Equals(state.ETag, best.ETag, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(state.LastModified) && !string.IsNullOrEmpty(best.LastModified))
            return string.Equals(state.LastModified, best.LastModified, StringComparison.Ordinal);
        // 两边都没给校验器：同一个 URL 同一时间下载，按大小认定
        return true;
    }

    private static void SaveState(string part, long total, Probe best, List<PartSegment> segments)
    {
        try
        {
            var state = new PartState
            {
                Total = total,
                ETag = best.ETag,
                LastModified = best.LastModified,
                Segments = segments.Select(s => new[] { s.Start, s.End, Interlocked.Read(ref s.Done) }).ToList(),
            };
            var path = SidecarPath(part);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state));
            File.Move(tmp, path, true);
        }
        catch { }
    }
}
