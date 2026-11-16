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

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string? Detail { get; set; }
    public List<DownloadItem> Items { get; } = new();
    public CancellationTokenSource Cts { get; } = new();
    private CancellationTokenSource _pauseCts = new();
    private readonly ManualResetEventSlim _pauseGate = new(true);
    public CancellationToken PauseToken => _pauseCts.Token;
    public DateTime CreatedAt { get; } = DateTime.Now;

    public long Received { get => _received; set { _received = value; OnPropertyChanged(); } }
    public long Total { get => _total; set { _total = value; OnPropertyChanged(); OnPropertyChanged(nameof(Percent)); } }
    public double Speed { get => _speed; set { _speed = value; OnPropertyChanged(); } }
    public DownloadState State { get => _state; set { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsFinished)); } }
    public string Current { get => _current; set { _current = value; OnPropertyChanged(); } }
    public string? Error { get => _error; set { _error = value; OnPropertyChanged(); } }
    public DateTime Started { get => _started; set { _started = value; OnPropertyChanged(); } }

    public double Percent => Total > 0 ? Math.Clamp(Received * 100.0 / Total, 0, 100) : (State == DownloadState.Completed ? 100 : 0);
    public int CompletedCount => Items.Count(i => i.State == DownloadState.Completed);
    public bool IsFinished => State is DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled;
    public TimeSpan Eta => Speed > 1024 && Total > Received ? TimeSpan.FromSeconds((Total - Received) / Speed) : TimeSpan.Zero;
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
    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private readonly string _source;
    private int _threads;

    /// <summary>单个连接多久没收到数据就判定为停滞（镜像站常见）。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);
    private readonly double _speedLimit;

    /// <summary>并发下载线程数。设置页拖滑杆会实时改这里，不用重启启动器。</summary>
    public int Threads
    {
        get => _threads;
        set => _threads = Math.Clamp(value, 1, 256);
    }

    public DownloadService(string source = "auto", int threads = 85, double speedLimitMb = 0)
    {
        _source = source;
        Threads = threads;
        _speedLimit = speedLimitMb;
    }

    public static HttpClient Http => SharedHttp;

    [SuppressMessage("Reliability", "CA2000", Justification = "SocketsHttpHandler 的所有权交给 HttpClient，由它的 Dispose 释放。")]
    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 256,
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QuartzcraftLauncher/1.0 (C# Avalonia)");
        return client;
    }

    public DownloadTask CreateTask(string name, string? detail = null) => new() { Name = name, Detail = detail };

    // ------------------------------------------------------------------ 镜像处理

    public IEnumerable<string> ExpandUrls(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) yield break;
        var list = new List<string>();
        try
        {
            var uri = new Uri(url);
            if (_source == "mirror" || _source == "auto")
            {
                // Mojang 资源走国内镜像（仅在启用镜像时）
                if (uri.Host is "libraries.minecraft.net" or "resources.download.minecraft.net" or "piston-data.mojang.com" or "launcher.mojang.com" or "piston-meta.mojang.com")
                {
                    var mirrored = _source == "mirror" ? MirrorUrl(uri) : null;
                    if (mirrored is null && _source == "auto")
                    {
                        list.Add(url);
                    }
                    else if (mirrored is not null && _source == "mirror")
                    {
                        list.Add(mirrored);
                        list.Add(url);
                    }
                    else
                    {
                        list.Add(url);
                    }
                }
                else list.Add(url);
            }
            else list.Add(url);
        }
        catch
        {
            list.Add(url);
        }
        foreach (var u in list) if (!string.IsNullOrWhiteSpace(u)) yield return u;
    }

    private static string MirrorUrl(Uri uri)
    {
        if (uri.Host == "libraries.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/maven{uri.PathAndQuery}";
        if (uri.Host == "resources.download.minecraft.net")
            return $"https://bmclapi2.bangbang93.com/assets{uri.PathAndQuery}";
        if (uri.Host.StartsWith("piston-", StringComparison.Ordinal) || uri.Host == "launcher.mojang.com")
            return $"https://bmclapi2.bangbang93.com{uri.PathAndQuery}";
        return null!;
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

        foreach (var url in urls)
        {
            try
            {
                item.State = DownloadState.Running;
                var ok = await TryDownloadWithRetryAsync(url, item, partial, onProgress, ct);
                if (!ok) continue;
                // 大小先对一遍：有些源会「正常结束」但只给了半个文件，
                // 没带 SHA1 的条目就会把残缺文件当成功写进去。
                if (item.ExpectedSize is > 0 && new FileInfo(partial).Length != item.ExpectedSize)
                {
                    var actual = new FileInfo(partial).Length;
                    last = new IOException($"文件大小不符（期望 {item.ExpectedSize}，实际 {actual}）");
                    Log.Warn("Download", $"{Path.GetFileName(item.Dest)} 大小不符，换下一个源");
                    File.Delete(partial);
                    continue;
                }
                if (!string.IsNullOrEmpty(item.Sha1) && !await VerifySha1Async(partial, item.Sha1, ct))
                {
                    Log.Warn("Download", $"SHA1 校验失败，重试：{Path.GetFileName(item.Dest)}");
                    last = new IOException("文件校验失败");
                    File.Delete(partial);
                    continue;
                }
                if (File.Exists(item.Dest)) File.Delete(item.Dest);
                File.Move(partial, item.Dest);
                item.State = DownloadState.Completed;
                return;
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
        await using var output = new FileStream(partial, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);

        var buffer = new byte[1 << 16];
        long received = existing;
        item.Received = received;
        var sw = Stopwatch.StartNew();
        var lastReport = 0L;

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
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            received += n;
            item.Received = received;
            if (_speedLimit > 0)
            {
                var expectedMs = (received - existing) / (_speedLimit * 1024 * 1024) * 1000.0;
                if (sw.Elapsed.TotalMilliseconds < expectedMs)
                    await Task.Delay(TimeSpan.FromMilliseconds(expectedMs - sw.Elapsed.TotalMilliseconds), ct);
            }
            if (sw.ElapsedMilliseconds - lastReport > 200)
            {
                lastReport = sw.ElapsedMilliseconds;
                var speed = (received - existing) / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                item.Speed = speed;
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
        using var sem = new SemaphoreSlim(_threads);
        var stopwatch = Stopwatch.StartNew();
        using var pumpCts = new CancellationTokenSource();

        var pump = Task.Run(async () =>
        {
            while (!pumpCts.IsCancellationRequested)
            {
                task.Received = task.Items.Sum(i => i.Received);
                var total = task.Items.Sum(i => i.Total > 0 ? i.Total : (i.ExpectedSize ?? 0));
                if (total > 0) task.Total = total;
                task.Speed = task.Items.Sum(i => i.Speed);
                var running = task.Items.FirstOrDefault(i => i.State == DownloadState.Running);
                if (running is not null) task.Current = running.DisplayName;
                task.Notify();
                try { await Task.Delay(250, pumpCts.Token); } catch { break; }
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
            Log.Info("Download", $"任务「{task.Name}」完成：{task.CompletedCount}/{task.Items.Count}，用时 {stopwatch.Elapsed:mm\\:ss}");
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Cancelled;
        }
        finally
        {
            pumpCts.Cancel();
            try { await pump; } catch { }
            task.Speed = 0;
            task.Notify();
        }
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
                    using var resp = await SharedHttp.GetAsync(u, ct);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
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
                    using var resp = await SharedHttp.GetAsync(u, ct);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsByteArrayAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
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
