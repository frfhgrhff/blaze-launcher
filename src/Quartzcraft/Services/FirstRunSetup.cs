using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 首次启动时把「启动器配置文件夹」和「.minecraft」的骨架建出来。
///
/// 为什么要在启动时抢着建：`versions` 这类目录如果由安装过程第一次创建，
/// 一旦被安全软件拦下，用户看到的就只是"安装失败"，根本不知道发生了什么。
/// 提前建好并写好试写探针，能在启动阶段就把问题暴露成一句可操作的话。
/// </summary>
public static class FirstRunSetup
{
    /// <summary>.minecraft 需要的标准子目录。</summary>
    public static readonly string[] GameSubDirs =
    {
        "versions", "libraries", "assets", "assets/indexes", "assets/objects",
        "mods", "saves", "resourcepacks", "shaderpacks", "schematics",
        "logs", "crash-reports", "config",
    };

    public sealed record Result(
        string DataDir,
        bool DataWritable,
        IReadOnlyList<string> GameDirs,
        IReadOnlyList<string> Problems,
        bool Portable);

    /// <summary>启动时跑一次；返回的问题会显示在首页的「体检」卡里。</summary>
    public static Result Run(IReadOnlyList<string> gameDirs, string? preferredGameDir = null)
    {
        var problems = new List<string>();

        // 1) 启动器自己的配置目录
        var dataOk = FsGuard.EnsureWritable(Paths.DataDir) is null;
        if (!dataOk) problems.Add("启动器配置目录不可写：" + Paths.DataDir);
        foreach (var sub in new[] { "logs", "cache", "skins" })
            FsGuard.EnsureWritable(Path.Combine(Paths.DataDir, sub));

        // 2) 游戏目录骨架
        var okay = new List<string>();
        var dirs = new List<string>(gameDirs);
        if (!string.IsNullOrWhiteSpace(preferredGameDir) && !dirs.Contains(preferredGameDir))
            dirs.Insert(0, preferredGameDir!);

        // 一个都没有的时候，无条件用便携目录
        if (dirs.Count == 0) dirs.Add(Paths.PortableGameDir);

        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (EnsureGameLayout(dir) is { } err)
            {
                // 不可写就把它从列表里剔掉，换成便携目录，避免用户点启动才发现失败
                problems.Add(err);
                continue;
            }
            if (!okay.Contains(dir)) okay.Add(dir);
        }

        if (okay.Count == 0)
        {
            var fallback = Paths.PortableGameDir;
            if (EnsureGameLayout(fallback) is null && !okay.Contains(fallback)) okay.Add(fallback);
        }

        return new Result(Paths.DataDir, dataOk, okay, problems, Paths.IsSubPath(Paths.AppDir, Paths.DataDir));
    }

    /// <summary>建 .minecraft 的标准结构；成功返回 null，失败返回原因。</summary>
    public static string? EnsureGameLayout(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return "游戏目录为空";
        // 试写探针：在 versions 里放一个临时文件再删掉——这正是安装版本时要走的路。
        // 用文件而不是目录：有些安全软件会把「新建又删除的目录」当成可疑行为拦下来，
        // 留下一个删不掉且会被当成版本的空壳。
        var probe = Path.Combine(gameDir, "versions", ".qc_probe.tmp");
        try
        {
            Directory.CreateDirectory(gameDir);
            foreach (var sub in GameSubDirs)
                Directory.CreateDirectory(Path.Combine(gameDir, sub.Replace('/', Path.DirectorySeparatorChar)));

            SweepProbes(gameDir);
            File.WriteAllText(probe, "1");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            // 试一次补权限，成了就当没事发生
            if (FsGuard.TryGrant(gameDir) && Paths.CanWrite(Path.Combine(gameDir, "versions")))
            {
                Log.Info("GameDir", $"「{gameDir}」已通过补授权修复");
                return null;
            }
            Log.Warn("GameDir", $"「{gameDir}」不可写（UnauthorizedAccessException）：{ex.Message}");
            return $"「{gameDir}」不可写。多半是火绒 / 毒霸 / 360 拦住了启动器，" +
                   "到安全软件里把 Breeze Launcher 加进信任，或在「设置 → 启动」里点「修复目录权限」。";
        }
        catch (Exception ex)
        {
            Log.Warn("GameDir", $"「{gameDir}」初始化失败：{ex.GetType().Name}: {ex.Message}");
            return $"「{gameDir}」初始化失败：" + FsGuard.Explain(ex, gameDir);
        }
        finally
        {
            // 无论成功还是失败，探针都不许留下：它以前会在 .minecraft/versions 里
            // 变成一个删不掉的文件 / 空壳（安全软件占着句柄时删除会失败）。
            DeleteProbe(probe);
        }
    }

    /// <summary>
    /// 清掉试写探针。本机实测：某些安全软件会让 api 级的删除「返回成功但文件还在」，
    /// 反复删十几次都不动（而用户手动删是好的）。所以这里尽力而为，
    /// 剩下的靠 <see cref="SweepProbes"/> 在每次启动时再扫一遍；
    /// 它只是一个以点开头的隐藏文件，不会被当成版本，也不影响安装。
    /// </summary>
    private static void DeleteProbe(string probe)
    {
        var legacyDir = Path.Combine(Path.GetDirectoryName(probe)!, ".qc_probe");
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (File.Exists(probe))
                {
                    try { File.SetAttributes(probe, FileAttributes.Normal); } catch { }
                    File.Delete(probe);
                }
                if (Directory.Exists(legacyDir))
                {
                    foreach (var f in Directory.EnumerateFiles(legacyDir, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(legacyDir, true);
                }
            }
            catch (Exception ex)
            {
                if (attempt == 3)
                    Log.Info("GameDir", $"探针删不掉（{probe}）：{ex.GetType().Name}: {ex.Message}，留给启动时清扫");
            }
            if (!File.Exists(probe) && !Directory.Exists(legacyDir)) return;
            Thread.Sleep(120);
        }
        Log.Info("GameDir", $"探针暂时删不掉（{probe}），不影响使用，下次启动会再清一次");
    }

    /// <summary>
    /// 清扫历史残留的探针（.qc_probe*）。旧版本把它建在 versions 里当目录，
    /// 那些目录会被当成「版本」列出来，所以每次体检顺手清掉。
    /// </summary>
    private static void SweepProbes(string gameDir)
    {
        try
        {
            foreach (var dir in new[] { gameDir, Path.Combine(gameDir, "versions") })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir, ".qc_probe*"))
                {
                    try
                    {
                        if (Directory.Exists(entry)) Directory.Delete(entry, true);
                        else File.Delete(entry);
                    }
                    catch (Exception ex)
                    {
                        Log.Info("GameDir", $"旧探针残留清不掉（{entry}）：{ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("GameDir", $"清扫旧探针失败：{ex.Message}");
        }
    }
}
