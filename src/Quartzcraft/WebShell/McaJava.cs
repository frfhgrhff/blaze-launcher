using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>Java 区块引擎的会话在「请求发出之前」就已经失联（没有任何写入发生，调用方可以安全回退 C#）。</summary>
public sealed class McaJavaDeadException : IOException
{
    public McaJavaDeadException(string message) : base(message) { }
}

/// <summary>
/// 区块编辑器的 Java 引擎（native/java/qc-mca → Assets/java/qc-mca.jar）的持久会话。
/// 一个「维度 region 目录 + 存档根目录」对应一个 java 进程：stdin 逐行写 JSON 请求、stdout 逐行读 JSON 响应；
/// 会话进程内保留区块摘要缓存、撤销栈和剪贴板，写盘前由 Java 侧备份到 &lt;存档&gt;/backups/。
/// 找不到 Java / jar 或设置 QC_NO_MCA_JAVA=1 时由调用方回退到原来的 C# ChunkMap 实现。
/// </summary>
public sealed class McaJavaSession : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly Process _proc;
#pragma warning disable CA2213 // SemaphoreSlim 不持有系统资源；会话作废时可能有请求正卡在等待/超时上，故意不 Dispose
    private readonly SemaphoreSlim _gate = new(1, 1);
#pragma warning restore CA2213
    private readonly Task _stderrPump;
    private int _dead;

    public string RegionDir { get; }
    public string WorldDir { get; }
    public string Key { get; }
    public bool Alive => Volatile.Read(ref _dead) == 0 && !SafeHasExited();

    private McaJavaSession(Process proc, string regionDir, string worldDir, string key)
    {
        _proc = proc;
        RegionDir = regionDir;
        WorldDir = worldDir;
        Key = key;
        _stderrPump = Task.Run(PumpStderrAsync);
    }

    /// <summary>设置 QC_NO_MCA_JAVA=1 强制回退 C# 引擎（排查问题 / A/B 对比用）。</summary>
    public static bool Disabled => string.Equals(Environment.GetEnvironmentVariable("QC_NO_MCA_JAVA"), "1", StringComparison.Ordinal);

    /// <summary>jar 位置：与 exe 同目录的 Assets\java\qc-mca.jar（csproj 以 Content 复制到输出目录）。</summary>
    public static string? JarPath
    {
        get
        {
            var p = Path.Combine(AppContext.BaseDirectory, "Assets", "java", "qc-mca.jar");
            return File.Exists(p) ? p : null;
        }
    }

    private bool SafeHasExited()
    {
        try { return _proc.HasExited; } catch { return true; }
    }

    /// <summary>可用的 java 可执行文件候选：QC_MCA_JAVA 指定 → 启动器已探测到的运行时 → PATH 里的 java。</summary>
    private static string[] JavaCandidates(JavaService? java)
    {
        var list = new List<string>();
        var env = Environment.GetEnvironmentVariable("QC_MCA_JAVA");
        if (!string.IsNullOrWhiteSpace(env)) list.Add(env.Trim().Trim('"'));
        try
        {
            foreach (var j in java?.Cached ?? Array.Empty<JavaRuntime>())
                if (!string.IsNullOrWhiteSpace(j.Path) && File.Exists(j.Path)) list.Add(j.Path);
        }
        catch { }
        list.Add(JavaService.ExeName);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// 启动一个会话并做一次 load 预热（会话内的区块摘要、区域文件句柄要靠 load 建立）。
    /// 返回 (会话, 预热时的 load 响应)；全部候选 Java 都不可用时返回 (null, null)。
    /// </summary>
    public static async Task<(McaJavaSession? Session, JsonElement? Load)> TryStartAsync(string regionDir, string worldDir, JavaService? java)
    {
        if (Disabled) return (null, null);
        var jar = JarPath;
        if (jar is null)
        {
            Log.Warn("McaJava", "未找到 Assets/java/qc-mca.jar，回退 C# 引擎");
            return (null, null);
        }
        var errors = new List<string>();
        foreach (var exe in JavaCandidates(java))
        {
            Process? proc = null;
            McaJavaSession? session = null;
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = Utf8NoBom,
                    StandardOutputEncoding = Utf8NoBom,
                    StandardErrorEncoding = Utf8NoBom,
                    WorkingDirectory = Path.GetDirectoryName(jar)!,
                };
                psi.ArgumentList.Add("-Xmx512m");
                psi.ArgumentList.Add("-Dfile.encoding=UTF-8");
                psi.ArgumentList.Add("-jar");
                psi.ArgumentList.Add(jar);
                psi.ArgumentList.Add("session");
                psi.ArgumentList.Add(regionDir);
                psi.ArgumentList.Add(worldDir);
                proc = new Process { StartInfo = psi };
                if (!proc.Start()) { errors.Add(exe + "：进程未能启动"); proc.Dispose(); proc = null; continue; }
                session = new McaJavaSession(proc, regionDir, worldDir, regionDir.ToLowerInvariant());
                proc = null;   // 归会话所有
                JsonElement load;
                try
                {
                    load = await session.SendAsync(new Dictionary<string, object?> { ["cmd"] = "load" }, 120000).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add(exe + "：" + ex.Message);
                    session.Dispose();
                    session = null;
                    continue;
                }
                if (IsOk(load)) return (session, load);
                errors.Add(exe + "：" + ErrorOf(load, "load 失败"));
                session.Dispose();
                session = null;
            }
            catch (Exception ex)
            {
                errors.Add(exe + "：" + ex.Message);
                try { session?.Dispose(); } catch { }
                try { proc?.Dispose(); } catch { }
            }
        }
        Log.Warn("McaJava", "Java 区块引擎不可用，回退 C# 引擎：" + string.Join("；", errors));
        return (null, null);
    }

    public static bool IsOk(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    public static string ErrorOf(JsonElement e, string fallback)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString())) return err.GetString()!;
            if (e.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(msg.GetString())) return msg.GetString()!;
        }
        return fallback;
    }

    /// <summary>发送一条请求并读取一行响应。返回的 JsonElement 已 Clone，与 JsonDocument 生命周期无关。</summary>
    public async Task<JsonElement> SendAsync(Dictionary<string, object?> request, int timeoutMs, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _dead) != 0 || SafeHasExited()) { MarkDead(); throw new McaJavaDeadException("Java 区块引擎会话已结束"); }
        var json = JsonSerializer.Serialize(request, JsonOpts);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _dead) != 0 || SafeHasExited()) { MarkDead(); throw new McaJavaDeadException("Java 区块引擎已退出"); }
            try
            {
                await _proc.StandardInput.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
                await _proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MarkDead();
                throw new IOException("写入 Java 区块引擎失败：" + ex.Message, ex);
            }
            string? line;
            try
            {
                var read = _proc.StandardOutput.ReadLineAsync(ct).AsTask();
                line = await read.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                MarkDead();
                throw new TimeoutException($"Java 区块引擎 {timeoutMs} ms 内没有响应，已终止会话");
            }
            catch (OperationCanceledException)
            {
                MarkDead();
                throw;
            }
            if (line is null)
            {
                MarkDead();
                throw new IOException("Java 区块引擎意外退出（未返回结果）");
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                MarkDead();
                throw new IOException("Java 区块引擎返回了无法解析的内容：" + ex.Message, ex);
            }
        }
        finally { _gate.Release(); }
    }

    private void MarkDead()
    {
        if (Interlocked.Exchange(ref _dead, 1) != 0) return;
        try { _proc.StandardInput.Close(); } catch { }
        try { if (!SafeHasExited()) _proc.Kill(); } catch { }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            while (true)
            {
                var line = await _proc.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                if (line.Length > 0) Log.Warn("McaJava", line);
            }
        }
        catch { /* 进程退出 / 管道关闭 */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _dead, 1) == 0)
        {
            try
            {
                if (!SafeHasExited())
                {
                    try
                    {
                        _proc.StandardInput.WriteLine("{\"cmd\":\"shutdown\"}");
                        _proc.StandardInput.Close();
                    }
                    catch { }
                    if (!_proc.WaitForExit(1500))
                    {
                        try { _proc.Kill(); } catch { }
                    }
                }
            }
            catch { }
        }
        try { _proc.Dispose(); } catch { }
        try { _stderrPump.Wait(400); } catch { }
    }
}
