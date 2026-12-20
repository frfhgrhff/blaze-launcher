using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>新版界面里的工具模块：服务器 / 假人 BOT（RCON）/ 配置文件编辑器。复用既有服务，不改后端。</summary>
public sealed partial class WebBridge
{
    // ------------------------------------------------------------ 服务器

    private ServerEntry? FindServer(string dir) =>
        _app.Servers.Store.Servers.FirstOrDefault(e => string.Equals(e.Dir, dir, StringComparison.OrdinalIgnoreCase));

    private object ServerList()
    {
        try { _app.Servers.Discover(); } catch { }
        return new
        {
            ok = true,
            servers = _app.Servers.Store.Servers.Select(e => new
            {
                dir = e.Dir,
                instance = e.Instance,
                type = e.Type,
                mcVersion = e.McVersion,
                loaderVersion = e.LoaderVersion,
                port = e.Port,
                memoryMb = e.MemoryMb,
                running = _app.Servers.IsRunning(e),
                eula = e.EulaAccepted || SafeReadEula(e),
                createdAt = e.CreatedAt,
                lastStarted = e.LastStarted,
            }).ToArray(),
        };
    }

    private static bool SafeReadEula(ServerEntry e) { try { return ServerService.ReadEula(e); } catch { return false; } }

    private async Task<object?> ServerCreateAsync(JsonElement p)
    {
        try
        {
            var instName = Str(p, "instance");
            var inst = string.IsNullOrEmpty(instName) ? null : _app.Instances.FindByName(instName);
            if (inst is null) return new { ok = false, error = "先选一个实例" };
            var type = Str(p, "type", "vanilla");
            var mcVersion = Str(p, "mcVersion", inst.VersionId);
            if (string.IsNullOrWhiteSpace(mcVersion)) mcVersion = inst.VersionId;
            var loaderVersion = Str(p, "loaderVersion", "latest");
            if (string.IsNullOrWhiteSpace(loaderVersion)) loaderVersion = "latest";
            var memoryMb = Math.Clamp(Int(p, "memoryMb", 2048), 512, 16384);
            var logs = new List<string>();
            Action<string> sink = s => { lock (logs) { logs.Add(s); if (logs.Count > 200) logs.RemoveAt(0); } };
            var entry = await _app.Servers.CreateAsync(inst, type, mcVersion, loaderVersion, memoryMb, sink);
            _app.Servers.Save();
            Log.Info("WebBridge", $"已创建服务端：{entry.Type} {entry.McVersion} → {entry.Dir}");
            return new { ok = true, dir = entry.Dir, message = "服务端已创建", logs = logs.ToArray(), servers = ServerList() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private async Task<object?> ServerActionAsync(JsonElement p)
    {
        var e = FindServer(Str(p, "dir"));
        if (e is null) return new { ok = false, error = "找不到这个服务端条目" };
        var action = Str(p, "action");
        try
        {
            switch (action)
            {
                case "start":
                    if (!SafeReadEula(e) && !e.EulaAccepted) return new { ok = false, error = "还没同意 Minecraft 服务器 EULA：先点「同意 EULA」再启动" };
                    var ok = await _app.Servers.StartAsync(e);
                    return new { ok, error = ok ? "" : "服务端启动失败（可能缺少 Java、端口被占用或文件不全）", message = ok ? "服务端已启动" : "" };
                case "stop": _app.Servers.Stop(e); return new { ok = true, message = "已发送停止命令" };
                case "kill": _app.Servers.Kill(e); return new { ok = true, message = "已强制结束" };
                case "eula": { var accept = Bool(p, "accept", true); _app.Servers.AcceptEula(e, accept); return new { ok = true, message = accept ? "已同意 EULA" : "已撤销 EULA 同意" }; }
                case "remove": _app.Servers.RemoveServer(e, Bool(p, "deleteFiles", false)); _app.Servers.Save(); return new { ok = true, message = "已移除" };
                case "command":
                    var cmd = Str(p, "command").Trim();
                    if (cmd.Length == 0) return new { ok = false, error = "指令为空" };
                    if (!_app.Servers.IsRunning(e)) return new { ok = false, error = "服务端没有在运行" };
                    _app.Servers.SendCommand(e, cmd);
                    return new { ok = true, message = "已发送指令：" + cmd };
                case "console":
                    return new { ok = true, lines = _app.Servers.Console(e).TakeLast(160).ToArray() };
                default: return new { ok = false, error = "未知操作" };
            }
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    // ------------------------------------------------------------ 假人 BOT（RCON + Carpet）

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA2213", Justification = "连接由 DisconnectBotAsync / Dispose 显式释放；这里只保留当前连接引用")]
    private RconClient? _botRcon;
    private readonly List<string> _botLogs = new();

    private void BotLog(string s)
    {
        lock (_botLogs) { _botLogs.Add($"[{DateTime.Now:HH:mm:ss}] {s}"); if (_botLogs.Count > 300) _botLogs.RemoveRange(0, 100); }
    }

    private object BotStatus() => new
    {
        ok = true,
        connected = _botRcon?.Connected == true,
        host = _botRcon?.Host ?? "",
        port = _botRcon?.Port ?? 0,
        logs = _botLogs.ToArray(),
    };

    private object BotFail(string error) => new
    {
        ok = false,
        error,
        connected = _botRcon?.Connected == true,
        host = _botRcon?.Host ?? "",
        port = _botRcon?.Port ?? 0,
        logs = _botLogs.ToArray(),
    };

    private async Task DisconnectBotAsync()
    {
        var c = _botRcon;
        _botRcon = null;
        if (c is null) return;
        try { await c.DisconnectAsync(); } catch { }
        try { await c.DisposeAsync(); } catch { }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "成功时由 _botRcon 持有并在断开时释放，失败路径在 catch / 检查中释放")]
    private async Task<object?> BotConnectAsync(JsonElement p)
    {
        try
        {
            await DisconnectBotAsync();
            var host = Str(p, "host", "127.0.0.1").Trim();
            var port = Int(p, "port", 25575);
            var password = Str(p, "password");
            if (host.Length == 0) return BotFail("请填写 RCON 主机地址");
            if (port <= 0 || port > 65535) return BotFail("RCON 端口无效");
            var c = new RconClient();
            try { await c.ConnectAsync(host, port, password); }
            catch { try { await c.DisposeAsync(); } catch { } throw; }
            if (!c.Connected)
            {
                try { await c.DisposeAsync(); } catch { }
                BotLog($"连接 RCON {host}:{port} 失败");
                return BotFail("连接 RCON 失败：请确认服务端已启动、server.properties 里 enable-rcon=true、端口与 rcon.password 正确");
            }
            _botRcon = c;
            BotLog($"已连接 RCON {host}:{port}");
            // 用 carpet 指令探一下服务端是否装了 Carpet 模组（没有也不拦着，由服务端回复为准）
            try { var probe = await c.SendCommandAsync("carpet"); if (!string.IsNullOrWhiteSpace(probe)) BotLog("carpet → " + probe.Trim()); } catch { }
            return BotStatus();
        }
        catch (Exception ex)
        {
            BotLog("连接失败：" + ex.Message);
            return BotFail("连接 RCON 失败：" + ex.Message);
        }
    }

    private async Task<object?> BotCommandAsync(JsonElement p)
    {
        var cmd = Str(p, "command").Trim();
        if (cmd.Length == 0) return BotFail("指令为空");
        if (_botRcon is null || !_botRcon.Connected) return BotFail("还没有连接 RCON，请先连接");
        try
        {
            BotLog("> " + cmd);
            var reply = await _botRcon.SendCommandAsync(cmd);
            if (!string.IsNullOrWhiteSpace(reply)) BotLog(reply.Trim());
            return new { ok = true, reply = reply?.Trim() ?? "", connected = true, host = _botRcon.Host, port = _botRcon.Port, logs = _botLogs.ToArray() };
        }
        catch (Exception ex) { BotLog("执行失败：" + ex.Message); return BotFail("执行失败：" + ex.Message); }
    }

    private async Task<object?> BotDisconnectAsync()
    {
        await DisconnectBotAsync();
        BotLog("已断开 RCON");
        return BotStatus();
    }

    // ------------------------------------------------------------ 配置文件编辑器

    private static readonly HashSet<string> EditableExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".json", ".json5", ".toml", ".yml", ".yaml", ".properties", ".cfg", ".conf", ".ini", ".mcmeta",
        ".args", ".sh", ".bat", ".cmd", ".ps1", ".js", ".ts", ".md", ".xml", ".lua", ".mcfunction", ".env", ".log",
    };
    private const long MaxEditableBytes = 1024 * 1024;
    private static readonly HashSet<string> ProjectEditableExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".xaml", ".axaml", ".csproj", ".sln", ".slnx", ".props", ".targets", ".resx", ".razor", ".cshtml",
        ".html", ".htm", ".css", ".scss", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".py", ".java",
        ".sql", ".json", ".json5", ".xml", ".config", ".md", ".txt", ".toml", ".yml", ".yaml", ".properties",
        ".editorconfig", ".gitignore", ".sh", ".bat", ".cmd", ".ps1", ".lua", ".mcfunction",
    };
    private readonly Dictionary<string, string> _editorProjects = new(StringComparer.OrdinalIgnoreCase);

    private string? EditorRoot(string instanceName)
    {
        try
        {
            // project:N：通过「打开项目文件夹…」登记的任意目录（只有用户亲手选过的目录才能用）
            if (!string.IsNullOrEmpty(instanceName) && instanceName.StartsWith("project:", StringComparison.OrdinalIgnoreCase) &&
                _editorProjects.TryGetValue(instanceName, out var projectRoot))
                return Directory.Exists(projectRoot) ? Path.GetFullPath(projectRoot) : null;
            var inst = RequireInstance(instanceName);
            var root = Path.GetFullPath(inst.ContentRoot);
            return Directory.Exists(root) ? root : null;
        }
        catch { return null; }
    }

    private object EditorList(JsonElement p) => EditorListPayload(Str(p, "instance"));

    private object EditorListPayload(string token)
    {
        var root = EditorRoot(token);
        if (root is null) return new { ok = false, error = "这个实例 / 项目的目录不存在", files = Array.Empty<object>(), projects = Array.Empty<string>() };
        var projectMode = !string.IsNullOrEmpty(token) && token.StartsWith("project:", StringComparison.OrdinalIgnoreCase);
        var extSet = projectMode ? ProjectEditableExt : EditableExt;
        var maxDepth = projectMode ? 5 : 2;
        var files = new List<object>();
        var projects = new List<string>();
        void Scan(string dir, int depth)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    var ext = Path.GetExtension(f);
                    var fileName = Path.GetFileName(f);
                    if (!extSet.Contains(ext) && !(projectMode && ext.Length == 0 && fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))) continue;
                    var fi = new FileInfo(f);
                    if (fi.Length > MaxEditableBytes) continue;
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    files.Add(new { path = rel, size = fi.Length, modified = fi.LastWriteTime });
                    if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Add(rel);
                }
                if (depth >= maxDepth) return;
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(d);
                    if (projectMode)
                    {
                        if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || name.Equals("packages", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("dist", StringComparison.OrdinalIgnoreCase) || name.Equals("out", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("TestResults", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else if (name.Equals("saves", StringComparison.OrdinalIgnoreCase) || name.Equals("logs", StringComparison.OrdinalIgnoreCase) || name.Equals("libraries", StringComparison.OrdinalIgnoreCase) || name.Equals("versions", StringComparison.OrdinalIgnoreCase) || name.Equals("assets", StringComparison.OrdinalIgnoreCase) || name.Equals("mods", StringComparison.OrdinalIgnoreCase)) continue;
                    Scan(d, depth + 1);
                }
            }
            catch { }
        }
        Scan(root, 0);
        return new
        {
            ok = true,
            root,
            projectMode,
            projects = projects.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            files = files.OrderBy(x => ((dynamic)x).path).Take(1500).ToArray(),
        };
    }

    private string? EditorResolve(string root, string rel)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rel)) return null;
            var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch { return null; }
    }

    private object EditorRead(JsonElement p)
    {
        var root = EditorRoot(Str(p, "instance"));
        if (root is null) return new { ok = false, error = "实例 / 项目目录不存在" };
        var full = EditorResolve(root, Str(p, "path"));
        if (full is null) return new { ok = false, error = "路径无效（只能编辑所选目录里的文件）" };
        if (!File.Exists(full)) return new { ok = false, error = "文件不存在" };
        try
        {
            var fi = new FileInfo(full);
            if (fi.Length > MaxEditableBytes) return new { ok = false, error = "文件太大（超过 1 MB），不适合在编辑器里打开" };
            return new { ok = true, text = File.ReadAllText(full), path = Str(p, "path"), size = fi.Length, modified = fi.LastWriteTime };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object EditorSave(JsonElement p)
    {
        var root = EditorRoot(Str(p, "instance"));
        if (root is null) return new { ok = false, error = "实例 / 项目目录不存在" };
        var full = EditorResolve(root, Str(p, "path"));
        if (full is null) return new { ok = false, error = "路径无效（只能编辑所选目录里的文件）" };
        try
        {
            var text = Str(p, "text");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text, new UTF8Encoding(false));
            return new { ok = true, message = "已保存 " + Str(p, "path") };
        }
        catch (Exception ex) { return new { ok = false, error = "保存失败：" + ex.Message }; }
    }
}
