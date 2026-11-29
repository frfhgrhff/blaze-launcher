using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

public sealed class DownloadItem : ObservableObject
{
    private long _received;
    private long _total = -1;
    private DownloadState _state = DownloadState.Waiting;
    private string? _error;
    private double _speed;
    private int _segments;
    private int _connections;
    private string? _mirror;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public List<string> AltUrls { get; set; } = new();
    public string Dest { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Sha1 { get; set; }
    public long? ExpectedSize { get; set; }
    public string? Category { get; set; }
    public int Priority { get; set; }

    public long Received { get => _received; set { _received = value; OnPropertyChanged(); } }
    public long Total { get => _total; set { _total = value; OnPropertyChanged(); OnPropertyChanged(nameof(Percent)); } }
    public double Speed { get => _speed; set { _speed = value; OnPropertyChanged(); } }
    public DownloadState State { get => _state; set { _state = value; OnPropertyChanged(); } }
    public string? Error { get => _error; set { _error = value; OnPropertyChanged(); } }
    public double Percent => Total > 0 ? Math.Clamp(Received * 100.0 / Total, 0, 100) : 0;

    /// <summary>当前还在跑的分段数（单流下载为 1）。</summary>
    public int Segments { get => _segments; set { if (_segments == value) return; _segments = value; OnPropertyChanged(); } }

    /// <summary>当前实际使用的连接数。</summary>
    public int Connections { get => _connections; set { if (_connections == value) return; _connections = value; OnPropertyChanged(); } }

    /// <summary>镜像竞速后实际在用的主机名。</summary>
    public string? Mirror { get => _mirror; set { if (_mirror == value) return; _mirror = value; OnPropertyChanged(); } }

    public override string ToString() => $"{DisplayName} ({State})";
}

public enum DownloadState { Waiting, Running, Paused, Completed, Failed, Cancelled }

[SuppressMessage("Design", "CA1001", Justification = "任务的 CTS 与暂停闸门都是纯托管对象，随任务对象一起被回收，没有非托管句柄。")]
public sealed class DownloadTask : ObservableObject
{
    private long _received;
    private long _total;
    private double _speed;
    private DownloadState _state = DownloadState.Waiting;
    private string _current = "";
    private DateTime _started = DateTime.Now;
    private string? _error;
    private readonly List<double> _speedHistory = new();

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string? Detail { get; set; }
    public List<DownloadItem> Items { get; } = new();
    public CancellationTokenSource Cts { get; } = new();
    private CancellationTokenSource _pauseCts = new();
    private readonly ManualResetEventSlim _pauseGate = new(true);
    public CancellationToken PauseToken => _pauseCts.Token;
    public DateTime CreatedAt { get; } = DateTime.Now;

    /// <summary>本任务同时下载的文件数上限；0/未设时用设置里的全局线程数。</summary>
    public int MaxConcurrency { get; set; }

    public long Received { get => _received; set { _received = value; OnPropertyChanged(); } }
    public long Total { get => _total; set { _total = value; OnPropertyChanged(); OnPropertyChanged(nameof(Percent)); } }
    public double Speed { get => _speed; set { _speed = value; OnPropertyChanged(); } }
    public DownloadState State { get => _state; set { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsFinished)); } }
    public string Current { get => _current; set { _current = value; OnPropertyChanged(); } }
    public string? Error { get => _error; set { _error = value; OnPropertyChanged(); } }
    public DateTime Started { get => _started; set { _started = value; OnPropertyChanged(); } }
    public DateTime? FinishedAt { get; set; }

    public double Percent => Total > 0 ? Math.Clamp(Received * 100.0 / Total, 0, 100) : (State == DownloadState.Completed ? 100 : 0);
    public int CompletedCount => Items.Count(i => i.State == DownloadState.Completed);
    public bool IsFinished => State is DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled;
    public TimeSpan Eta => Speed > 1024 && Total > Received ? TimeSpan.FromSeconds((Total - Received) / Speed) : TimeSpan.Zero;

    /// <summary>当前活跃连接数（各文件分片连接之和）。</summary>
    public int ActiveConnections => Items.Where(i => i.State == DownloadState.Running).Sum(i => i.Connections);

    /// <summary>当前活跃分段数。</summary>
    public int ActiveSegments => Items.Where(i => i.State == DownloadState.Running).Sum(i => i.Segments);

    /// <summary>本次任务的平均速度（字节/秒），用于任务列表里给出实测值。</summary>
    public double AverageSpeed
    {
        get
        {
            var end = FinishedAt ?? DateTime.Now;
            var seconds = Math.Max(0.001, (end - Started).TotalSeconds);
            return Received / seconds;
        }
    }

    /// <summary>把当前速度（MB/s）记入曲线，最多保留 120 个采样点（约 30 秒）。</summary>
    public void PushSpeed(double bytesPerSecond)
    {
        lock (_speedHistory)
        {
            _speedHistory.Add(Math.Max(0, bytesPerSecond) / 1024.0 / 1024.0);
            if (_speedHistory.Count > 120) _speedHistory.RemoveRange(0, _speedHistory.Count - 120);
        }
    }

    public double[] SpeedSnapshot()
    {
        lock (_speedHistory) return _speedHistory.ToArray();
    }
    public string StateText => State switch
    {
        DownloadState.Waiting => "等待中",
        DownloadState.Running => "下载中",
        DownloadState.Paused => "已暂停",
        DownloadState.Completed => "已完成",
        DownloadState.Failed => "失败",
        DownloadState.Cancelled => "已取消",
        _ => ""
    };

    /// <summary>暂停：阻断后续文件，并中断当前传输（.qcpart 留在原位，恢复时用 Range 续传）。</summary>
    public void Pause()
    {
        if (IsFinished) return;
        _pauseGate.Reset();
        try { _pauseCts.Cancel(); } catch { }
        State = DownloadState.Paused;
        Speed = 0;
    }

    /// <summary>恢复：放开闸门并允许当前文件重新从头续传。</summary>
    public void Resume()
    {
        if (State != DownloadState.Paused) return;
        _pauseCts = new CancellationTokenSource();
        _pauseGate.Set();
        State = DownloadState.Running;
    }

    public async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        if (_pauseGate.IsSet) return;
        State = DownloadState.Paused;
        while (!_pauseGate.IsSet)
            await Task.Delay(150, ct);
    }

    public event Action<DownloadTask>? ProgressChangedInternal;

    internal void Notify()
    {
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(CompletedCount));
        ProgressChangedInternal?.Invoke(this);
    }
}

public sealed class DownloadService
{
    private static readonly HttpClient SharedHttp = FastHttp.Http;
    private readonly string _source;
    private int _threads;

    /// <summary>单个连接多久没收到数据就判定为停滞（镜像站常见）。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);
    private double _speedLimitMb;

    /// <summary>并发下载线程数。设置页拖滑杆会实时改这里，不用重启启动器。</summary>
    public int Threads
    {
        get => _threads;
        set => _threads = Math.Clamp(value, 1, 256);
    }

    /// <summary>
    /// 全局限速（MB/s，0 = 不限）。令牌桶是进程级共享的，
    /// 16 条分片连接加起来也只能拿到这个额度，不会被并发绕过。
    /// </summary>
    public double SpeedLimitMb
    {
        get => _speedLimitMb;
        set
        {
            _speedLimitMb = Math.Max(0, value);
            FastHttp.Limiter.SetLimit(_speedLimitMb);
        }
    }

    public DownloadService(string source = "auto", int threads = 85, double speedLimitMb = 0)
    {
        _source = source;
        Threads = threads;
        SpeedLimitMb = speedLimitMb;
    }

    public static HttpClient Http => SharedHttp;

    public DownloadTask CreateTask(string name, string? detail = null) => new() { Name = name, Detail = detail };

    // ------------------------------------------------------------------ 镜像处理

    /// <summary>
    /// 展开候选源：官方 + 国内镜像（BMCLAPI / MCIM 文件 CDN）。
    /// "auto" 把镜像一起放进来，由分片引擎探测竞速选最快的；
    /// 单流兜底仍按「官方 → 镜像」顺序依次尝试。
    /// </summary>
    public IEnumerable<string> ExpandUrls(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) yield break;
        var list = new List<string>();
        try
        {
            var uri = new Uri(url);
            var mirrored = _source is "auto" or "mirror" or "thirdparty" ? MirrorUrl(uri) : null;
            if (mirrored is not null && _source is "mirror" or "thirdparty")
            {
                list.Add(mirrored);
                list.Add(url);
            }
            else
            {
                list.Add(url);
                if (mirrored is not null) list.Add(mirrored);
            }
        }
        catch
        {
            list.Add(url);
        }
        foreach (var u in list) if (!string.IsNullOrWhiteSpace(u)) yield return u;
    }

    private static string? MirrorUrl(Uri uri)
    {
        if (uri.Host == "libraries.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/maven{uri.PathAndQuery}";
        if (uri.Host == "resources.download.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/assets{uri.PathAndQuery}";
        if (uri.Host.StartsWith("piston-", StringComparison.Ordinal) || uri.Host == "launcher.mojang.com")
            return $"https://bmclapi2.bangbang93.com{uri.PathAndQuery}";
        // Modrinth CDN：MCIM 提供同构文件路径（/data/{项目}/versions/{版本}/{文件名}）
        if (uri.Host is "cdn.modrinth.com" or "cdn-raw.modrinth.com")
        {
            var seg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (seg.Length >= 5 && seg[0] == "data" && seg[2] == "versions")
                return $"https://mod.mcimirror.top/data/{seg[1]}/versions/{seg[3]}/{seg[4]}";
        }
        return null;
    }

    // ------------------------------------------------------------------ 单文件下载

    /// <summary>
    /// 同一个目标路径在进程内串行化。资源索引里多个名字可能指向同一个 hash、
    /// 库列表也可能出现重复条目，并发写同一个 .qcpart 会直接触发
    /// 「The process cannot access the file ... because it is being used by another process」，
    /// 进而让整批下载失败、启动报「无法写入文件」。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> DestGates =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task DownloadFileAsync(DownloadItem item, Func<double, double, Task> onProgress, CancellationToken ct)
    {
        var key = item.Dest;
        try { key = Path.GetFullPath(item.Dest); } catch { }
        var gate = DestGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 前一个同路径的条目可能已经把它下好了，直接复用结果，避免重复下载与写冲突
            if (File.Exists(item.Dest))
            {
                var len = new FileInfo(item.Dest).Length;
                if (item.ExpectedSize is null or 0 || len == item.ExpectedSize)
                {
                    if (string.IsNullOrEmpty(item.Sha1) || await VerifySha1Async(item.Dest, item.Sha1, ct))
                    {
                        item.State = DownloadState.Completed;
                        item.Received = len;
                        item.Total = len;
                        return;
                    }
                }
            }
            await DownloadFileCoreAsync(item, onProgress, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task DownloadFileCoreAsync(DownloadItem item, Func<double, double, Task> onProgress, CancellationToken ct)
    {
        var urls = new List<string>();
        urls.AddRange(ExpandUrls(item.Url));
        urls.AddRange(item.AltUrls.Where(u => !urls.Contains(u)));

        if (File.Exists(item.Dest) && (item.ExpectedSize is null or 0 || new FileInfo(item.Dest).Length == item.ExpectedSize))
        {
            item.State = DownloadState.Completed;
            item.Received = new FileInfo(item.Dest).Length;
            item.Total = item.Received;
            if (!string.IsNullOrEmpty(item.Sha1) && !await VerifySha1Async(item.Dest, item.Sha1, ct))
            {
                File.Delete(item.Dest);
            }
            else return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(item.Dest)!);
        var partial = item.Dest + ".qcpart";
        Exception? last = null;

        // ---- 1) 分片并发 + 镜像竞速（大文件才走；小文件/不支持 Range 返回 NotApplicable）
        try
        {
            var outcome = await FastHttp.TrySegmentedDownloadAsync(item, urls, onProgress, ct);
            if (outcome == SegmentedOutcome.Completed)
            {
                if (await FinishPartAsync(item, partial, ct)) return;
                last = new IOException("文件大小或校验值不符");
            }
            else if (outcome == SegmentedOutcome.Failed)
            {
                // 分段全挂：预分配的空洞文件不能当单流残片用，清掉从头下
                FastHttp.CleanPart(partial);
                last = new IOException("分片下载失败");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.State = DownloadState.Cancelled;
            throw;
        }
        catch (Exception ex)
        {
            last = ex;
            FastHttp.CleanPart(partial);
            Log.Warn("Download", $"{Path.GetFileName(item.Dest)} 分片下载异常：{ex.Message}");
        }

        // ---- 2) 兜底：按镜像顺序单流下载（有界重试）
        foreach (var url in urls)
        {
            try
            {
                item.State = DownloadState.Running;
                var ok = await TryDownloadWithRetryAsync(url, item, partial, onProgress, ct);
                if (!ok) continue;
                if (await FinishPartAsync(item, partial, ct)) return;
                last = new IOException("文件大小或校验值不符");
                Log.Warn("Download", $"{Path.GetFileName(item.Dest)} 校验未通过，换下一个源");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                item.State = DownloadState.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                Log.Debug("Download", $"{url} 失败：{ex.Message}");
            }
        }

        item.State = DownloadState.Failed;
        item.Error = last?.Message ?? "所有下载源均不可用";
        throw new IOException($"下载失败：{item.DisplayName}（{item.Error}）", last);
    }

    /// <summary>校验 .qcpart 并转正；校验不过会把它连同分段状态一起删掉。</summary>
    private static async Task<bool> FinishPartAsync(DownloadItem item, string partial, CancellationToken ct)
    {
        if (!File.Exists(partial)) return false;

        // 大小先对一遍：有些源会「正常结束」但只给了半个文件，
        // 没带 SHA1 的条目就会把残缺文件当成功写进去。
        if (item.ExpectedSize is > 0 && new FileInfo(partial).Length != item.ExpectedSize)
        {
            var actual = new FileInfo(partial).Length;
            Log.Warn("Download", $"{Path.GetFileName(item.Dest)} 大小不符（期望 {item.ExpectedSize}，实际 {actual}），换源");
            FastHttp.CleanPart(partial);
            return false;
        }
        if (!string.IsNullOrEmpty(item.Sha1) && !await VerifySha1Async(partial, item.Sha1, ct))
        {
            Log.Warn("Download", $"SHA1 校验失败，换源：{Path.GetFileName(item.Dest)}");
            FastHttp.CleanPart(partial);
            return false;
        }
        if (File.Exists(item.Dest)) File.Delete(item.Dest);
        File.Move(partial, item.Dest);
        try { var side = FastHttp.SidecarPath(partial); if (File.Exists(side)) File.Delete(side); } catch { }
        item.State = DownloadState.Completed;
        item.Segments = 0;
        item.Connections = 0;
        item.Speed = 0;
        item.Received = new FileInfo(item.Dest).Length;
        item.Total = item.Received;
        return true;
    }

    /// <summary>目标文件被别的进程占用（例如同时开了两个启动器）时，短暂等待后重试。</summary>
    private async Task<bool> TryDownloadWithRetryAsync(string url, DownloadItem item, string partial,
        Func<double, double, Task> onProgress, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await TryDownloadAsync(url, item, partial, onProgress, ct);
            }
            catch (IOException ex) when (attempt < 3 && IsFileInUse(ex))
            {
                Log.Warn("Download", $"{Path.GetFileName(item.Dest)} 被其他进程占用，{300 * (attempt + 1)}ms 后重试");
                await Task.Delay(300 * (attempt + 1), ct);
            }
        }
    }

    private static bool IsFileInUse(Exception ex) =>
        ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
        (ex.HResult & 0xFFFF) is 0x20 or 0x21;

    private async Task<bool> TryDownloadAsync(string url, DownloadItem item, string partial, Func<double, double, Task> onProgress, CancellationToken ct)
    {
        var existing = 0L;
        try { if (File.Exists(partial)) existing = new FileInfo(partial).Length; } catch { existing = 0; }
        // 已经下完的残片直接当成品交给上层校验（Range 从文件尾开始会被 416 拒绝）
        if (item.ExpectedSize is > 0 && existing == item.ExpectedSize)
        {
            item.Received = existing;
            item.Total = existing;
            return true;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
        using var response = await SharedHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            // 服务器认为范围越界：残片可能已经完整，交给上层校验
            item.Received = existing;
            item.Total = existing;
            return true;
        }
        if (!response.IsSuccessStatusCode)
        {
            Log.Debug("Download", $"{url} 返回 {(int)response.StatusCode}");
            return false;
        }

        // 服务器不支持 Range → 只能从头下，先清掉残片
        var resumed = existing > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (existing > 0 && !resumed)
        {
            try { File.Delete(partial); } catch { }
            existing = 0;
        }

        // 有些镜像会返回畸形的 Content-Length（例如带多余分隔符），
        // 直接读这个属性会抛 "Unable to parse number."，所以必须兜住。
        long total = item.ExpectedSize ?? 0;
        try
        {
            var len = response.Content.Headers.ContentLength;
            if (len is > 0) total = len.Value + existing;
        }
        catch (Exception ex)
        {
            Log.Debug("Download", $"Content-Length 解析失败，按未知长度处理：{ex.Message}");
        }
        item.Total = total;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        // 1MB 缓冲：小包直写磁盘会把 IOPS 打满（机械盘尤其明显），攒大块再落盘。
        await using var output = new FileStream(partial, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);

        var buffer = new byte[256 * 1024];
        long received = existing;
        item.Received = received;
        item.Segments = 1;
        item.Connections = 1;
        item.Mirror ??= new Uri(url).Host;
        var sw = Stopwatch.StartNew();
        var lastReport = 0L;
        var speedWindow = new SpeedWindow(1.0);

        // 停滞看门狗：镜像站经常连上之后不发数据，没有这个会在界面上「假死」很久。
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        while (true)
        {
            int n;
            try
            {
                stall.CancelAfter(StallTimeout);       // 每读到一次就续期
                n = await input.ReadAsync(buffer, stall.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"连接停滞超过 {StallTimeout.TotalSeconds:F0} 秒（已下载 {received} 字节），已切换下载源");
            }
            if (n == 0) break;
            // 全局限速：单流也走同一个令牌桶，否则并发一开限速就形同虚设
            await FastHttp.Limiter.AcquireAsync(n, ct);
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            received += n;
            item.Received = received;
            if (sw.ElapsedMilliseconds - lastReport > 200)
            {
                lastReport = sw.ElapsedMilliseconds;
                item.Speed = speedWindow.Sample(received);
                await onProgress(received, total);
            }
        }
        await output.FlushAsync(ct);
        sw.Stop();
        item.Speed = 0;
        if (received == 0)
            throw new IOException("服务器返回了空内容（镜像可能只给了错误页）");
        await onProgress(received, total);
        return true;
    }

    /// <summary>
    /// 校验文件 SHA1。IO 异常（文件被占用、读不到）直接抛出，不能当成「校验不通过」——
    /// 以前这里 catch 全部返回 false，调用方就会把好好的文件删掉重下。
    ///
    /// 用 SHA1 是 Mojang 版本清单（version.json / asset index）只给 SHA1，属于协议约定，
    /// 换成 SHA256 就没有可比的期望值了。
    /// </summary>
#pragma warning disable CA5350 // 协议要求 SHA1，不是为了抗碰撞
    public static async Task<bool> VerifySha1Async(string file, string expectedSha1, CancellationToken ct)
    {
        await using var fs = File.OpenRead(file);
        var hash = await SHA1.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).Equals(expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
    }
#pragma warning restore CA5350

    // ------------------------------------------------------------------ 批量（任务）

    /// <summary>并发执行任务中的全部下载条目，实时汇总进度。</summary>
    public async Task RunTaskAsync(DownloadTask task, CancellationToken? externalCt = null)
    {
        // 外部取消必须和任务自身的取消联动：之前 externalCt 完全没被使用，
        // 调用方（关窗口 / 切页面）取消之后下载还在后台跑，进度条却已经销毁。
        using var linkedCts = externalCt is { CanBeCanceled: true } outer
            ? CancellationTokenSource.CreateLinkedTokenSource(task.Cts.Token, outer)
            : null;
        var ct = linkedCts?.Token ?? task.Cts.Token;
        task.State = DownloadState.Running;
        task.Started = DateTime.Now;
        task.Error = null;
        foreach (var it in task.Items) if (it.State != DownloadState.Completed) it.State = DownloadState.Waiting;

        task.Total = task.Items.Sum(i => i.ExpectedSize ?? Math.Max(i.Total, 0));
        if (task.Total <= 0) task.Total = task.Items.Count;

        var failed = new List<DownloadItem>();
        var concurrency = Math.Clamp(task.MaxConcurrency > 0 ? task.MaxConcurrency : _threads, 1, 256);
        using var sem = new SemaphoreSlim(concurrency);
        var stopwatch = Stopwatch.StartNew();
        using var pumpCts = new CancellationTokenSource();

        // DNS / TLS 预热：正式开工前先把各主机名的连接握好，第一个文件不用再等 1~3 秒
        FastHttp.Prewarm(task.Items.Select(i => i.Url));

        var pump = Task.Run(async () =>
        {
            var speed = new SpeedWindow(1.0);
            while (!pumpCts.IsCancellationRequested)
            {
                var received = task.Items.Sum(i => i.Received);
                task.Received = received;
                var total = task.Items.Sum(i => i.Total > 0 ? i.Total : (i.ExpectedSize ?? 0));
                if (total > 0) task.Total = total;

                // 最近 1 秒的字节差：各连接自报速度会有相位差，加起来会跳；
                // 统一由任务口径采样，曲线和 ETA 才可信。
                task.Speed = speed.Sample(received);
                task.PushSpeed(task.Speed);

                var running = task.Items.FirstOrDefault(i => i.State == DownloadState.Running);
                if (running is not null) task.Current = running.DisplayName;
                task.Notify();
                try { await Task.Delay(200, pumpCts.Token); } catch { break; }
            }
        });

        var work = task.Items.Select(async item =>
        {
            while (!ct.IsCancellationRequested)
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                var retry = false;
                try
                {
                    if (ct.IsCancellationRequested) return;
                    await task.WaitWhilePausedAsync(ct);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, task.PauseToken);
                    try
                    {
                        await DownloadFileAsync(item, (_, _) => Task.CompletedTask, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // 暂停导致的中断：保留 .qcpart，恢复后继续
                        item.State = DownloadState.Waiting;
                        item.Speed = 0;
                        retry = true;
                    }
                }
                catch (OperationCanceledException) { item.State = DownloadState.Cancelled; }
                catch (Exception ex)
                {
                    item.State = DownloadState.Failed;
                    item.Error = ex.Message;
                    lock (failed) failed.Add(item);
                    Log.Warn("Download", $"{item.DisplayName}：{ex.Message}");
                }
                finally { sem.Release(); }

                if (!retry || ct.IsCancellationRequested) return;
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(work);
            task.Received = task.Items.Sum(i => i.Received);
            task.Speed = 0;
            // 被用户取消的任务不能算「完成」：之前 failed 为空就标 Completed，
            // 界面会显示成功、实际一堆文件没下。
            task.State = failed.Count > 0 ? DownloadState.Failed
                : ct.IsCancellationRequested ? DownloadState.Cancelled
                : DownloadState.Completed;
            if (failed.Count > 0) task.Error = $"{failed.Count} 个文件下载失败";
            task.FinishedAt = DateTime.Now;
            Log.Info("Download", $"任务「{task.Name}」完成：{task.CompletedCount}/{task.Items.Count}，" +
                                 $"用时 {stopwatch.Elapsed:mm\\:ss}，平均 {task.AverageSpeed / 1024 / 1024:F2} MB/s");
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Cancelled;
            task.FinishedAt = DateTime.Now;
        }
        finally
        {
            pumpCts.Cancel();
            try { await pump; } catch { }
            task.Speed = 0;
            task.Notify();
        }
    }

    // ------------------------------------------------------------------ 通用下载器辅助

    /// <summary>直链探测结果：推导出来的文件名 + 服务器声明的字节数（未知为 0）。</summary>
    public sealed record RemoteFile(string Name, long Size);

    /// <summary>
    /// 给「链接下载」用：一次 HEAD 同时拿到文件名与大小。
    ///
    /// 文件名优先取 Content-Disposition，其次 URL 最后一段（已解码），再不行按主机名兜底。
    /// 大小拿到后写进 DownloadItem.ExpectedSize，后面的分片判定就少一次往返，
    /// 进度条也不会先显示「0 / 0」再跳。
    /// </summary>
    public static async Task<RemoteFile> InspectAsync(string url, CancellationToken ct = default)
    {
        string? name = null;
        long size = 0;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.ExpectContinue = false;
            using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode)
            {
                size = resp.Content.Headers.ContentLength ?? 0;
                var cd = resp.Content.Headers.ContentDisposition;
                name = cd?.FileNameStar ?? cd?.FileName;
                if (!string.IsNullOrEmpty(name)) name = name!.Trim('"', ' ');
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        if (string.IsNullOrWhiteSpace(name)) name = NameFromUrl(url);
        return new RemoteFile(SanitizeFileName(name!), size);
    }

    /// <summary>从 URL 抠文件名：/a/b/iris-fabric-1.8.14.jar → iris-fabric-1.8.14.jar。</summary>
    public static string NameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var last = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last) && last.Contains('.'))
                return Uri.UnescapeDataString(last);
            return (string.IsNullOrWhiteSpace(uri.Host) ? "download" : uri.Host) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bin";
        }
        catch
        {
            return "download-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bin";
        }
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var clean = new string(chars).Trim().Trim('.');
        if (clean.Length == 0) clean = "download.bin";
        if (clean.Length > 160) clean = clean[..160];
        return clean;
    }

    /// <summary>下载到内存（用于小文件，如版本清单）。</summary>
    public async Task<string> GetStringAsync(string url, CancellationToken ct = default, int retries = 3)
    {
        Exception? last = null;
        foreach (var u in ExpandUrls(url))
        {
            for (var i = 0; i < retries; i++)
            {
                try
                {
                    // 共享 HttpClient 没有整体超时（大文件要能一直下），JSON 这种小请求单独设上限，
                    // 免得不回包的镜像把安装流程永远挂住。
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(30));
                    using var resp = await SharedHttp.GetAsync(u, attempt.Token);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync(attempt.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    await Task.Delay(400 * (i + 1), ct);
                }
            }
        }
        throw new HttpRequestException($"请求失败：{url}", last);
    }

    public async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default, int retries = 3)
    {
        Exception? last = null;
        foreach (var u in ExpandUrls(url))
        {
            for (var i = 0; i < retries; i++)
            {
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(30));
                    using var resp = await SharedHttp.GetAsync(u, attempt.Token);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsByteArrayAsync(attempt.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    await Task.Delay(400 * (i + 1), ct);
                }
            }
        }
        throw new HttpRequestException($"请求失败：{url}", last);
    }

    // ------------------------------------------------------------------ 解压

    public static void ExtractZip(string zipPath, string destDir, bool overwrite = true)
    {
        Directory.CreateDirectory(destDir);
        var root = Path.GetFullPath(destDir);
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && !entry.FullName.EndsWith('/')) continue;
            var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            // zip slip 防护：条目名里写 ../ 或绝对路径就能把文件释放到目标目录之外，
            // 一律丢弃并留日志（以前是静默 continue，出问题时完全查不到线索）。
            if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn("Download", $"跳过越界的压缩条目：{entry.FullName}");
                continue;
            }
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!overwrite && File.Exists(target)) continue;
            using (var src = entry.Open())
            using (var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                src.CopyTo(dst);
        }
    }
}

public sealed class MinecraftLibrary
{
    public string Name { get; set; } = "";
    public DownloadsInfo? Downloads { get; set; }
    public Dictionary<string, string>? Natives { get; set; }
    public List<Rule>? Rules { get; set; }
    public string? Url { get; set; }

    public sealed class DownloadsInfo
    {
        public ArtifactInfo? Artifact { get; set; }
        public Dictionary<string, ArtifactInfo>? Classifiers { get; set; }
        public string? GetSha1(string? classifier) =>
            classifier is null ? Artifact?.Sha1 : Classifiers is not null && Classifiers.TryGetValue(classifier, out var a) ? a.Sha1 : null;
    }

    public sealed class ArtifactInfo
    {
        public string Path { get; set; } = "";
        public string Sha1 { get; set; } = "";
        public long Size { get; set; }
        public string Url { get; set; } = "";
    }
}
