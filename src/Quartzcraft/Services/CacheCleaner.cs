using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 清理缓存 / 内存相关的小工具。
///
/// 两类对象分开处理，绝不越界：
///   1. **启动器自己的缓存**（缩略图、新闻 JSON、下载分片残留）—— 随便删，删了会自动重建；
///   2. **游戏目录里的缓存**（logs / crash-reports 里的旧文件）—— 只删旧的，保留最近的。
///
/// 刻意不碰的东西：存档、模组、资源包、配置、截图。这些东西删了就找不回来，
/// 「清理缓存」不该让用户提心吊胆。
/// </summary>
public static class CacheCleaner
{
    /// <summary>清理结果：删了多少文件、腾了多少空间。</summary>
    public sealed record Result(int Files, long Bytes, List<string> Targets)
    {
        public string Describe() =>
            Files == 0
                ? "没有可清理的内容"
                : $"清理了 {Files} 个文件，腾出 {Fmt.Size(Bytes)}";
    }

    /// <summary>
    /// 清理启动器缓存。
    /// 删除的是缓存目录下的全部内容，但保留目录本身（别让下次启动又要重建）。
    /// </summary>
    public static Task<Result> CleanLauncherCacheAsync(CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var targets = new List<string>();
            var files = 0;
            long bytes = 0;

            foreach (var dir in new[] { Paths.CacheDir, Paths.ScreenshotsCache, Paths.AssetsCache })
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var len = new FileInfo(f).Length;
                            File.Delete(f);
                            files++;
                            bytes += len;
                        }
                        catch (Exception ex) { Log.Debug("Cache", $"删除 {f} 失败：{ex.Message}"); }
                    }
                    targets.Add(dir);
                }
                catch (Exception ex) { Log.Debug("Cache", $"清理 {dir} 失败：{ex.Message}"); }
            }

            return new Result(files, bytes, targets);
        }, ct);

    /// <summary>
    /// 清理游戏目录里的旧日志与崩溃报告。
    ///
    /// 只删「超过 keepDays 天」的，且 logs 里保留最新 3 个文件 —— 用户排查问题时
    /// 通常只需要最近那几次，把最新的删掉反而帮倒忙。
    /// </summary>
    public static Task<Result> CleanGameCacheAsync(
        IReadOnlyList<McInstance> instances, int keepDays = 7, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var targets = new List<string>();
            var files = 0;
            long bytes = 0;
            var cutoff = DateTime.Now.AddDays(-keepDays);

            foreach (var instance in instances)
            {
                ct.ThrowIfCancellationRequested();

                foreach (var sub in new[] { "logs", "crash-reports" })
                {
                    var dir = Path.Combine(instance.Dir, sub);
                    if (!Directory.Exists(dir)) continue;

                    try
                    {
                        var all = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                            .Select(f => new FileInfo(f))
                            .OrderByDescending(fi => fi.LastWriteTime)
                            .ToList();

                        // 最新的几个不动（logs 留 3 个，crash-reports 留 2 个）
                        var keep = sub == "logs" ? 3 : 2;
                        var candidates = all.Skip(keep).Where(fi => fi.LastWriteTime < cutoff);

                        foreach (var fi in candidates)
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                var len = fi.Length;
                                fi.Delete();
                                files++;
                                bytes += len;
                            }
                            catch (Exception ex) { Log.Debug("Cache", $"删除 {fi.FullName} 失败：{ex.Message}"); }
                        }
                        targets.Add(dir);
                    }
                    catch (Exception ex) { Log.Debug("Cache", $"清理 {dir} 失败：{ex.Message}"); }
                }

                // 下载分片残留（.qcpart / .part）：只在游戏目录的 versions 下，且超过一天没动
                try
                {
                    var versionsDir = Path.Combine(instance.GameDir, "versions");
                    if (!Directory.Exists(versionsDir)) continue;
                    foreach (var f in Directory.EnumerateFiles(versionsDir, "*.qcpart", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var fi = new FileInfo(f);
                        if (fi.LastWriteTime > DateTime.Now.AddDays(-1)) continue;
                        try
                        {
                            var len = fi.Length;
                            fi.Delete();
                            files++;
                            bytes += len;
                        }
                        catch (Exception ex) { Log.Debug("Cache", ex.Message); }
                    }
                }
                catch (Exception ex) { Log.Debug("Cache", ex.Message); }
            }

            return new Result(files, bytes, targets);
        }, ct);

    /// <summary>
    /// 估算可清理的缓存大小（不删除）。设置页用来显示「预计能腾出多少」。
    /// </summary>
    public static (long LauncherBytes, long GameBytes) Estimate(IReadOnlyList<McInstance> instances)
    {
        long launcher = 0;
        foreach (var dir in new[] { Paths.CacheDir, Paths.ScreenshotsCache, Paths.AssetsCache })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                launcher += Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0; } });
            }
            catch { }
        }

        long game = 0;
        var cutoff = DateTime.Now.AddDays(-7);
        foreach (var instance in instances)
        {
            foreach (var sub in new[] { "logs", "crash-reports" })
            {
                try
                {
                    var dir = Path.Combine(instance.Dir, sub);
                    if (!Directory.Exists(dir)) continue;
                    game += Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                        .Select(f => new FileInfo(f))
                        .Where(fi => fi.LastWriteTime < cutoff)
                        .Sum(fi => { try { return fi.Length; } catch { return 0; } });
                }
                catch { }
            }
        }

        return (launcher, game);
    }
}
