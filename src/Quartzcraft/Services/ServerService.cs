using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 本地服务器（对应 G10）：下载并初始化服务端（原版 / Fabric / Forge / NeoForge / Quilt / Paper 系列），
/// 启动 / 停止进程、实时控制台与指令发送、生成 start.bat / start.sh、EULA 确认。
/// </summary>
public sealed class ServerService
{
    private readonly AppServices _app;
    public ServerStore Store { get; }
    private readonly Dictionary<string, ProcessLauncher.RunningProcess> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _console = new(StringComparer.OrdinalIgnoreCase);

    public event Action<ServerEntry, string>? OutputReceived;
    public event Action<ServerEntry, bool>? RunningChanged;

    public ServerService(AppServices app)
    {
        _app = app;
        Store = Json.Load<ServerStore>(Paths.ServersFile) ?? new ServerStore();
    }

    public void Save() => Json.Save(Paths.ServersFile, Store);

    public ServerEntry? Find(string dir) =>
        Store.Servers.FirstOrDefault(s => string.Equals(Path.GetFullPath(s.Dir), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase));

    public bool IsRunning(ServerEntry entry) => _running.TryGetValue(entry.Dir, out var p) && p.IsRunning;

    public IReadOnlyList<string> Console(ServerEntry entry) =>
        _console.TryGetValue(entry.Dir, out var list) ? list : Array.Empty<string>();

    /// <summary>扫描实例目录下已有的 servers（<c>versions\&lt;实例&gt;\server</c>）。</summary>
    public void Discover()
    {
        foreach (var instance in _app.Instances.Instances)
        {
            var dir = Path.Combine(instance.Dir, "server");
            if (!Directory.Exists(dir)) continue;
            if (Store.Servers.Any(s => string.Equals(Path.GetFullPath(s.Dir), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))) continue;
            var entry = new ServerEntry
            {
                GameDir = instance.GameDir,
                Instance = instance.Name,
                Dir = dir,
                Type = File.Exists(Path.Combine(dir, "fabric-server-launch.jar")) ? "fabric"
                     : Directory.EnumerateFiles(dir, "*installer*.jar").Any() ? "forge"
                     : Directory.EnumerateFiles(dir, "server*.jar").Any() ? "vanilla" : "unknown",
                McVersion = Directory.EnumerateFiles(dir, "*.jar").Select(Path.GetFileNameWithoutExtension).FirstOrDefault(n => n is not null && n.Contains("minecraft_server")) ?? "",
            };
            Store.Servers.Add(entry);
        }
    }

    // ------------------------------------------------------------- 创建

    public async Task<ServerEntry> CreateAsync(McInstance instance, string type, string mcVersion, string loaderVersion, int memoryMb, Action<string>? log = null)
    {
        var dir = Path.Combine(instance.Dir, "server");
        Directory.CreateDirectory(dir);
        var entry = new ServerEntry
        {
            GameDir = instance.GameDir,
            Instance = instance.Name,
            Dir = dir,
            Type = type,
            McVersion = mcVersion,
            LoaderVersion = loaderVersion,
            MemoryMb = memoryMb,
        };

        log?.Invoke($"创建服务端目录：{dir}");
        switch (type.ToLowerInvariant())
        {
            case "fabric":
                await InstallFabricAsync(entry, mcVersion, loaderVersion, log);
                break;
            case "quilt":
                await InstallQuiltAsync(entry, log);
                break;
            case "forge":
            case "neoforge":
                await InstallForgeAsync(entry, type.ToLowerInvariant(), mcVersion, loaderVersion, log);
                break;
            case "paper":
            case "purpur":
                await InstallPaperLikeAsync(entry, type.ToLowerInvariant(), mcVersion, log);
                break;
            default:
                await InstallVanillaAsync(entry, mcVersion, log);
                break;
        }

        // eula.txt（默认不同意，需要用户在界面确认）
        var eula = Path.Combine(dir, "eula.txt");
        if (!File.Exists(eula))
            File.WriteAllText(eula, "# 在启动服务端前，请确认 Minecraft 最终用户协议：https://aka.ms/MinecraftEULA\neula=false\n");

        var props = Path.Combine(dir, "server.properties");
        if (!File.Exists(props))
            File.WriteAllText(props, "server-port=25565\nonline-mode=true\nmotd=Breeze Launcher 本地服务器\nmax-players=20\ndifficulty=normal\ngamemode=survival\nview-distance=10\nsimulation-distance=10\n");

        WriteStartScript(entry);

        Store.Servers.RemoveAll(s => string.Equals(s.Dir, dir, StringComparison.OrdinalIgnoreCase));
        Store.Servers.Add(entry);
        Save();
        log?.Invoke("服务端创建完成");
        return entry;
    }

    private async Task InstallVanillaAsync(ServerEntry entry, string mcVersion, Action<string>? log)
    {
        var manifest = await _app.Game.LoadManifestAsync(false);
        var ver = manifest.Versions?.FirstOrDefault(v => v.Id == mcVersion)
                  ?? throw new InvalidDataException($"版本清单中找不到 {mcVersion}");
        var json = await _app.Download.GetStringAsync(ver.Url!, default);
        using var doc = JsonDocument.Parse(json);
        var url = doc.RootElement.GetProperty("downloads").GetProperty("server").GetProperty("url").GetString()!;
        var sha = doc.RootElement.GetProperty("downloads").GetProperty("server").TryGetProperty("sha1", out var sh) ? sh.GetString() : null;
        var dest = Path.Combine(entry.Dir, "server.jar");
        log?.Invoke($"下载原版服务端 {mcVersion}…");
        await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
        {
            Url = url, Dest = dest, DisplayName = $"server-{mcVersion}.jar", Sha1 = sha,
        }, $"下载服务端 {mcVersion}");
        entry.Type = "vanilla";
    }

    private async Task InstallFabricAsync(ServerEntry entry, string mcVersion, string loaderVersion, Action<string>? log)
    {
        log?.Invoke("查询 Fabric 加载器…");
        if (string.IsNullOrWhiteSpace(loaderVersion) || loaderVersion == "latest")
        {
            var meta = await _app.Download.GetStringAsync($"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}");
            using var doc = JsonDocument.Parse(meta);
            loaderVersion = doc.RootElement.EnumerateArray()
                .Select(e => e.TryGetProperty("loader", out var l) && l.TryGetProperty("version", out var v) ? v.GetString() : null)
                .FirstOrDefault(v => v is not null) ?? throw new InvalidOperationException("找不到适配的 Fabric 加载器");
        }

        var serverJar = Path.Combine(entry.Dir, "fabric-server-launch.jar");
        log?.Invoke($"下载 Fabric 启动器（{loaderVersion}）…");
        await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
        {
            Url = $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/1.0.1/server/jar",
            Dest = serverJar,
            DisplayName = $"fabric-server-launch-{mcVersion}.jar",
        }, $"下载 Fabric 服务端 {mcVersion}");
        entry.LoaderVersion = loaderVersion;
        entry.Type = "fabric";
        File.WriteAllText(Path.Combine(entry.Dir, "fabric-loader-version.txt"), loaderVersion);
    }

    private async Task InstallQuiltAsync(ServerEntry entry, Action<string>? log)
    {
        var dest = Path.Combine(entry.Dir, "quilt-server-launch.jar");
        log?.Invoke("下载 Quilt 启动器…");
        await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
        {
            Url = "https://quiltmc.org/api/v1/download-latest-installer/java-universal",
            Dest = dest,
            DisplayName = "quilt-installer.jar",
        }, "下载 Quilt 安装器");
        log?.Invoke("请手动运行 quilt-installer.jar 创建服务端（自动安装需要交互）");
        entry.Type = "quilt";
    }

    private async Task InstallForgeAsync(ServerEntry entry, string type, string mcVersion, string loaderVersion, Action<string>? log)
    {
        string installerUrl;
        if (type == "neoforge")
        {
            var versions = await _app.Download.GetStringAsync("https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml");
            var all = System.Text.RegularExpressions.Regex.Matches(versions, "<version>([^<]+)</version>").Select(m => m.Groups[1].Value).ToList();
            var prefix = mcVersion.StartsWith("1.21") ? mcVersion[2..] : mcVersion.Split('.').Last();
            loaderVersion = string.IsNullOrWhiteSpace(loaderVersion) || loaderVersion == "latest"
                ? all.LastOrDefault(v => v.StartsWith(prefix, StringComparison.Ordinal)) ?? throw new InvalidOperationException($"找不到适配 {mcVersion} 的 NeoForge")
                : loaderVersion;
            installerUrl = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
        }
        else
        {
            var promotions = await _app.Download.GetStringAsync("https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");
            using var doc = JsonDocument.Parse(promotions);
            var promos = doc.RootElement.GetProperty("promos");
            string? forgeVer = null;
            if (string.IsNullOrWhiteSpace(loaderVersion) || loaderVersion == "latest")
            {
                if (promos.TryGetProperty(mcVersion + "-recommended", out var rec)) forgeVer = rec.GetString();
                else if (promos.TryGetProperty(mcVersion + "-latest", out var lat)) forgeVer = lat.GetString();
                else throw new InvalidOperationException($"找不到适配 {mcVersion} 的 Forge");
            }
            else forgeVer = loaderVersion;
            loaderVersion = forgeVer!;
            installerUrl = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{mcVersion}-{forgeVer}/forge-{mcVersion}-{forgeVer}-installer.jar";
        }

        var installer = Path.Combine(entry.Dir, $"installer-{type}.jar");
        log?.Invoke($"下载 {type} 安装器 {loaderVersion}…");
        await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
        {
            Url = installerUrl, Dest = installer, DisplayName = Path.GetFileName(installerUrl),
        }, $"下载 {type} 服务端安装器");

        var java = JavaService.Select(await _app.Java.DiscoverAsync(), 17) ?? throw new InvalidOperationException("安装 Forge 需要 Java 17 或更高版本");
        log?.Invoke($"运行安装器（Java {java.Major}）…");
        var rp = ProcessLauncher.StartJava(java.Path, new[] { "-jar", installer, "--installServer" }, entry.Dir, log);
        await Task.Run(() =>
        {
            rp.Process.WaitForExit();
        });
        log?.Invoke($"安装器退出码：{(rp.Process.HasExited ? rp.Process.ExitCode : -1)}");

        var runScript = Directory.EnumerateFiles(entry.Dir, "*run*.bat").FirstOrDefault()
                        ?? Directory.EnumerateFiles(entry.Dir, "*run*.sh").FirstOrDefault();
        entry.Type = type;
        entry.LoaderVersion = loaderVersion;
        if (runScript is not null) File.WriteAllText(Path.Combine(entry.Dir, "run-mode.txt"), Path.GetFileName(runScript));
    }

    private async Task InstallPaperLikeAsync(ServerEntry entry, string kind, string mcVersion, Action<string>? log)
    {
        string apiUrl = kind == "paper"
            ? $"https://api.papermc.io/v2/projects/paper/versions/{mcVersion}"
            : $"https://api.purpurmc.org/v2/purpur/{mcVersion}";
        log?.Invoke($"查询 {kind} 构建版本…");
        string build;
        if (kind == "paper")
        {
            var buildsJson = await _app.Download.GetStringAsync(apiUrl + "/builds");
            using var doc = JsonDocument.Parse(buildsJson);
            var builds = doc.RootElement.GetProperty("builds").EnumerateArray().Select(b => b.GetProperty("build").GetInt32()).ToList();
            build = builds.Max().ToString();
        }
        else
        {
            var json = await _app.Download.GetStringAsync(apiUrl);
            using var doc = JsonDocument.Parse(json);
            build = doc.RootElement.GetProperty("builds").GetProperty("latest").GetString() ?? "latest";
        }

        var url = kind == "paper"
            ? $"https://api.papermc.io/v2/projects/paper/versions/{mcVersion}/builds/{build}/downloads/paper-{mcVersion}-{build}.jar"
            : $"https://api.purpurmc.org/v2/purpur/{mcVersion}/{build}/download";
        log?.Invoke($"下载 {kind} {mcVersion} build {build}…");
        await _app.Downloads.DownloadSingleAsync(_app.Download, new DownloadItem
        {
            Url = url, Dest = Path.Combine(entry.Dir, "server.jar"), DisplayName = $"{kind}-{mcVersion}-{build}.jar",
        }, $"下载 {kind} 服务端 {mcVersion}");
        entry.Type = kind;
        entry.LoaderVersion = build;
    }

    public void WriteStartScript(ServerEntry entry)
    {
        var memory = entry.MemoryMb > 0 ? entry.MemoryMb : 2048;
        var jar = FindServerJar(entry);
        // Forge 1.17+ 的服务端没有单独的 server jar：启动参数拆在 win_args.txt / unix_args.txt 里，
        // 由安装器生成的 run.bat / run.sh 负责拼。这种服务端只能走它自己的脚本，
        // 直接 java -jar 会找不到主类。安装时已经把脚本名记在 run-mode.txt 里。
        var recorded = ReadRunMode(entry);
        if (OperatingSystem.IsWindows())
        {
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >nul");
            sb.AppendLine($"cd /d \"{entry.Dir}\"");
            if (recorded is not null) sb.AppendLine($"call \"{recorded}\"");
            else sb.AppendLine($"java -Xms512M -Xmx{memory}M {_app.Settings.ServerJavaArgs} -jar \"{jar}\" nogui");
            sb.AppendLine("pause");
            File.WriteAllText(Path.Combine(entry.Dir, "start.bat"), sb.ToString(), Encoding.UTF8);
        }
        else
        {
            var body = recorded is not null
                ? $"sh \"./{recorded}\"\n"
                : $"java -Xms512M -Xmx{memory}M {_app.Settings.ServerJavaArgs} -jar \"{jar}\" nogui\n";
            var sh = $"#!/bin/sh\ncd \"$(dirname \"$0\")\"\n{body}";
            var path = Path.Combine(entry.Dir, "start.sh");
            File.WriteAllText(path, sh);
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead); } catch { }
        }
    }

    /// <summary>读 run-mode.txt（安装 Forge 系服务端时记下的启动脚本名）。返回 null 表示按普通 jar 启动。</summary>
    private static string? ReadRunMode(ServerEntry entry)
    {
        try
        {
            var file = Path.Combine(entry.Dir, "run-mode.txt");
            if (!File.Exists(file)) return null;
            var name = Path.GetFileName(File.ReadAllText(file).Trim());
            if (string.IsNullOrWhiteSpace(name)) return null;
            return File.Exists(Path.Combine(entry.Dir, name)) ? name : null;
        }
        catch { return null; }
    }

    private static string FindServerJar(ServerEntry entry)
    {
        var candidates = new[]
        {
            Path.Combine(entry.Dir, "fabric-server-launch.jar"),
            Path.Combine(entry.Dir, "quilt-server-launch.jar"),
            Path.Combine(entry.Dir, "server.jar"),
            Path.Combine(entry.Dir, "noscript.jar"),
        };
        foreach (var c in candidates) if (File.Exists(c)) return Path.GetFileName(c);
        var found = Directory.EnumerateFiles(entry.Dir, "*server*.jar")
            .Select(Path.GetFileName)
            .FirstOrDefault(n => n is not null && !n.StartsWith("installer", StringComparison.OrdinalIgnoreCase));
        return found ?? "server.jar";
    }

    // ------------------------------------------------------------- 启动/停止

    public bool AcceptEula(ServerEntry entry, bool accepted)
    {
        var eula = Path.Combine(entry.Dir, "eula.txt");
        try
        {
            File.WriteAllText(eula, $"# 在启动服务端前，请确认 Minecraft 最终用户协议：https://aka.ms/MinecraftEULA\neula={(accepted ? "true" : "false")}\n");
            entry.EulaAccepted = accepted;
            Save();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Server", $"写入 eula.txt 失败：{ex.Message}");
            return false;
        }
    }

    public async Task<bool> StartAsync(ServerEntry entry)
    {
        if (IsRunning(entry)) return true;
        if (!entry.EulaAccepted && !ReadEula(entry))
            throw new InvalidOperationException("尚未同意 Minecraft 最终用户协议（EULA），请先在页面中确认。");

        var javaList = await _app.Java.DiscoverAsync();
        JavaRuntime? java = null;
        if (!string.IsNullOrEmpty(entry.JavaPath) && File.Exists(entry.JavaPath))
            java = await _app.Java.ProbeAsync(entry.JavaPath!);
        java ??= JavaService.Select(javaList, 21);
        if (java is null) throw new InvalidOperationException("未找到可用的 Java");

        var jar = FindServerJar(entry);
        var memory = entry.MemoryMb > 0 ? entry.MemoryMb : 2048;
        var args = new List<string>
        {
            $"-Xms512M", $"-Xmx{memory}M",
        };
        args.AddRange(LaunchService.SplitArgs(_app.Settings.ServerJavaArgs));
        args.AddRange(new[] { "-jar", jar, "nogui" });

        var lines = _console.TryGetValue(entry.Dir, out var existing) ? existing : new List<string>();
        _console[entry.Dir] = lines;
        lines.Add($"[Quartzcraft] 启动服务端：java {string.Join(' ', args)}");

        var rp = ProcessLauncher.StartJava(java.Path, args, entry.Dir, line =>
        {
            lock (lines)
            {
                lines.Add(line);
                if (lines.Count > 5000) lines.RemoveRange(0, 1000);
            }
            OutputReceived?.Invoke(entry, line);
        });
        _running[entry.Dir] = rp;
        entry.LastStarted = DateTime.Now;
        Save();
        RunningChanged?.Invoke(entry, true);

        rp.Exited += code =>
        {
            lines.Add($"[Quartzcraft] 服务端已退出（退出码 {code}）");
            _running.Remove(entry.Dir);
            OutputReceived?.Invoke(entry, $"[Quartzcraft] 服务端已退出");
            RunningChanged?.Invoke(entry, false);
        };
        return true;
    }

    public static bool ReadEula(ServerEntry entry)
    {
        var eula = Path.Combine(entry.Dir, "eula.txt");
        try
        {
            if (!File.Exists(eula)) return false;
            return File.ReadAllLines(eula).Any(l => l.Trim().StartsWith("eula=true", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public void Stop(ServerEntry entry)
    {
        if (_running.TryGetValue(entry.Dir, out var rp))
        {
            rp.Send("stop");
            Task.Delay(1500).ContinueWith(_ => { if (rp.IsRunning) rp.Kill(); });
        }
    }

    public void Kill(ServerEntry entry)
    {
        if (_running.TryGetValue(entry.Dir, out var rp))
        {
            rp.Kill();
            _running.Remove(entry.Dir);
            RunningChanged?.Invoke(entry, false);
        }
    }

    public void SendCommand(ServerEntry entry, string command)
    {
        if (!_running.TryGetValue(entry.Dir, out var rp) || !rp.IsRunning)
            throw new InvalidOperationException("服务端未在运行");
        rp.Send(command);
        if (_console.TryGetValue(entry.Dir, out var lines)) lines.Add("> " + command);
    }

    public void RemoveServer(ServerEntry entry, bool deleteFiles)
    {
        Kill(entry);
        Store.Servers.Remove(entry);
        Save();
        if (deleteFiles) IoEx.MoveToRecycleBin(entry.Dir);
    }

    public static int ReadPort(string dir)
    {
        var props = Path.Combine(dir, "server.properties");
        try
        {
            if (!File.Exists(props)) return 25565;
            foreach (var line in File.ReadAllLines(props))
            {
                if (line.StartsWith("server-port=") && int.TryParse(line.Split('=')[1].Trim(), out var p)) return p;
            }
        }
        catch { }
        return 25565;
    }

    public void SaveProperties(ServerEntry entry, Dictionary<string, string> values)
    {
        var props = Path.Combine(entry.Dir, "server.properties");
        var lines = File.Exists(props) ? File.ReadAllLines(props).ToList() : new List<string>();
        foreach (var (k, v) in values)
        {
            var idx = lines.FindIndex(l => l.StartsWith(k + "="));
            if (idx >= 0) lines[idx] = $"{k}={v}";
            else lines.Add($"{k}={v}");
        }
        File.WriteAllLines(props, lines);
    }
}
