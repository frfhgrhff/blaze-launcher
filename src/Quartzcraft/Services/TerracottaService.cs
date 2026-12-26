using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 陶瓦联机（Terracotta）集成（对应 G11）：
/// 只以「外部进程 + 官方提供的内置 HTTP 接口」方式调用，不修改、不链接其任何代码；
/// 界面上标注其版权与 AGPL 例外条款（通过数据库间通信调用并署名）。
/// </summary>
public sealed class TerracottaService
{
    private readonly AppServices _app;
    private Process? _process;
    private int _port;
    private int _failStreak;

    public const string Notice = "陶瓦联机（Terracotta）· Copyright (C) Sun Yi / 陶瓦联机项目，以 AGPL-3.0 例外条款发布。本启动器仅以未修改的二进制形式启动并通过其本机接口通信。";
    public const string DownloadLandingPage = "https://github.com/burningtnt/Terracotta";

    public TerracottaService(AppServices app) => _app = app;

    public string InstallDir => Paths.EnsureDir(Path.Combine(Paths.DataDir, "terracotta"));
    public bool IsInstalled => FindExecutable() is not null;

    // 拿到本机接口端口就算在跑；--hmcl 引导进程退出后 worker 仍在，不能用 _process 判断。
    public bool IsRunning => _port > 0;

    public string? FindExecutable()
    {
        var exe = OperatingSystem.IsWindows() ? "terracotta.exe" : "terracotta";
        var candidates = new[]
        {
            Path.Combine(InstallDir, exe),
            Path.Combine(InstallDir, "陶瓦联机.exe"),
            Path.Combine(InstallDir, "陶瓦联机"),
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;

        // 官方发行包里的可执行文件名带版本与平台，如 terracotta-0.4.2-windows-x86_64.exe
        if (!Directory.Exists(InstallDir)) return null;
        return Directory.EnumerateFiles(InstallDir, "terracotta*", SearchOption.AllDirectories)
                        .OrderByDescending(f => string.Equals(Path.GetDirectoryName(f), InstallDir, StringComparison.OrdinalIgnoreCase))
                        .FirstOrDefault()
               ?? Directory.EnumerateFiles(InstallDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault()
               ?? Directory.EnumerateFiles(InstallDir, "*", SearchOption.AllDirectories)
                           .FirstOrDefault(f => !Path.HasExtension(f));
    }

    /// <summary>把已有压缩包/目录安装到数据目录。</summary>
    public async Task<bool> InstallFromAsync(string archiveOrDir, Action<string>? log = null)
    {
        Directory.CreateDirectory(InstallDir);
        if (Directory.Exists(archiveOrDir))
        {
            log?.Invoke("复制陶瓦联机目录…");
            CopyAll(archiveOrDir, InstallDir);
            return IsInstalled;
        }
        if (!File.Exists(archiveOrDir)) throw new FileNotFoundException("找不到文件", archiveOrDir);

        var ext = Path.GetExtension(archiveOrDir).ToLowerInvariant();
        if (ext == ".zip")
        {
            log?.Invoke("解压陶瓦联机…");
            DownloadService.ExtractZip(archiveOrDir, InstallDir);
        }
        else if (ext is ".gz" or ".tgz" or ".tar")
        {
            log?.Invoke("解压陶瓦联机…");
            await Task.Run(() => TarExtractor.ExtractToDirectory(archiveOrDir, InstallDir));
        }
        else if (ext == ".exe")
        {
            File.Copy(archiveOrDir, Path.Combine(InstallDir, Path.GetFileName(archiveOrDir)), true);
        }
        else throw new InvalidDataException($"不支持的文件类型：{ext}");

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var exe = FindExecutable();
            if (exe is not null)
            {
                try { File.SetUnixFileMode(exe, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute); } catch { }
            }
        }
        log?.Invoke(IsInstalled ? "陶瓦联机安装完成" : "未在压缩包中找到可执行文件");
        return IsInstalled;
    }

    private static void CopyAll(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
        foreach (var d in Directory.EnumerateDirectories(src)) CopyAll(d, Path.Combine(dest, Path.GetFileName(d)));
    }

    // 2026-11 实测：ghproxy.net / gh-proxy.com 支持 Range 且稳定；
    // ghfast.top、hub.gitmirror.com、gh.llkk.cc 已经不可用，继续留着只会让用户白等。
    private static readonly string[] ProxyPrefixes =
    {
        "https://gh-proxy.com/",
        "https://ghproxy.net/",
        "https://gh-proxy.net/",
        "",   // 直连放最后：能直连的地区反而最快，但被墙时会卡满超时
    };

    private const string RepoApi = "https://api.github.com/repos/burningtnt/Terracotta/releases/latest";

    /// <summary>
    /// 查询 Release 的真实产物名。官方命名形如
    /// <c>terracotta-0.4.2-windows-x86_64-pkg.tar.gz</c>，所以必须动态取，不能凭猜。
    /// </summary>
    private async Task<List<(string Name, string Url, long Size)>> GetReleaseAssetsAsync(Action<string>? log, CancellationToken ct)
    {
        var result = new List<(string, string, long)>();
        try
        {
            using var req = new System.Net.Http.HttpRequestMessage(HttpMethod.Get, RepoApi);
            req.Headers.UserAgent.ParseAdd("Quartzcraft/1.0");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await DownloadService.Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                log?.Invoke($"GitHub Release 查询失败（HTTP {(int)resp.StatusCode}），改用镜像地址推断");
                return result;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("assets", out var assets)) return result;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url)) result.Add((name!, url!, size));
            }
            log?.Invoke($"已获取发布产物 {result.Count} 个");
        }
        catch (Exception ex)
        {
            log?.Invoke("查询发布信息失败：" + ex.Message);
        }
        return result;
    }

    private static string PlatformTag() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    private static string ArchTag() =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x86_64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.Arm => "armv7",
            _ => "x86_64",
        };

    /// <summary>自动下载官方发行包并解压安装（失败时提示手动导入）。</summary>
    public async Task<bool> TryDownloadAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(InstallDir);
        var os = PlatformTag();
        var arch = ArchTag();
        log?.Invoke($"当前平台：{os}-{arch}");

        var candidates = new List<(string Url, long Size)>();
        var assets = await GetReleaseAssetsAsync(log, ct);
        // 优先带 pkg 的压缩包，其次同平台任意产物
        var matched = assets
            .Where(a => a.Name.Contains($"-{os}-{arch}", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.Name.EndsWith("-pkg.tar.gz", StringComparison.OrdinalIgnoreCase))
            .Select(a => (a.Url, a.Size))
            .ToList();
        candidates.AddRange(matched);

        if (candidates.Count == 0)
        {
            // 接口不可用时按已知命名规则兜底（版本号可在设置里覆盖）
            var version = string.IsNullOrWhiteSpace(_app.Settings.TerracottaVersion) || _app.Settings.TerracottaVersion == "latest"
                ? "0.4.2" : _app.Settings.TerracottaVersion.TrimStart('v');
            candidates.Add(($"https://github.com/burningtnt/Terracotta/releases/download/v{version}/terracotta-{version}-{os}-{arch}-pkg.tar.gz", 0));
            log?.Invoke("按命名规则尝试：" + Path.GetFileName(candidates[0].Url));
        }

        foreach (var (rawUrl, size) in candidates)
        {
            // Axolotl 的稳定下载做法：国内优先 Gitee 发行镜像，再依次尝试各个 GitHub 代理与直连。
            var urls = new List<string>();
            if (rawUrl.StartsWith("https://github.com/burningtnt/Terracotta/", StringComparison.OrdinalIgnoreCase))
                urls.Add("https://gitee.com/burningtnt/Terracotta/" + rawUrl["https://github.com/burningtnt/Terracotta/".Length..]);
            foreach (var prefix in ProxyPrefixes)
            {
                var url = prefix.Length > 0 && !rawUrl.StartsWith(prefix) ? prefix + rawUrl : rawUrl;
                if (!urls.Contains(url)) urls.Add(url);
            }
            foreach (var url in urls)
            {
                var ext = Path.GetExtension(new Uri(url).AbsolutePath);
                if (url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) ext = ".tar.gz";
                var dest = Path.Combine(InstallDir, $".terracotta-{Guid.NewGuid():N}{ext}");
                try
                {
                    log?.Invoke($"下载：{url}");
                    await _app.Downloads.DownloadSingleAsync(_app.Download,
                        new DownloadItem
                        {
                            Url = url,
                            Dest = dest,
                            DisplayName = "陶瓦联机",
                            ExpectedSize = size > 0 ? size : null,
                        }, "下载陶瓦联机");
                    if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
                        throw new InvalidOperationException("下载未完成（镜像不可用或网络中断）");
                    if (size > 0 && new FileInfo(dest).Length != size)
                        throw new InvalidOperationException($"文件不完整（{new FileInfo(dest).Length}/{size} 字节）");
                    log?.Invoke("解压安装…");
                    await InstallFromAsync(dest, log);
                    if (IsInstalled) return true;
                }
                catch (Exception ex)
                {
                    Log.Warn("Terracotta", $"下载源失败（{url}）：{ex.Message}");
                    log?.Invoke("该源失败，换下一个：" + ex.Message);
                }
                finally
                {
                    try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                }
            }
        }

        log?.Invoke("自动下载失败，请到项目主页手动下载后通过「导入本地文件」安装");
        return false;
    }

    // ------------------------------------------------------------- 启动

    public async Task<bool> StartAsync(string playerName, Action<string>? log = null, CancellationToken ct = default)
    {
        if (IsRunning) return true;
        var exe = FindExecutable() ?? throw new FileNotFoundException("未安装陶瓦联机");
        var portFile = Path.Combine(InstallDir, "port.txt");
        if (File.Exists(portFile)) File.Delete(portFile);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--hmcl");
        psi.ArgumentList.Add(portFile);
        _process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动陶瓦联机");
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) log?.Invoke(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) log?.Invoke(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Log.Info("Terracotta", $"启动陶瓦联机 PID={_process.Id}");
        PlayerName = playerName ?? "";

        // Windows 下 --hmcl 只是个引导进程：它 fork 出真正的 worker 并等待端口文件出现，
        // 随后自身退出。所以「父进程退出」不能当成失败，只能以端口文件为准。
        for (var i = 0; i < 240; i++)
        {
            await Task.Delay(500, ct);
            if (TryReadPort(portFile, out var port))
            {
                _port = port;
                _failStreak = 0;
                Log.Info("Terracotta", $"本机接口端口 {port}");
                return true;
            }
            if (_process.HasExited && i >= 19)
                throw new InvalidOperationException($"陶瓦联机启动失败（退出码 {_process.ExitCode}），可查看下方日志或在设置里手动指定安装目录。");
        }
        throw new TimeoutException("等待陶瓦联机就绪超时（未拿到本机接口端口）");
    }

    private static bool TryReadPort(string portFile, out int port)
    {
        port = 0;
        try
        {
            if (!File.Exists(portFile)) return false;
            var text = File.ReadAllText(portFile).Trim();
            if (!text.StartsWith("{")) return false;   // 还没写完
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out port) && port > 0;
        }
        catch { return false; }
    }

    public void Stop()
    {
        var proc = _process;
        var port = _port;
        _process = null;
        _port = 0;
        if (port <= 0)
        {
            try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
            return;
        }

        // 优先走官方优雅退出接口，避免直接杀掉 worker 留下残留隧道
        _ = Task.Run(async () =>
        {
            try
            {
                using var resp = await DownloadService.Http.GetAsync($"http://127.0.0.1:{port}/panic?peaceful=true");
            }
            catch { }
            await Task.Delay(1500);
            try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
        });
    }

    // ------------------------------------------------------------- HTTP API
    // 依据官方接口文档（v0.4.2）：所有接口都是 GET + query 参数，没有 POST、没有 JSON 请求体。

    /// <summary>本机玩家名，开房 / 加入时通过 <c>player</c> 参数传给陶瓦。</summary>
    public string PlayerName { get; set; } = "";

    private async Task<string?> GetAsync(string path, CancellationToken ct)
    {
        if (_port <= 0) return null;
        try
        {
            using var resp = await DownloadService.Http.GetAsync($"http://127.0.0.1:{_port}{path}", ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn("Terracotta", $"GET {path} → {(int)resp.StatusCode}：{Trim(body)}");
                return null;
            }
            _failStreak = 0;
            return body;
        }
        catch (Exception ex)
        {
            Log.Debug("Terracotta", $"GET {path} 失败：{ex.Message}");
            // 官方建议：连续 5 次失败即可认为陶瓦进程已退出
            if (++_failStreak >= 5)
            {
                Log.Warn("Terracotta", "本机接口连续 5 次无响应，标记为已停止");
                _port = 0;
                _failStreak = 0;
            }
            return null;
        }
    }

    private static string Trim(string s) => s.Length <= 200 ? s : s[..200] + "…";

    /// <summary>读取 <c>/state</c>：建议 500ms 轮询，并按 <c>index</c> 单调递增去重。</summary>
    public async Task<JsonElement?> GetStateAsync(CancellationToken ct = default)
    {
        var body = await GetAsync("/state", ct);
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    /// <summary>读取 <c>/meta</c>：版本与平台信息。</summary>
    public async Task<JsonElement?> GetMetaAsync(CancellationToken ct = default)
    {
        var body = await GetAsync("/meta", ct);
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    /// <summary>只有在 <c>waiting</c> 状态下才会被接受，其余状态静默忽略。</summary>
    public Task<bool> SetPlayerNameAsync(string name, CancellationToken ct = default)
    {
        PlayerName = name ?? "";
        return Task.FromResult(true);
    }

    /// <summary>开房：<c>GET /state/scanning?player=名字</c>。</summary>
    public async Task<bool> CreateRoomAsync(string name, CancellationToken ct = default)
    {
        var player = string.IsNullOrWhiteSpace(name) ? PlayerName : name;
        var body = await GetAsync($"/state/scanning?player={Uri.EscapeDataString(player ?? "")}", ct);
        return body is not null;
    }

    /// <summary>加入房间：<c>GET /state/guesting?room=邀请码&amp;player=名字</c>。</summary>
    public async Task<bool> JoinRoomAsync(string code, CancellationToken ct = default)
    {
        var room = NormalizeRoomCode(code);
        if (room.Length == 0) return false;
        var body = await GetAsync($"/state/guesting?room={Uri.EscapeDataString(room)}&player={Uri.EscapeDataString(PlayerName ?? "")}", ct);
        return body is not null;
    }

    /// <summary>
    /// 邀请码形如 <c>U/NNNN-NNNN-SSSS-SSSS</c>（前缀固定、大写、无 I/O）。
    /// 用户经常只粘贴后半段，这里补齐前缀并统一大写。
    /// </summary>
    public static string NormalizeRoomCode(string? code)
    {
        var text = (code ?? "").Trim().Replace(" ", "").ToUpperInvariant();
        if (text.Length == 0) return "";
        if (text.Contains('/')) return text;
        if (Regex.IsMatch(text, @"^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$")) return "U/" + text;
        return text;
    }

    /// <summary>回到待机：<c>GET /state/ide</c>（官方文档里就是 ide 这个拼写）。</summary>
    public async Task<bool> LeaveAsync(CancellationToken ct = default)
    {
        var body = await GetAsync("/state/ide", ct);
        return body is not null;
    }

    /// <summary>优雅退出陶瓦进程：<c>GET /panic?peaceful=true</c>。</summary>
    public async Task<bool> ShutdownAsync(CancellationToken ct = default)
    {
        var body = await GetAsync("/panic?peaceful=true", ct);
        return body is not null;
    }

    public async Task<IReadOnlyList<string>> LogsAsync(int start = 0, CancellationToken ct = default)
    {
        var body = await GetAsync("/log?fetch=true", ct);
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<string>();
        return body.Replace("\r", "").Split('\n').TakeLast(300).ToList();
    }

    /// <summary>从 <c>/state</c> 的响应里取房间邀请码（字段 <c>room</c>，形如 U/XXXX-XXXX-XXXX-XXXX）。</summary>
    public static string ExtractRoomCode(JsonElement? state)
    {
        if (state is not JsonElement el) return "";
        try
        {
            if (el.TryGetProperty("room", out var room) && room.ValueKind == JsonValueKind.String)
                return (room.GetString() ?? "").Trim();
        }
        catch { }
        return "";
    }

    /// <summary>把 <c>/state</c> 的 state 枚举翻成中文。</summary>
    public static string StateText(JsonElement? state)
    {
        if (state is not JsonElement el) return "未启动";
        try
        {
            var name = el.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var diff = el.TryGetProperty("difficulty", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            return name switch
            {
                "waiting" => "待机中",
                "host-scanning" => "正在扫描本机游戏端口（需先在游戏里「对局域网开放」）",
                "host-starting" => "正在创建房间…",
                "host-ok" => "房间已就绪，把邀请码发给好友",
                "guest-connecting" => "正在连接房主…",
                "guest-starting" => "正在建立隧道（难度 " + DifficultyText(diff) + "）",
                "guest-ok" => "已加入房间",
                "exception" => ExceptionText(el),
                null => "空闲",
                _ => name
            };
        }
        catch { return "未知"; }
    }

    private static string DifficultyText(string? difficulty) => difficulty switch
    {
        "EASIEST" => "极简",
        "SIMPLE" => "简单",
        "MEDIUM" => "中等",
        "TOUGH" => "困难",
        _ => "未知"
    };

    private static string ExceptionText(JsonElement el)
    {
        var type = el.TryGetProperty("type", out var t) && t.TryGetInt32(out var v) ? v : -1;
        return type switch
        {
            0 => "错误：无法连接房主（房间已关闭或网络不稳定）",
            1 => "错误：与房主的连接中断",
            2 => "错误：本机联机内核崩溃",
            3 => "错误：房主联机内核崩溃",
            4 => "错误：房主已退出存档，房间自动关闭",
            5 => "错误：协议异常（可向陶瓦开发者反馈）",
            _ => "发生错误"
        };
    }
}
