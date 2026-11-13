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
/// 启动前体检：把版本依赖逐个对一遍，缺什么补什么。
///
/// 只检查"必须存在才能启动"的东西——libraries、客户端 jar、资源索引。
/// 模组和存档一个都不动，误删用户文件比启动失败严重得多。
/// </summary>
public sealed class FileVerifier
{
    public sealed record Missing(string Url, string Dest, string Label, string? Sha1, long Size);

    public static List<Missing> Check(McInstance instance, ResolvedVersion rv)
    {
        var list = new List<Missing>();
        var gameDir = instance.GameDir;
        var libDir = Path.Combine(gameDir, "libraries");

        foreach (var lib in rv.Libraries)
        {
            if (lib.Downloads?.Artifact is { } art && !string.IsNullOrEmpty(art.Path))
            {
                var dest = Path.Combine(libDir, art.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(dest) && !string.IsNullOrWhiteSpace(art.Url))
                    list.Add(new Missing(art.Url!, dest, Path.GetFileName(art.Path), art.Sha1, art.Size));
                continue;
            }

            // 老版本 JSON 只给 maven 坐标和仓库根地址，自己拼
            if (!string.IsNullOrWhiteSpace(lib.Name) && !string.IsNullOrWhiteSpace(lib.Url))
            {
                var rel = MavenPath(lib.Name);
                var dest = Path.Combine(libDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(dest))
                    list.Add(new Missing(lib.Url!.TrimEnd('/') + "/" + rel, dest, Path.GetFileName(rel), null, 0));
            }
        }

        // 客户端 jar
        var jarVersion = rv.JarVersion ?? rv.Id;
        if (!string.IsNullOrEmpty(jarVersion))
        {
            var jar = Path.Combine(gameDir, "versions", jarVersion, jarVersion + ".jar");
            if (!File.Exists(jar) &&
                rv.ClientDownloads is not null &&
                rv.ClientDownloads.TryGetValue("client", out var client) &&
                !string.IsNullOrWhiteSpace(client.Url))
            {
                list.Add(new Missing(client.Url!, jar, jarVersion + ".jar", client.Sha1, client.Size));
            }
        }

        // 资源索引（实际资源文件按需下载，这里只保证索引在）
        if (rv.AssetIndex is { } index && !string.IsNullOrEmpty(index.Id) && !string.IsNullOrWhiteSpace(index.Url))
        {
            var dest = Path.Combine(gameDir, "assets", "indexes", index.Id + ".json");
            if (!File.Exists(dest))
                list.Add(new Missing(index.Url!, dest, index.Id + ".json", null, 0));
        }

        return list;
    }

    /// <summary>补全缺失文件，返回（补齐数，失败数）。</summary>
    public static async Task<(int Fixed, int Failed)> RepairAsync(
        AppServices app, McInstance instance, Action<string>? log = null, CancellationToken ct = default)
    {
        ResolvedVersion rv;
        try { rv = await app.Game.ResolveAsync(instance, ct); }
        catch (Exception ex)
        {
            log?.Invoke("版本信息读不出来，跳过完整性检查：" + ex.Message);
            return (0, 0);
        }

        var missing = Check(instance, rv);
        if (missing.Count == 0)
        {
            log?.Invoke("文件完整性检查通过");
            return (0, 0);
        }

        log?.Invoke($"发现 {missing.Count} 个缺失文件，正在补全…");

        var task = app.Download.CreateTask($"{instance.DisplayName ?? instance.Name} 文件补全");
        foreach (var m in missing)
        {
            Func<string, string> ensureDir = _ => Path.GetDirectoryName(m.Dest) ?? instance.GameDir;
            try { FsGuard.EnsureOrThrow(ensureDir("")); } catch { }

            task.Items.Add(new DownloadItem
            {
                Url = m.Url,
                Dest = m.Dest,
                DisplayName = m.Label,
                Sha1 = m.Sha1,
                ExpectedSize = m.Size > 0 ? m.Size : null,
                Category = "补全",
            });
        }

        try { await app.Downloads.RunAsync(app.Download, task); }
        catch (Exception ex) { log?.Invoke("补全中断：" + ex.Message); }

        var ok = task.Items.Count(i => i.State == DownloadState.Completed);
        var failed = missing.Count - ok;
        log?.Invoke(failed == 0 ? $"已补全 {ok} 个文件" : $"补全了 {ok} 个，还有 {failed} 个失败");
        return (ok, failed);
    }

    private static string MavenPath(string name)
    {
        var parts = name.Split(':');
        if (parts.Length < 3) return name;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 && parts[3].Length > 0 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }
}
