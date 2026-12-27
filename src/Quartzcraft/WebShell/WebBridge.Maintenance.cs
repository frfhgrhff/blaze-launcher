using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>设置页的维护类功能（对齐旧版 SettingsPage）：下载源测速、清理启动器缓存、检查更新、打开数据 / 日志目录。</summary>
public sealed partial class WebBridge
{
    private async Task<object?> SpeedTestAsync()
    {
        try
        {
            var results = await SpeedTest.TestAllAsync(ct: System.Threading.CancellationToken.None);
            return new
            {
                ok = true,
                results = results.Select(r => new
                {
                    name = r.Name, url = r.Url, ok = r.Ok, firstByteMs = r.FirstByteMs,
                    mbps = Math.Round(r.Mbps, 2), elapsedMs = r.ElapsedMs, error = r.Error ?? "",
                    describe = r.Describe(),
                }).ToArray(),
            };
        }
        catch (Exception ex) { return new { ok = false, error = "测速失败：" + ex.Message }; }
    }

    private async Task<object?> CleanCacheAsync(JsonElement p)
    {
        try
        {
            var scope = Str(p, "scope", "launcher").ToLowerInvariant();
            if (scope == "game")
            {
                var instName = Str(p, "instance");
                McInstance? inst = null;
                try { if (!string.IsNullOrWhiteSpace(instName)) inst = _app.Instances.FindByName(instName); } catch { }
                inst ??= _app.Instances.Instances.FirstOrDefault(i => i.Name == _app.Settings.SelectedInstance) ?? _app.Instances.Instances.FirstOrDefault();
                if (inst is null) return new { ok = false, error = "还没有实例，无法清理游戏缓存" };
                var r = await CacheCleaner.CleanGameCacheAsync(new[] { inst });
                return new { ok = true, scope, files = r.Files, bytes = r.Bytes, targets = r.Targets.ToArray(), message = r.Describe() };
            }
            else
            {
                var r = await CacheCleaner.CleanLauncherCacheAsync();
                return new { ok = true, scope = "launcher", files = r.Files, bytes = r.Bytes, targets = r.Targets.ToArray(), message = r.Describe() };
            }
        }
        catch (Exception ex) { return new { ok = false, error = "清理缓存失败：" + ex.Message }; }
    }

    private async Task<object?> CheckUpdateAsync()
    {
        try
        {
            var r = await UpdateChecker.CheckAsync();
            if (r is null) return new { ok = false, error = "检查更新失败（网络不可用或所有更新源都无响应）" };
            return new
            {
                ok = true,
                hasUpdate = r.HasUpdate,
                latestTag = r.LatestTag,
                currentVersion = r.CurrentVersion,
                downloadUrl = r.DownloadUrl ?? "",
                notes = r.Notes ?? "",
                source = r.Source ?? "",
                message = r.HasUpdate ? $"发现新版本 {r.LatestTag}（当前 {r.CurrentVersion}）" : $"当前已是最新或较新版本（{r.CurrentVersion}，最新 {r.LatestTag}）",
            };
        }
        catch (Exception ex) { return new { ok = false, error = "检查更新失败：" + ex.Message }; }
    }

    private object? OpenAppDir(JsonElement p)
    {
        try
        {
            var which = Str(p, "which", "data").ToLowerInvariant();
            var dir = which switch
            {
                "logs" => Paths.LogsDir,
                "cache" => Paths.CacheDir,
                "skins" => Paths.SkinsDir,
                _ => Paths.DataDir,
            };
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = false, CreateNoWindow = true });
            return new { ok = true, path = dir };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }
}
