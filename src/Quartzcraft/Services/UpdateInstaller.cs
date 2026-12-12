using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 自动更新：查 GitHub Release → 下载 zip → 校验 → 交给外部脚本替换。
///
/// 为什么不能自己替换自己：
/// Windows 上正在运行的 exe 是**被锁定**的，无法覆盖。Prism Launcher 的做法是
/// 把更新交给一个独立的外部程序（它先退出主程序，再解压覆盖，最后重新拉起）。
/// 这里用同样的思路，但更轻：生成一个 .bat 脚本，用 `start /wait` 等主程序退出后
/// 解压覆盖，再启动新版本。用户只需要确认一次。
///
/// 安全考虑：
///   · 只接受 zip 附件（其他格式不自动处理）
///   · 下载后先校验大小，明显不对就不替换
///   · 替换脚本会先把旧版本备份到 backup-<version>，失败可以手动回滚
///   · 用户点「立即更新」才动手，不静默替换
/// </summary>
public static class UpdateInstaller
{
    /// <summary>更新过程的阶段，用于界面显示进度。</summary>
    public enum Stage
    {
        Downloading,
        Extracting,
        Scheduling,
        Done,
        Failed,
    }

    public sealed record Progress(Stage Stage, string Message, double Percent);

    /// <summary>
    /// 下载并准备更新。返回生成的脚本路径（调用方负责提示用户并退出程序）。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "handler 所有权交给 HttpClient（disposeHandler: true），由它释放。")]
    public static async Task<string?> PrepareAsync(
        string downloadUrl,
        string newVersion,
        IProgress<Progress>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "breeze-update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        var zipPath = Path.Combine(tempDir, "update.zip");

        try
        {
            // ---------- 1) 下载 ----------
            progress?.Report(new Progress(Stage.Downloading, "正在下载更新包…", 0));

            using var client = new HttpClient(FastHttp.CreateHandler(), disposeHandler: true)
            {
                Timeout = TimeSpan.FromMinutes(10),
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BreezeLauncher/" + Views.Ui.AppVersion);

            using var resp = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"下载失败：HTTP {(int)resp.StatusCode}");

            var total = resp.Content.Headers.ContentLength ?? 0;
            var received = 0L;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(zipPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0)
                        progress?.Report(new Progress(Stage.Downloading,
                            $"正在下载 {received / 1024 / 1024} / {total / 1024 / 1024} MB",
                            received * 100.0 / total));
                }
            }

            // 大小校验：zip 至少要有几 MB，明显不对就中止
            var size = new FileInfo(zipPath).Length;
            if (size < 5 * 1024 * 1024)
                throw new InvalidOperationException($"下载的文件只有 {size / 1024} KB，可能不完整");

            // ---------- 2) 解压 ----------
            progress?.Report(new Progress(Stage.Extracting, "正在解压…", 100));
            var extractDir = Path.Combine(tempDir, "files");
            Directory.CreateDirectory(extractDir);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            // 确认解压出来的确实是启动器（防止下到别的东西）
            if (!File.Exists(Path.Combine(extractDir, "BreezeLauncher.exe")))
                throw new InvalidOperationException("更新包里没有 BreezeLauncher.exe，可能下错了文件");

            // ---------- 3) 生成替换脚本 ----------
            progress?.Report(new Progress(Stage.Scheduling, "正在准备重启…", 100));

            var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var exeName = Path.GetFileName(Environment.ProcessPath) ?? "BreezeLauncher.exe";
            var backupDir = Path.Combine(appDir, "backup-" + Views.Ui.AppVersion);
            var scriptPath = Path.Combine(tempDir, "apply-update.bat");

            // 脚本逻辑：
            //   等主程序退出 → 备份当前目录 → 覆盖 → 启动新版本 → 清理
            var script = $"""
@echo off
chcp 65001 >nul
title Breeze Launcher 更新中
echo.
echo   正在等待 Breeze Launcher 退出...
timeout /t 2 /nobreak >nul

echo   备份当前版本到 backup-{Views.Ui.AppVersion} ...
if exist "{backupDir}" rmdir /s /q "{backupDir}"
mkdir "{backupDir}" 2>nul
xcopy "{appDir}\*.exe" "{backupDir}\" /y >nul 2>&1
xcopy "{appDir}\*.dll" "{backupDir}\" /y >nul 2>&1

echo   正在安装 {newVersion} ...
xcopy "{extractDir}\*" "{appDir}\" /e /y /i >nul 2>&1

echo   启动新版本...
start "" "{Path.Combine(appDir, exeName)}"

echo   清理临时文件...
rmdir /s /q "{tempDir}" 2>nul

exit
""";

            await File.WriteAllTextAsync(scriptPath, script, new System.Text.UTF8Encoding(false), ct)
                .ConfigureAwait(false);

            progress?.Report(new Progress(Stage.Done, "更新已就绪，重启后生效", 100));
            return scriptPath;
        }
        catch (OperationCanceledException)
        {
            TryCleanup(tempDir);
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("Update", "准备更新失败：" + ex.Message);
            progress?.Report(new Progress(Stage.Failed, "更新失败：" + ex.Message, 0));
            TryCleanup(tempDir);
            return null;
        }
    }

    /// <summary>
    /// 执行更新脚本并退出当前程序。
    /// 脚本会等 2 秒让主程序完全退出，然后覆盖文件并重新启动。
    /// </summary>
    public static bool RunAndExit(string scriptPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal,
            });

            // 给脚本一点时间起来，然后正常退出
            System.Threading.Tasks.Task.Delay(500).ContinueWith(_ =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    Environment.Exit(0)));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Update", "启动更新脚本失败：" + ex.Message);
            return false;
        }
    }

    private static void TryCleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
    }
}
