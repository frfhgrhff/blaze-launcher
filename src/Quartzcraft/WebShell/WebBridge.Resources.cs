using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>下载 / 任务 / 安装版本相关 action。</summary>
public sealed partial class WebBridge
{
    // ================================================================ 资源搜索

    private static int[] ParseVersionParts(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return Array.Empty<int>();
        var s = v.Trim().TrimStart('v', 'V');
        // 去掉预发布/构建元数据：1.21.4-pre1 → 1.21.4；26.1-snapshot-3 → 26.1
        var cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s[..cut];
        var parts = s.Split('.');
        var list = new List<int>();
        foreach (var p in parts)
        {
            var digits = new string(p.TakeWhile(char.IsDigit).ToArray());
            if (digits.Length == 0) break;
            if (int.TryParse(digits, out var n)) list.Add(n);
        }
        return list.ToArray();
    }

    private static int CompareMcVersion(string? a, string? b)
    {
        var x = ParseVersionParts(a);
        var y = ParseVersionParts(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        var n = Math.Max(x.Length, y.Length);
        for (var i = 0; i < n; i++)
        {
            var xi = i < x.Length ? x[i] : 0;
            var yi = i < y.Length ? y[i] : 0;
            if (xi != yi) return xi.CompareTo(yi);
        }
        return 0;
    }

    /// <summary>投影是否适用于该实例：高于实例版本的投影在低版本打不开，直接不显示。</summary>
    private static bool BlueprintFits(string? blueprintVersion, string? instanceVersion)
    {
        if (string.IsNullOrWhiteSpace(blueprintVersion) || string.IsNullOrWhiteSpace(instanceVersion)) return true;
        return CompareMcVersion(blueprintVersion, instanceVersion) <= 0;
    }

    private async Task<object?> DownloadSearchAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var source = Str(p, "source", "modrinth").ToLowerInvariant();
        var kind = Str(p, "kind", "mod").ToLowerInvariant();
        var query = Str(p, "query", "").Trim();
        var sort = Str(p, "sort", "popular");
        var offset = Math.Max(0, Int(p, "offset", 0));
        var limit = Math.Clamp(Int(p, "limit", 24), 1, 50);
        var instanceName = Str(p, "instance", "");
        var instance = string.IsNullOrEmpty(instanceName) ? null : _app.Instances.FindByName(instanceName);
        var gameVersion = Str(p, "gameVersion", "");
        if (gameVersion.Length == 0 && instance is not null) gameVersion = instance.VersionId;
        var loader = Str(p, "loader", "");
        if (loader.Length == 0 && instance is not null) loader = instance.Loaders.FirstOrDefault() ?? "vanilla";

        // 投影：从 MCS 蓝图站（mcschematic.top）拉，不走 CurseForge。
        if (source == "blueprint" || kind == "schematic")
        {
            var page = offset / limit + 1;
            var bp = await _app.Blueprints.ListAsync(page, limit);
            var items = bp.Items
                .Where(i => BlueprintFits(i.GameVersion, instance?.VersionId))
                .Select(i => new
                {
                    source = "blueprint",
                    kind = "schematic",
                    id = i.Id,
                    title = i.Title,
                    desc = i.Description,
                    icon = i.PreviewUrl,
                    author = i.Author,
                    downloads = i.Downloads,
                    views = i.Views,
                    gameVersion = i.GameVersion,
                    pageUrl = i.PageUrl,
                    compatible = BlueprintFits(i.GameVersion, instance?.VersionId),
                }).ToList();

            return new
            {
                ok = true,
                source = "blueprint",
                items,
                total = bp.Total,
                page = bp.PageIndex,
                totalPages = bp.TotalPages,
                error = bp.Error,
                note = bp.Error is null ? "来自 MCS 蓝图站" : "蓝图站暂时不可用：" + bp.Error,
            };
        }

        if (source == "curseforge")
        {
            try
            {
                var hits = await CurseForgeFast.SearchAsync(query, kind, gameVersion.Length > 0 ? gameVersion : null, limit, offset, sort, loader);
                return new
                {
                    ok = true,
                    source = "curseforge",
                    items = hits.Select(h => new
                    {
                        source = "curseforge",
                        kind = h.ProjectType,
                        id = h.Id.ToString(),
                        title = h.Title,
                        desc = h.Description,
                        icon = h.IconUrl,
                        author = h.Author,
                        downloads = h.Downloads,
                        url = h.WebsiteUrl,
                    }).ToList(),
                    note = "CurseForge（快速通道：复用下载服务的 IPv4 优先连接池 + 自动解压 + 结果缓存）",
                };
            }
            catch (OperationCanceledException)
            {
                return new
                {
                    ok = false,
                    source = "curseforge",
                    items = Array.Empty<object>(),
                    error = "CurseForge 镜像 15 秒内没有响应（超时）。镜像 mod.mcimirror.top 不稳定时可以先切回 Modrinth；在「设置 → 账号与密钥」填写 CurseForge API Key 可改走官方源。",
                };
            }
            catch (Exception ex)
            {
                return new { ok = false, source = "curseforge", items = Array.Empty<object>(), error = "CurseForge 搜索失败：" + ex.Message };
            }
        }

        // Modrinth
        var mrKind = kind == "world" ? "mod" : kind;   // Modrinth 没有 world 类型
        var list = await _app.Modrinth.SearchAsync(query, mrKind, loader, gameVersion.Length > 0 ? gameVersion : null, limit, offset, sort);
        return new
        {
            ok = true,
            source = "modrinth",
            items = list.Select(h => new
            {
                source = "modrinth",
                kind = kind,
                id = h.Id,
                title = h.Title,
                desc = h.Description,
                icon = h.IconUrl,
                author = h.Author,
                downloads = h.Downloads,
                versions = h.Versions,
            }).ToList(),
        };
    }

    private async Task<object?> DownloadInstallAsync(JsonElement p)
    {
        await EnsureScanAsync();
        var source = Str(p, "source", "modrinth");
        var kind = Str(p, "kind", "mod");
        var instanceName = Str(p, "instance", "");
        var instance = RequireInstance(instanceName);
        var gameVersion = instance.VersionId;
        var loader = instance.Loaders.FirstOrDefault() ?? "vanilla";
        if (!p.TryGetProperty("hit", out var hitEl) || hitEl.ValueKind != JsonValueKind.Object)
            return new { ok = false, error = "缺少资源信息" };

        try
        {
            if (source == "blueprint" || kind == "schematic")
            {
                var pageUrl = Str(hitEl, "pageUrl");
                if (pageUrl.Length > 0) App.OpenUrl(pageUrl);
                return new { ok = true, message = "已在浏览器打开蓝图页面（蓝图站的下载在官网完成）" };
            }

            if (source == "curseforge")
            {
                var hit = new CurseForgeService.Hit
                {
                    Id = int.TryParse(Str(hitEl, "id"), out var cid) ? cid : 0,
                    Title = Str(hitEl, "title"),
                    Description = Str(hitEl, "desc"),
                    IconUrl = Str(hitEl, "icon"),
                    Author = Str(hitEl, "author"),
                    ProjectType = kind,
                };
                var res = await _app.CurseForge.InstallAsync(_app, hit, instance, gameVersion,
                    msg => _window.PushEvent("download.log", new { message = msg }));
                return new { ok = res.Ok, message = res.Message };
            }

            var mhit = new ModrinthService.Hit
            {
                Id = Str(hitEl, "id"),
                Title = Str(hitEl, "title"),
                Description = Str(hitEl, "desc"),
                IconUrl = Str(hitEl, "icon"),
                Author = Str(hitEl, "author"),
                ProjectType = kind,
            };
            var ok = await _app.Modrinth.InstallAsync(_app, mhit, instance, loader, gameVersion,
                msg => _window.PushEvent("download.log", new { message = msg }));
            return new { ok, message = ok ? "安装完成" : "安装失败，详见日志" };
        }
        catch (Exception ex)
        {
            Log.Error("WebBridge", "安装资源失败：" + ex.Message);
            return new { ok = false, error = ex.Message };
        }
    }

    // ================================================================ 下载任务

    private static string DescribeCurrent(DownloadTask t)
    {
        var current = t.Current ?? "";
        if (string.IsNullOrEmpty(current)) return "";
        // 让「正在下载什么」说人话：不只是文件名，而是这是什么文件
        var lower = current.ToLowerInvariant();
        if (lower.StartsWith("libraries/")) return "正在下载依赖库 JAR · " + Path.GetFileName(current);
        if (lower.EndsWith(".jar")) return "正在下载 JAR · " + Path.GetFileName(current);
        if (current.StartsWith("资源索引")) return "正在下载资源索引 JSON · " + current;
        if (lower.EndsWith(".json")) return "正在下载 JSON · " + Path.GetFileName(current);
        if (lower.EndsWith(".zip")) return "正在下载压缩包 · " + Path.GetFileName(current);
        if (lower.Length == 40 && lower.All(Uri.IsHexDigit)) return "正在下载游戏资源 · " + current[..12] + "…";
        return "正在下载 · " + current;
    }

    private object TasksInfo()
    {
        var tasks = _app.Downloads.Snapshot().OrderByDescending(t => t.CreatedAt).Select(t =>
        {
            var running = t.Items.Where(i => i.State == DownloadState.Running).Select(i => i.DisplayName).Take(4).ToList();
            return new
            {
                id = t.Id,
                name = t.Name,
                detail = t.Detail,
                state = t.State.ToString().ToLowerInvariant(),
                stateText = t.StateText,
                percent = Math.Round(t.Percent, 1),
                received = t.Received,
                total = t.Total,
                speed = t.Speed,
                averageSpeed = t.AverageSpeed,
                current = t.Current,
                currentText = DescribeCurrent(t),
                activeItems = running,
                completed = t.CompletedCount,
                totalItems = t.Items.Count,
                error = t.Error,
                started = t.Started,
                finishedAt = t.FinishedAt,
                etaSeconds = t.Eta.TotalSeconds,
                connections = t.ActiveConnections,
            };
        }).ToList();

        return new
        {
            tasks,
            overall = _app.Downloads.OverallPercent,
            overallSpeed = _app.Downloads.OverallSpeed,
            hasActive = _app.Downloads.HasActive,
            // 游戏是否在运行必须取自 LaunchService；不能用 hasActive（下载任务）冒充
            gameRunning = _app.Launch.IsRunning,
            runningInstance = _app.Launch.Active?.Instance?.Name,
        };
    }

    private void WithTask(string id, Action<DownloadTask> action)
    {
        var task = _app.Downloads.Snapshot().FirstOrDefault(t => t.Id == id);
        if (task is not null) action(task);
    }

    // ================================================================ 安装版本

    private async Task<object?> InstallCatalogAsync()
    {
        try
        {
            var manifest = await _app.Game.LoadManifestAsync();
            var versions = manifest.Versions ?? new List<VersionManifest.VersionManifestEntry>();
            return new
            {
                ok = true,
                latest = new
                {
                    release = manifest.Latest?.Release,
                    snapshot = manifest.Latest?.Snapshot,
                },
                versions = versions.Take(120).Select(v => new
                {
                    id = v.Id,
                    type = v.Type,
                    typeName = v.TypeName,
                    releaseTime = v.ReleaseTime,
                }).ToList(),
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, versions = Array.Empty<object>() };
        }
    }

    /// <summary>导入已有版本：复用原来的导入向导（AddGameDialog，支持目录 / 单版本 / .mrpack）。</summary>
    private async Task<object?> InstallImportAsync()
    {
        try
        {
            var imported = await Views.Dialogs.AddGameDialog.ShowAndRunAsync(_window, _app);
            if (imported is null) return new { ok = false, cancelled = true };
            await _app.Instances.ScanAsync();
            _app.Settings.SelectedInstance = imported.Name;
            try { _app.Settings.Save(); } catch { }
            return new { ok = true, name = imported.Name, displayName = imported.DisplayName ?? imported.Name, instances = InstancesInfo() };
        }
        catch (Exception ex)
        {
            Log.Error("WebBridge", "导入版本失败：" + ex.Message);
            return new { ok = false, error = ex.Message };
        }
    }

    private bool _installing;

    private async Task<object?> InstallRunAsync(JsonElement p)
    {
        var mc = Str(p, "mcVersion");
        var loader = Str(p, "loader", "vanilla").ToLowerInvariant();
        var name = Str(p, "name").Trim();
        if (string.IsNullOrWhiteSpace(mc)) return new { ok = false, error = "请选择游戏版本" };
        if (_installing) return new { ok = false, error = "已有一个安装任务在进行中" };

        var gameDir = _app.Settings.GameDirs.FirstOrDefault() ?? Paths.PortableGameDir;
        if (string.IsNullOrWhiteSpace(name)) name = loader == "vanilla" ? mc : $"{mc}-{loader}";
        if (string.IsNullOrWhiteSpace(name)) name = "新实例";
        // 实例名最终会变成 versions/<name> 目录名：拦掉路径分隔符、保留名与非法字符
        name = name.Trim();
        if (name.Length > 64 || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0
            || name is "." or ".." || name.EndsWith(".", StringComparison.Ordinal) || name != name.TrimEnd('.', ' '))
            return new { ok = false, error = "实例名不能包含 \\ / : * ? \" < > |，不能以点结尾，长度不超过 64" };

        var request = new VersionInstaller.InstallRequest
        {
            GameDir = gameDir,
            McVersion = mc,
            Type = loader,
            LoaderVersion = "latest",
            CustomName = name,
        };

        _installing = true;
        _window.PushEvent("install.started", new { mcVersion = mc, loader, name });

        _ = Task.Run(async () =>
        {
            void Append(string line)
            {
                Log.Info("Install", line);
                _window.PushEvent("install.log", new { line });
            }
            try
            {
                var installedId = await _app.Installer.InstallAsync(request, Append, CancellationToken.None);
                Append("安装完成，正在登记实例…");
                if (!string.Equals(installedId, name, StringComparison.OrdinalIgnoreCase)
                    && !Directory.Exists(Path.Combine(gameDir, "versions", name)))
                {
                    await _app.Instances.CreateAsync(gameDir, name, installedId, name, CancellationToken.None);
                }
                await _app.Instances.EnsureLayoutAsync(gameDir, name, installedId, name, CancellationToken.None);
                await _app.Instances.ScanAsync(CancellationToken.None);
                var instance = _app.Instances.Find(gameDir, name) ?? _app.Instances.Find(gameDir, installedId);
                if (instance is not null)
                {
                    instance.DisplayName = name;
                    _app.Game.SaveInstanceMetadata(instance);
                    _app.Settings.SelectedInstance = instance.Name;
                    try { _app.Settings.Save(); } catch { }
                }
                _window.PushEvent("install.done", new { ok = true, name, installedId, instances = InstancesInfo() });
            }
            catch (Exception ex)
            {
                Log.Error("WebBridge", "安装失败：" + ex.Message);
                _window.PushEvent("install.done", new { ok = false, error = ex.Message });
            }
            finally { _installing = false; }
        });

        return new { ok = true, started = true, name };
    }
}
