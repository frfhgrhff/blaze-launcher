using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 命令行自检 / 实测入口（不启动界面）：
///
///   BreezeLauncher.exe --filter-selftest          兼容性判定自检
///   BreezeLauncher.exe --dlbench                  普通资源 ×3 + 大文件分片实测
///   BreezeLauncher.exe --install-bench 1.20.1 D:\qc-bench-install
///                                                真跑一次版本安装并计时
///
/// 输出同时写到控制台与 %TEMP%\qc-bench.txt（可用 QC_BENCH_OUT 覆盖），
/// 因为 WinExe 从资源管理器启动时没有控制台，光靠 Console 看不到。
/// </summary>
public static class DownloadBench
{
    private static string OutFile =>
        Environment.GetEnvironmentVariable("QC_BENCH_OUT") ?? Path.Combine(Path.GetTempPath(), "qc-bench.txt");

    private static readonly object SayGate = new();

    public static void Say(string line)
    {
        lock (SayGate)
        {
            try { Console.WriteLine(line); Console.Out.Flush(); } catch { }
            try { File.AppendAllText(OutFile, line + Environment.NewLine); } catch { }
        }
    }

    private static void ResetOut()
    {
        try { File.WriteAllText(OutFile, ""); } catch { }
    }

    public static int FilterSelfTest()
    {
        ResetOut();
        return ResourceFilter.SelfTest(Say);
    }

    /// <summary>
    /// 线上验证「按实例筛选」：同一份 Modrinth 搜索，对比「不带条件」与「带 game_versions / loaders」，
    /// 再对不带条件的结果逐条判定，打印「兼容 / 不兼容 + 原因」。
    /// </summary>
    public static async Task<int> RunFilterLiveAsync(string mcVersion, string loader)
    {
        ResetOut();
        var target = new ResourceTarget($"实例 {mcVersion}-{ResourceTarget.Pretty(loader)}", mcVersion, new[] { loader });
        Say($"==== 按实例筛选线上验证：{target.Condition} ====");

        var api = new ModrinthService();
        var plain = await api.SearchAsync("", "mod", null, null, 10, 0, "downloads", CancellationToken.None);
        var filtered = await api.SearchAsync("", "mod", loader, mcVersion, 10, 0, "downloads", CancellationToken.None);

        Say($"Modrinth 搜索（按下载量，前 10）：全部版本 {plain.Count} 条 / 只看兼容 {filtered.Count} 条");
        Say("");
        Say("【全部版本】本地逐条判定：");
        foreach (var h in plain)
        {
            var loaders = ResourceFilter.PickLoaders(h.Categories);
            var verdict = ResourceFilter.Judge(target, h.Versions, loaders, h.ProjectType);
            Say($"  {(verdict.Ok ? "兼容  " : "不兼容")} {h.Title}（{string.Join(",", loaders)}；{ResourceFilter.DescribeVersions(h.Versions)}）" +
                (verdict.Reason is null ? "" : $"\n           原因：{verdict.Reason}"));
        }
        Say("");
        Say("【只看兼容】服务端过滤后的结果：");
        foreach (var h in filtered)
            Say($"  兼容   {h.Title}（{string.Join(",", ResourceFilter.PickLoaders(h.Categories))}；{ResourceFilter.DescribeVersions(h.Versions)}）");

        var wrong = filtered.Where(h =>
        {
            var v = ResourceFilter.Judge(target, h.Versions, ResourceFilter.PickLoaders(h.Categories), h.ProjectType);
            return !v.Ok;
        }).ToList();
        Say("");
        Say(wrong.Count == 0
            ? "一致性检查通过：服务端返回的每一条，本地判定也都兼容。"
            : $"⚠ 有 {wrong.Count} 条被服务端过滤后仍被判不兼容：{string.Join(", ", wrong.Select(h => h.Title))}");
        return wrong.Count == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ 下载实测

    private const string FallbackSmallUrl =
        "https://cdn.modrinth.com/data/YL57xq9U/versions/bAo1Qhte/iris-fabric-1.8.14-beta.1%2Bmc1.21.1.jar";

    public static async Task<int> RunDownloadBenchAsync(int runs = 3)
    {
        ResetOut();
        Say($"==== 下载实测 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====");
        Say($"运行时 {Environment.Version} / {Environment.OSVersion}");

        // 把 Download 分类的日志（含 range=true）同步打印出来，作为分片真的走到的证据
        Log.OnLog += entry =>
        {
            if (entry.Category is "Download" or "Install") Say("  LOG " + entry.Text);
        };

        var svc = new DownloadService("auto", 85, 0);
        var dir = Path.Combine(Path.GetTempPath(), "qc-dlbench");
        Directory.CreateDirectory(dir);

        var failures = 0;

        // ---- 1) 普通资源（1~5MB 模组）连续下载 3 次
        var small = await ResolveSmallAsync(svc);
        Say("");
        Say($"[小文件] {small.Name}  {small.Size:N0} 字节  {small.Url}");

        var times = new List<double>();
        for (var i = 1; i <= runs; i++)
        {
            var dest = Path.Combine(dir, $"small-{i}-{small.Name}");
            TryDelete(dest);
            var item = new DownloadItem
            {
                Url = small.Url, Dest = dest, DisplayName = small.Name,
                ExpectedSize = small.Size > 0 ? small.Size : null,
            };
            var sw = Stopwatch.StartNew();
            try
            {
                await svc.DownloadFileAsync(item, (_, _) => Task.CompletedTask, CancellationToken.None);
                sw.Stop();
                var bytes = new FileInfo(dest).Length;
                var secs = sw.Elapsed.TotalSeconds;
                var speed = bytes / Math.Max(secs, 0.0001) / 1024 / 1024;
                times.Add(secs);
                Say($"  第 {i} 次：{bytes:N0} 字节 / {sw.ElapsedMilliseconds} ms / {speed:F2} MB/s" +
                    $"（状态 {item.State}，镜像 {item.Mirror ?? "-"}）");
            }
            catch (Exception ex)
            {
                failures++;
                Say($"  第 {i} 次失败：{ex.Message}");
            }
        }
        if (times.Count > 0)
            Say($"  中位数：{Median(times):F2} s（目标 ≤10 s，兜底 ≤15 s）");

        // ---- 2) 大文件分片（1.21.11 客户端 jar，≥30MB）
        var big = await ResolveBigAsync();
        Say("");
        if (big is null)
        {
            Say("[大文件] 没能取到 ≥30MB 的公开直链，跳过（如实记录，不编造数据）");
        }
        else
        {
            Say($"[大文件] {big.Name}  {big.Size:N0} 字节  {big.Url}");
            var dest = Path.Combine(dir, "big-" + big.Name);
            TryDelete(dest);
            var item = new DownloadItem
            {
                Url = big.Url, Dest = dest, DisplayName = big.Name,
                ExpectedSize = big.Size > 0 ? big.Size : null,
            };
            // 完成时 Segments 会被清零，峰值要自己记，才能证明分片真的跑过
            var peakSegments = 0;
            var peakConnections = 0;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DownloadItem.Segments)) peakSegments = Math.Max(peakSegments, item.Segments);
                if (e.PropertyName == nameof(DownloadItem.Connections)) peakConnections = Math.Max(peakConnections, item.Connections);
            };
            var sw = Stopwatch.StartNew();
            try
            {
                await svc.DownloadFileAsync(item, (_, _) => Task.CompletedTask, CancellationToken.None);
                sw.Stop();
                var bytes = new FileInfo(dest).Length;
                var secs = sw.Elapsed.TotalSeconds;
                Say($"  完成：{bytes:N0} 字节 / {sw.ElapsedMilliseconds} ms / " +
                    $"{bytes / Math.Max(secs, 0.0001) / 1024 / 1024:F2} MB/s（峰值分片 {peakSegments} 段 / 峰值连接 {peakConnections}，镜像 {item.Mirror ?? "-"}）");
                if (peakSegments < 2) { failures++; Say("  ⚠ 分片数为 0/1，说明走的是单流，未验证 Range 分支"); }
            }
            catch (Exception ex)
            {
                failures++;
                Say($"  失败：{ex.Message}");
            }
        }

        Say("");
        Say(failures == 0 ? "实测结束：全部成功" : $"实测结束：{failures} 项失败");
        return failures;
    }

    private sealed record BenchFile(string Name, string Url, long Size);

    /// <summary>挑一个真实存在的 1~5MB 模组 jar（Iris，1.21.1 / Fabric）。</summary>
    private static async Task<BenchFile> ResolveSmallAsync(DownloadService svc)
    {
        var urls = new[]
        {
            "https://api.modrinth.com/v2/project/iris/version?loaders=%5B%22fabric%22%5D&game_versions=%5B%221.21.1%22%5D",
        };
        foreach (var url in urls)
        {
            try
            {
                var json = await svc.GetStringAsync(url, CancellationToken.None);
                var file = PickFile(json, 1024 * 1024, 5L * 1024 * 1024);
                if (file is not null) return file;
            }
            catch (Exception ex)
            {
                Say("  查询 Modrinth 失败，用内置直链兜底：" + ex.Message);
            }
        }
        return new BenchFile("iris-fabric-1.8.14-beta.1+mc1.21.1.jar", FallbackSmallUrl, 2791343);
    }

    /// <summary>Mojang 官方客户端 jar（1.21.11，31MB），Range 一定支持。</summary>
    private static async Task<BenchFile?> ResolveBigAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var manifest = await http.GetStringAsync("https://launchermeta.mojang.com/mc/game/version_manifest_v2.json");
            using var doc = JsonDocument.Parse(manifest);
            var version = doc.RootElement.GetProperty("versions").EnumerateArray()
                .FirstOrDefault(v => v.GetProperty("id").GetString() == "1.21.11");
            if (version.ValueKind != JsonValueKind.Object) return null;
            var meta = await http.GetStringAsync(version.GetProperty("url").GetString()!);
            using var mdoc = JsonDocument.Parse(meta);
            var client = mdoc.RootElement.GetProperty("downloads").GetProperty("client");
            var size = client.GetProperty("size").GetInt64();
            return new BenchFile("client-1.21.11.jar", client.GetProperty("url").GetString()!, size);
        }
        catch (Exception ex)
        {
            Say("  取 1.21.11 客户端清单失败：" + ex.Message);
            return null;
        }
    }

    private static BenchFile? PickFile(string versionsJson, long minSize, long maxSize)
    {
        using var doc = JsonDocument.Parse(versionsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var version in doc.RootElement.EnumerateArray())
        {
            if (!version.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            foreach (var f in files.EnumerateArray())
            {
                var primary = f.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True;
                var size = f.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                if (!primary || size < minSize || size > maxSize) continue;
                var name = f.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
                var url = f.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                if (name.Length > 0 && url.Length > 0) return new BenchFile(name, url, size);
            }
        }
        return null;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        FastHttp.CleanPart(path + ".qcpart");
    }

    // ------------------------------------------------------------------ 暂停 / 续传实测

    /// <summary>
    /// 真跑一次「下 2 秒 → 暂停 → 确认不再增长 → 继续 → 完成」，
    /// 验证 .qcpart 断点续传不是只写在注释里（日志里会出现「续传 …MB」）。
    /// </summary>
    public static async Task<int> RunPauseBenchAsync()
    {
        ResetOut();
        Say($"==== 暂停/续传实测 {DateTime.Now:HH:mm:ss} ====");
        Log.OnLog += entry =>
        {
            if (entry.Category is "Download" or "Install") Say("  LOG " + entry.Text);
        };

        var big = await ResolveBigAsync();
        if (big is null) { Say("取不到大文件直链，跳过"); return 1; }

        var dir = Path.Combine(Path.GetTempPath(), "qc-dlbench");
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, "pause-" + big.Name);
        TryDelete(dest);

        var svc = new DownloadService("auto", 85, 0);
        var task = svc.CreateTask("暂停续传实测");
        task.MaxConcurrency = 1;
        var item = new DownloadItem
        {
            Url = big.Url, Dest = dest, DisplayName = big.Name,
            ExpectedSize = big.Size > 0 ? big.Size : null,
        };
        task.Items.Add(item);

        var sw = Stopwatch.StartNew();
        var run = svc.RunTaskAsync(task);
        await Task.Delay(2000);
        var atPause = item.Received;
        task.Pause();
        await Task.Delay(1500);
        var afterPause = item.Received;
        await Task.Delay(1500);
        var stillAfterPause = item.Received;
        Say($"暂停时已下载 {atPause:N0} 字节；暂停 1.5s 后 {afterPause:N0}；再过 1.5s {stillAfterPause:N0}" +
            $"（状态 {task.StateText}，.qcpart {(File.Exists(dest + ".qcpart") ? "存在" : "不存在")}）");
        if (stillAfterPause != afterPause)
        {
            Say("⚠ 暂停后字节数仍在变化");
            task.Resume();
            await run;
            return 1;
        }

        task.Resume();
        Say("已继续，等待完成…");
        await run;
        sw.Stop();

        var size = File.Exists(dest) ? new FileInfo(dest).Length : 0;
        Say($"完成：{size:N0} 字节 / 总用时 {sw.Elapsed.TotalSeconds:F1}s / 平均 {size / Math.Max(sw.Elapsed.TotalSeconds, 0.001) / 1024 / 1024:F2} MB/s（状态 {task.StateText}）");
        var ok = size == big.Size;
        Say(ok ? "校验：文件大小与服务器声明一致" : $"⚠ 大小不符：期望 {big.Size:N0}");
        return ok ? 0 : 1;
    }

    // ------------------------------------------------------------------ 版本安装实测

    public static async Task<int> RunInstallBenchAsync(string version, string gameDir)
    {
        ResetOut();
        Say($"==== 版本安装实测 {version} → {gameDir} ====");
        Directory.CreateDirectory(gameDir);

        Log.OnLog += entry =>
        {
            if (entry.Category is "Download" or "Install") Say("  LOG " + entry.Text);
        };

        var app = new AppServices();
        var sw = Stopwatch.StartNew();
        try
        {
            var installed = await app.Installer.InstallAsync(new VersionInstaller.InstallRequest
            {
                GameDir = gameDir,
                McVersion = version,
                Type = "vanilla",
            }, Say, CancellationToken.None);
            sw.Stop();

            var files = Directory.EnumerateFiles(gameDir, "*", SearchOption.AllDirectories).Count();
            var bytes = Directory.EnumerateFiles(gameDir, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            Say($"安装完成：{installed}，{files:N0} 个文件 / {bytes / 1024 / 1024.0:F1} MB / 总用时 {sw.Elapsed.TotalSeconds:F1} s（目标 ≤180 s）");
            return 0;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Say($"安装失败（{sw.Elapsed.TotalSeconds:F1} s）：{ex.Message}");
            return 1;
        }
    }
}
