using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.World;

namespace Quartzcraft.WebShell;

/// <summary>新版界面里的其它模块：网易服务器 / 基岩版 / 皮肤 / 联机（复用既有服务，不改后端）。</summary>
public sealed partial class WebBridge
{
    private NetEaseService? _netease;
    private NetEaseService NetEase => _netease ??= new NetEaseService();

    // ------------------------------------------------------------ 网易服务器

    private object NetEaseList() => new
    {
        ok = true,
        servers = NetEase.Store.Servers.OrderByDescending(s => s.AddedAt).Select(s => new
        {
            name = s.Name,
            address = s.Address,
            edition = string.IsNullOrEmpty(s.Edition) ? "java" : s.Edition,
            addedAt = s.AddedAt,
        }).ToArray(),
    };

    private object NetEaseAdd(JsonElement p)
    {
        var name = Str(p, "name").Trim();
        var address = Str(p, "address").Trim();
        var edition = Str(p, "edition", "java") == "bedrock" ? "bedrock" : "java";
        if (name.Length == 0) return new { ok = false, error = "请填写名称" };
        if (address.Length == 0) return new { ok = false, error = "请填写服务器地址" };
        NetEase.Add(new NetEaseServer { Name = name, Address = address, Edition = edition });
        return NetEaseList();
    }

    private object NetEaseRemove(JsonElement p)
    {
        var name = Str(p, "name");
        var address = Str(p, "address");
        var hit = NetEase.Store.Servers.FirstOrDefault(s => s.Name == name && s.Address == address);
        if (hit is not null) NetEase.Remove(hit);
        return NetEaseList();
    }

    private async Task<object?> NetEaseLaunchAsync(JsonElement p)
    {
        var name = Str(p, "instance");
        var address = Str(p, "address");
        var edition = Str(p, "edition", "java");
        if (edition == "bedrock")
        {
            var installs = await BedrockService.DetectAsync();
            if (installs.Count == 0) return new { ok = false, error = "本机没有检测到基岩版，请先在 Microsoft Store 安装 Minecraft for Windows" };
            return BedrockService.Launch(installs[0], out var err) ? new { ok = true, message = "已唤起基岩版" } : new { ok = false, error = err };
        }
        if (string.IsNullOrWhiteSpace(name)) return new { ok = false, error = "先在上面选一个 Java 实例" };
        return await LaunchInstanceAsync(name, "", NetEaseService.ToServerArgument(address));
    }

    // ------------------------------------------------------------ 基岩版

    private async Task<object?> BedrockListAsync()
    {
        try
        {
            var list = await BedrockService.DetectAsync();
            return new
            {
                ok = true,
                installs = list.Select(i => new
                {
                    name = i.Name,
                    displayName = i.DisplayName,
                    version = i.Version,
                    packageFamilyName = i.PackageFamilyName,
                    installLocation = i.InstallLocation ?? "",
                    worldsDir = SafeWorldsDir(i),
                }).ToArray(),
            };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message, installs = Array.Empty<object>() }; }
    }

    private static string SafeWorldsDir(BedrockInstall i) { try { return BedrockService.WorldsDir(i) ?? ""; } catch { return ""; } }

    private async Task<object?> BedrockLaunchAsync(JsonElement p)
    {
        try
        {
            var installs = await BedrockService.DetectAsync();
            var name = Str(p, "name");
            var inst = installs.FirstOrDefault(i => i.Name == name) ?? installs.FirstOrDefault();
            if (inst is null) return new { ok = false, error = "本机没有检测到 Minecraft for Windows" };
            return BedrockService.Launch(inst, out var err) ? new { ok = true } : new { ok = false, error = err };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    // ------------------------------------------------------------ 皮肤

    private object SkinList()
    {
        var svc = _app.Skins;
        var active = svc.Active;
        return new
        {
            ok = true,
            active = active is null ? "" : active.Label,
            entries = svc.Entries.Select(e => new
            {
                label = e.Label,
                name = e.Name,
                source = e.Source,
                originText = e.OriginText,
                builtin = e.Builtin,
                isOfficial = e.IsOfficial,
                active = active is not null && ReferenceEquals(active, e),
                model = SkinModelOf(e),
            }).ToArray(),
        };
    }

    /// <summary>某张皮肤当前的手臂模型：用户选过的优先，其次正版获取时的 variant，最后经典粗臂。</summary>
    private string SkinModelOf(SkinEntry e)
    {
        var fallback = _skinProfiles.TryGetValue(e.Path, out var prof) && !string.IsNullOrEmpty(prof.Model) ? prof.Model : "classic";
        return _app.Skins.ModelOf(e, fallback);
    }

    /// <summary>切换某张皮肤的手臂粗细（任何皮肤都可以：内置史蒂夫、Alex、导入的、正版获取的）。结果按皮肤记住。</summary>
    private object SkinSetModel(JsonElement p)
    {
        try
        {
            var idx = Int(p, "index", -1);
            var entries = _app.Skins.Entries;
            if (idx < 0 || idx >= entries.Count) return new { ok = false, error = "没有这个皮肤" };
            var e = entries[idx];
            var model = Str(p, "model").Trim().ToLowerInvariant() == "slim" ? "slim" : "classic";
            var settings = _app.Settings;
            settings.SkinModels ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            settings.SkinModels[e.Builtin ? "" : e.Path] = model;
            settings.SkinModel = model;
            settings.Save();
            // 这张皮肤已经应用到当前正版账号时，账号的 SkinModel 跟着改
            try
            {
                var acc = _app.Accounts.Current;
                if (acc is not null && _skinProfiles.TryGetValue(e.Path, out var prof) &&
                    !string.IsNullOrEmpty(acc.SkinUrl) &&
                    string.Equals(prof.SkinUrl, acc.SkinUrl, StringComparison.OrdinalIgnoreCase))
                {
                    acc.SkinModel = model;
                    _app.Accounts.Save();
                }
            }
            catch { }
            Log.Info("WebBridge", $"皮肤手臂粗细：{e.Label} → {(model == "slim" ? "细臂（Alex 3px）" : "粗臂（经典 4px）")}");
            return new { ok = true, model, list = SkinList() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private static string? SafePngBytes(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(path)); } catch { }
        return null;
    }

    private object SkinPreview(JsonElement p)
    {
        try
        {
            var idx = Int(p, "index", -1);
            var entries = _app.Skins.Entries;
            if (idx < 0 || idx >= entries.Count) return new { ok = false, error = "没有这个皮肤" };
            var e = entries[idx];
            var url = SafePngBytes(e.Path);
            if (url is null)
            {
                var img = _app.Skins.Load(e);
                if (img is not null)
                {
                    var argb = new int[img.Width * img.Height];
                    for (var i = 0; i < argb.Length; i++)
                    {
                        var a = img.Rgba[i * 4 + 3];
                        argb[i] = a == 0 ? unchecked((int)0x00000000) : unchecked((int)(((uint)a << 24) | ((uint)img.Rgba[i * 4] << 16) | ((uint)img.Rgba[i * 4 + 1] << 8) | img.Rgba[i * 4 + 2]));
                    }
                    url = "data:image/png;base64," + Convert.ToBase64String(PngWriter.Encode(argb, img.Width, img.Height));
                }
            }
            return new { ok = true, label = e.Label, originText = e.OriginText, dataUrl = url ?? "", model = SkinModelOf(e) };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object SkinSet(JsonElement p)
    {
        try
        {
            var idx = Int(p, "index", -1);
            var entries = _app.Skins.Entries;
            if (idx < 0 || idx >= entries.Count) return new { ok = false, error = "没有这个皮肤" };
            _app.Skins.SetActive(entries[idx]);
            return SkinList();
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object SkinReset()
    {
        try { _app.Skins.ResetToDefault(); return SkinList(); }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private async Task<object?> SkinImportAsync()
    {
        try
        {
            var file = await FilePicker.PickFileAsync(_window, "选择皮肤图片", "PNG 皮肤", "png");
            if (string.IsNullOrWhiteSpace(file)) return new { ok = false, cancelled = true };
            var entry = _app.Skins.Import(file);
            if (entry is null) return new { ok = false, error = "导入失败：需要 64×64 或 64×32 的 PNG 皮肤" };
            return SkinList();
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    // ------------------------------------------------------------ 联机（Terracotta）

    private async Task<object?> LinkStatusAsync()
    {
        var tc = _app.Terracotta;
        string text = "", code = "";
        try
        {
            if (tc.IsRunning)
            {
                var state = await tc.GetStateAsync();
                text = TerracottaService.StateText(state);
                code = TerracottaService.ExtractRoomCode(state);
            }
        }
        catch { }
        string[] logs = Array.Empty<string>();
        try { if (tc.IsRunning) logs = (await tc.LogsAsync()).ToArray(); } catch { }
        return new { ok = true, installed = tc.IsInstalled, running = tc.IsRunning, playerName = tc.PlayerName ?? "", stateText = text, roomCode = code, logs = logs.TakeLast(80).ToArray() };
    }

    private async Task<object?> LinkActionAsync(JsonElement p)
    {
        var action = Str(p, "action");
        var tc = _app.Terracotta;
        var log = new List<string>();
        Action<string> sink = s => { lock (log) { log.Add(s); if (log.Count > 200) log.RemoveAt(0); } };
        try
        {
            switch (action)
            {
                case "install":
                    if (!tc.IsInstalled)
                    {
                        var ok0 = await Task.Run(() => tc.TryDownloadAsync(sink));
                        if (!ok0) return new { ok = false, error = "下载联机组件失败（可能是网络问题），稍后再试", logs = log.ToArray() };
                    }
                    return new { ok = true, message = "联机组件已就绪", logs = log.ToArray() };
                case "import":
                {
                    // 手动导入本地发行包（.tar.gz / .zip）：自动下载被网络卡住时的兜底
                    var file = Str(p, "path");
                    if (string.IsNullOrWhiteSpace(file))
                        file = await FilePicker.PickFileAsync(_window, "选择 Terracotta 发行包（.tar.gz / .zip）", "Terracotta 发行包", "gz", "tgz", "zip");
                    if (string.IsNullOrWhiteSpace(file)) return new { ok = false, cancelled = true, logs = log.ToArray() };
                    var okImport = await Task.Run(() => tc.InstallFromAsync(file, sink));
                    return new
                    {
                        ok = okImport,
                        error = okImport ? "" : "导入失败：不是可识别的 Terracotta 发行包",
                        message = okImport ? "联机组件已从本地文件安装" : "",
                        logs = log.ToArray(),
                    };
                }
                case "start":
                    var player = Str(p, "player");
                    if (string.IsNullOrWhiteSpace(player)) return new { ok = false, error = "请先填写游戏名", logs = log.ToArray() };
                    var ok = await Task.Run(() => tc.StartAsync(player.Trim(), sink));
                    return new { ok, error = ok ? "" : "启动联机组件失败", message = ok ? "联机组件已启动" : "", logs = log.ToArray() };
                case "create":
                    var room = Str(p, "room");
                    if (string.IsNullOrWhiteSpace(room)) return new { ok = false, error = "请填写房间名", logs = log.ToArray() };
                    var okc = await tc.CreateRoomAsync(room.Trim());
                    return new { ok = okc, error = okc ? "" : "创建房间失败", message = okc ? "已创建房间" : "", logs = log.ToArray() };
                case "join":
                    var code = Str(p, "code");
                    if (string.IsNullOrWhiteSpace(code)) return new { ok = false, error = "请填写房间码", logs = log.ToArray() };
                    var okj = await tc.JoinRoomAsync(code.Trim());
                    return new { ok = okj, error = okj ? "" : "加入房间失败", message = okj ? "已加入房间" : "", logs = log.ToArray() };
                case "leave":
                    var okl = await tc.LeaveAsync();
                    return new { ok = okl, error = okl ? "" : "离开房间失败", message = okl ? "已离开房间" : "", logs = log.ToArray() };
                case "stop":
                    try { await tc.ShutdownAsync(); } catch { }
                    try { tc.Stop(); } catch { }
                    return new { ok = true, message = "已关闭联机组件", logs = log.ToArray() };
                default: return new { ok = false, error = "未知操作" };
            }
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message, logs = log.ToArray() }; }
    }
}
