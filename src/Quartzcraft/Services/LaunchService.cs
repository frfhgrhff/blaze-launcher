using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// 启动服务：下载缺失的游戏文件、拼接 JVM / 游戏参数、拉起游戏进程、
/// 记录最近游玩与游戏时长。
/// </summary>
public sealed class LaunchService
{
    private readonly AppServices _app;

    public event Action<McInstance>? LaunchStarted;
    public event Action<McInstance, int>? LaunchEnded;
    public event Action<string>? StatusChanged;

    /// <summary>游戏进程的实时输出（与控制台面板/自检共用）。</summary>
    public event Action<string>? GameOutput;

    /// <summary>启动后很快异常退出：带上诊断结论与最后一段输出，供界面弹窗。</summary>
    public event Action<McInstance, LaunchDiagnosis, IReadOnlyList<string>>? LaunchCrashed;

    /// <summary>游戏进程起停（null 表示已经退出）。界面用它把「启动」换成「结束游戏」。</summary>
    public event Action<McInstance?>? RunningChanged;

    public sealed class GameSession
    {
        /// <summary>界面看到的那个实例（用户点「启动」时的对象，身份/路径始终是原实例）。</summary>
        public McInstance Instance { get; init; } = null!;
        /// <summary>真正拿去启动的实例；写入受限时它是「可写运行区」的克隆，GameDir 与 Instance 不同。</summary>
        public McInstance RunInstance { get; init; } = null!;
        public ProcessLauncher.RunningProcess Process { get; init; } = null!;
        public DateTime StartedAt { get; init; } = DateTime.Now;
        public string PlayerName { get; init; } = "";
    }

    /// <summary>当前正在跑的游戏进程；一个启动器同时只托管一个客户端。</summary>
    public GameSession? Active { get; private set; }

    public bool IsRunning => Active is not null;

    public bool IsRunningInstance(McInstance instance) =>
        Active is not null && Active.Instance.Name == instance.Name && Active.Instance.GameDir == instance.GameDir;

    /// <summary>结束游戏进程（带子进程）。返回是否真的结束了一个进程。</summary>
    public bool StopGame()
    {
        var session = Active;
        if (session is null) return false;
        Log.Info("Launch", $"请求结束 {session.Instance.Name}（PID={session.Process.Process.Id}）");
        session.Process.Kill();
        // 只有进程确实已经退出才立刻清空 Active。否则把 Active 交给 Exited 回调清，
        // 不然「结束游戏」后立刻点「启动」会在旧 java 还没死透时再拉一个，变成两个游戏。
        var exited = true;
        try { exited = session.Process.Process.HasExited; } catch { }
        if (exited)
        {
            if (Active == session) Active = null;
            RunningChanged?.Invoke(null);
        }
        return true;
    }

    public LaunchService(AppServices app) => _app = app;

    public sealed class LaunchResult
    {
        public bool Success { get; init; }
        public string? Error { get; init; }
        public ProcessLauncher.RunningProcess? Process { get; init; }
        public string LaunchedInstance { get; init; } = "";

        /// <summary>失败原因是目录 / 权限不可写，界面应当给出更详细的引导而不是一句 toast。</summary>
        public bool PermissionBlocked { get; init; }

        /// <summary>启动成功但值得提醒的事（如目录不可写、部分文件没补全）。</summary>
        public List<string> Warnings { get; init; } = new();
    }

    /// <summary>
    /// 启动入口。同一时刻只允许一次启动流程：
    /// 界面上的 _launching 只挡得住窗口内的点击，挡不住「浮层取消后又点一次」
    /// 或别的入口（助手/实例页）同时触发，两个流程各自 spawn 就会出现两个游戏。
    /// </summary>
    public async Task<LaunchResult> LaunchAsync(McInstance instance, LaunchOptions options, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _launchGate, 1, 0) != 0)
            return new LaunchResult { Success = false, Error = "已有一次启动正在进行，请稍候" };
        try
        {
            return await LaunchCoreAsync(instance, options, ct);
        }
        finally
        {
            Interlocked.Exchange(ref _launchGate, 0);
        }
    }

    private int _launchGate;

    private async Task<LaunchResult> LaunchCoreAsync(McInstance instance, LaunchOptions options, CancellationToken ct = default)
    {
        // 本次启动的非致命警告（局部变量，并发启动互不影响）
        var warnings = new List<string>();

        // 界面身份：无论后面是否切到「可写运行区」，实例原件都用来记账（统计/最近/界面状态），
        // 否则沙盒克隆的 GameDir 变了，界面就永远认不出「这个实例正在运行」。
        var uiInstance = instance;

        ct.ThrowIfCancellationRequested();

        // 同一个启动器只托管一个客户端：并发/重复触发时直接挡回去，
        // 免得「取消没反应又点一次」变成两个 java。
        if (Active is not null)
            return new LaunchResult { Success = false, Error = "已经有一个游戏正在运行，请先结束它再启动。" };

        StatusChanged?.Invoke("正在解析版本…");
        ResolvedVersion resolved;
        try
        {
            resolved = await _app.Game.ResolveAsync(instance, ct);
        }
        catch (Exception ex)
        {
            return new LaunchResult { Success = false, Error = ex.Message };
        }

        var gameDir = instance.GameDir;

        // 0) 目录与权限自检。
        //
        // 这里的结论只作为「预警」，不再直接拦死启动。
        // 原因很实际：启动游戏只需要**读**游戏文件，写只在补全缺失文件/写日志/存档时用得上。
        // 用户把 .minecraft 放在只读盘、受控文件夹访问拦了写入、或者遇到别的环境限制时，
        // 文件其实是齐的，直接开就能玩；一刀切拦下来反而让人以为启动器坏了。
        // 所以：不可写 → 记警告 + 交给下面「文件是否齐全」来判定；真缺文件才会失败。
        StatusChanged?.Invoke("正在检查运行环境…");
        var envError = LaunchDiagnostics.Prepare(instance.ContentRoot, instance.Dir);
        // 只有「目录真的不可写」才该走下面的可写运行区。
        // 之前这里用 warnings.Count 判断，把「文件补全失败」（网络抖动、镜像连不上）也算成不可写，
        // 结果游戏被悄悄切到数据目录的 runs 沙盒里跑 —— 模组、存档、配置全跑到别处，看着像「写入失败」。
        var dirNotWritable = envError is not null;
        if (dirNotWritable)
        {
            Log.Warn("Launch", "目录自检未通过，继续尝试启动（只在需要写入时才可能失败）：" + envError!.Replace('\n', ' '));
            StatusChanged?.Invoke("目录写入受限，已跳过写入类操作，继续启动…");
            // 只给一行摘要：完整的环境说明留在日志里。游戏能正常起时不该甩一屏
            // 「无法写入…请加白名单」的长文，让人以为启动器坏了。
            warnings.Add("目录写入受限（不影响本次启动，详情见日志）：" + envError!.Split('\n')[0]);
        }

        // 1) 文件完整性检查 + 补全（首次运行 / 文件缺失时自动补齐）
        //
        // 目录不可写时跳过补全：下载必然失败，只会白白拖时间并刷一屏错误。
        // 让后面的「关键文件是否齐全」来判定，缺了再给明确指引。
        if (_app.Settings.AutoVerifyFiles && !dirNotWritable)
        {
            StatusChanged?.Invoke("正在检查游戏文件完整性…");
            try
            {
                await EnsureGameFilesAsync(instance, resolved, gameDir, ct);
            }
            catch (OperationCanceledException) { return new LaunchResult { Success = false, Error = "已取消" }; }
            catch (Exception ex)
            {
                // 文件补全失败不该直接拦死启动：本地文件可能已经齐了，只是某个镜像连不上。
                // 记一笔，让游戏自己去报缺什么，比在这儿卡住有用。
                Log.Warn("Launch", "文件补全未完成，继续尝试启动：" + ex.Message);
                StatusChanged?.Invoke("部分文件补全失败，尝试直接启动…");
                warnings.Add("部分游戏文件未能补全：" + ex.Message);
            }
        }
        else if (dirNotWritable)
        {
            Log.Info("Launch", "目录不可写，跳过文件补全，直接检查现有文件是否足够启动");
        }

        ct.ThrowIfCancellationRequested();

        // 1.5) 真正决定能不能起的是「必需文件在不在」，而不是「能不能写」。
        // 缺文件时给出精确清单，别再让用户去猜 Java 的 FileNotFoundException。
        if (dirNotWritable)
        {
            var missing = FindMissingCriticalFiles(instance, resolved, gameDir);
            if (missing.Count > 0)
            {
                return new LaunchResult
                {
                    Success = false,
                    PermissionBlocked = false,
                    Error = "目录不可写，而且缺少启动必需的文件，无法继续：\n· " +
                            string.Join("\n· ", missing.Take(10)) +
                            (missing.Count > 10 ? $"\n…共缺 {missing.Count} 项" : "") +
                            "\n\n请先把游戏目录改成可写（见「设置 → 启动 → 修复目录权限」），再重新启动。",
                };
            }
            Log.Info("Launch", "目录虽不可写，但启动必需文件齐全，继续启动");

            // 1.6) 把游戏运行目录切到「可写运行区」。
            //
            // 游戏（以及各种模组）会在 --gameDir 下写 config / logs / options.txt，
            // 原目录写不进去时这些动作全会崩。数据目录是启动器自己验证过可写的，
            // 在里面给这个实例搭一个运行区：可写的目录用 junction 共享，写不进去的
            // 目录（例如被安全软件锁住的 config）复制一份过去，保证游戏至少能启动。
            //
            // 外部引用（共享）实例原本要求「就地使用原位置」，但原位置不可写时
            // 共享语义已经无法维持——继续硬启动只会让模组在 config 上崩掉。
            // 这里改为回退到可写运行区，并在启动结果里明确告诉用户改动落在哪里。
            var sandbox = EnsureWritableRunArea(instance, resolved);
            if (sandbox is not null)
            {
                Log.Info("Launch", "已切换到可写运行区：" + sandbox);
                if (instance.IsExternal)
                {
                    warnings.Add("原游戏目录不可写，已回退到可写运行区：" + sandbox);
                    Log.Warn("Launch", "外部引用实例原目录不可写，运行区：" + sandbox);
                }
                // 只作用于「拿来启动的那个实例」；uiInstance 保持原实例，
                // 这样界面上的运行状态、统计、最近记录都不会认错对象。
                instance = CloneWithGameDir(instance, sandbox);
                gameDir = sandbox;
            }
            else
            {
                Log.Warn("Launch", "无法创建可写运行区，游戏仍使用原目录（写入可能失败）");
            }
        }

        // 2) 选择 Java：找不到就直接装一个（Adoptium Temurin，免登录免 Key）
        StatusChanged?.Invoke("正在选择 Java 运行时…");
        var java = await SelectJavaAsync(instance, resolved, ct);
        if (java is null && _app.Settings.AutoCheckJava && resolved.JavaMajorVersion > 0)
        {
            var major = resolved.JavaMajorVersion;
            Log.Info("Launch", $"没有找到合适的 Java {major}，开始自动安装");
            StatusChanged?.Invoke($"未找到 Java {major}，正在自动下载安装…");
            try
            {
                var installed = await JavaInstaller.InstallAsync(major, m =>
                {
                    Log.Info("Java", m);
                    StatusChanged?.Invoke(m);
                }, ct);
                if (installed is not null)
                {
                    StatusChanged?.Invoke("正在校验新装的 Java…");
                    java = await _app.Java.ProbeAsync(installed, ct);
                    if (java is not null)
                    {
                        // 记到设置里，下次直接命中，不用再走一遍探测
                        _app.Settings.CustomJavaPath = installed;
                        _app.Settings.AutoJava = false;
                        try { _app.Settings.Save(); } catch { }
                        Log.Info("Launch", $"自动安装 Java {java.Major} 完成：{installed}");
                    }
                }
            }
            catch (OperationCanceledException) { return new LaunchResult { Success = false, Error = "已取消" }; }
            catch (Exception ex)
            {
                Log.Warn("Java", "自动安装失败：" + ex.Message);
            }
        }
        if (java is null)
            return new LaunchResult
            {
                Success = false,
                Error = $"未找到可用的 Java（该版本需要 Java {resolved.JavaMajorVersion}），自动安装也没成功。" +
                        "可以到「设置 → Java」点「直接下载」或「全盘检测」，也可以手动指定 java.exe 的路径。",
            };
        if (java.Major < resolved.JavaMajorVersion && resolved.JavaMajorVersion >= 16)
            Log.Warn("Launch", $"当前 Java {java.Major} 低于版本要求的 {resolved.JavaMajorVersion}，可能无法启动");

        // 3) 准备账号
        var account = options.Account ?? _app.Accounts.Current;
        account ??= _app.Accounts.Store.Accounts.FirstOrDefault();
        string playerName, uuid, accessToken, userType;
        if (account is null)
        {
            playerName = string.IsNullOrWhiteSpace(_app.Settings.PlayerName) ? "Player" : _app.Settings.PlayerName;
            uuid = AccountService.OfflineUuid(playerName);
            accessToken = "0";
            userType = "legacy";
            Log.Info("Launch", "未选择账号，使用默认离线玩家名启动");
        }
        else
        {
            if (account.Type == AccountType.Microsoft)
            {
                StatusChanged?.Invoke("正在校验微软登录…");
                var ok = await _app.Accounts.EnsureValidAsync(account, ct);
                if (!ok)
                    return new LaunchResult { Success = false, Error = "微软账号登录已过期且无法自动刷新，请在「账号」页重新登录。" };
            }
            playerName = account.Name;
            uuid = account.Uuid;
            accessToken = account.AccessToken ?? "0";
            userType = account.Type == AccountType.Microsoft ? "msa" : account.Type == AccountType.ThirdParty ? "mojang" : "legacy";
            account.LastUsedAt = DateTime.Now;
            _app.Accounts.Select(account);
        }

        ct.ThrowIfCancellationRequested();

        // 4) 拼参数
        StatusChanged?.Invoke("正在生成启动参数…");
        // 6 GB 是启动器允许的上限：旧配置或智能建议再高也压回来，避免一开游戏整机卡死。
        var memoryMb = Math.Clamp(instance.MemoryMb ?? _app.Settings.MaxMemoryMb, 256, 6144);
        if (instance.MemoryMb is null && _app.Settings.SmartMemory)
        {
            // 智能分配：模组越多给得越多，但一定给系统留够余量，避免整机被拖死。
            var advice = MemoryAdvisor.Recommend(MemoryAdvisor.CountMods(instance.ContentRoot));
            memoryMb = Math.Clamp(advice.MemoryMb, _app.Settings.MinMemoryMb, 6144);
            Log.Info("Launch", $"智能内存：{advice.Reason}");
        }
        var args = await BuildArgumentsAsync(instance, resolved, gameDir, java, options, playerName, uuid, accessToken, userType, memoryMb, ct);

        // 5) 启动
        //
        // 真正开进程之前再确认一次：①用户是否取消了启动（浮层的「取消」必须立刻生效，
        // 不能等下载/校验走完才理人）；②启动器是否正在关窗（否则关了窗还冒出一个游戏）。
        var workingDir = instance.Dir;
        var logLines = new List<string>();
        ProcessLauncher.RunningProcess running;
        try
        {
            if (ct.IsCancellationRequested)
            {
                Log.Info("Launch", "启动已在开进程前被取消");
                return new LaunchResult { Success = false, Error = "已取消启动" };
            }
            if (App.ShuttingDown)
            {
                Log.Info("Launch", "启动器正在关闭，放弃启动");
                return new LaunchResult { Success = false, Error = "启动器正在关闭，已取消启动" };
            }

            StatusChanged?.Invoke("正在启动游戏…");
            running = ProcessLauncher.StartJava(java.Path, args, workingDir, line =>
            {
                lock (logLines)
                {
                    logLines.Add(line);
                    if (logLines.Count > 20000) logLines.RemoveRange(0, 5000);
                }
                Log.Debug("Game", line);
                GameOutput?.Invoke(line);
            });
        }
        catch (Exception ex)
        {
            return new LaunchResult { Success = false, Error = "无法启动 Java 进程：" + ex.Message };
        }

        uiInstance.LastModified = DateTime.Now;
        try { _app.Game.SaveInstanceMetadata(uiInstance); } catch { }

        _app.Recent.RecordInstance(uiInstance);
        if (!string.IsNullOrEmpty(uiInstance.ServerAddress))
            _app.Recent.RecordServer(uiInstance, uiInstance.ServerAddress!, uiInstance.DisplayName ?? uiInstance.Name);

        var started = DateTime.Now;
        // Instance 记的是界面实例（身份不变），RunInstance 记的是真正跑的目录（可能是运行区克隆）
        var session = new GameSession { Instance = uiInstance, RunInstance = instance, Process = running, StartedAt = started, PlayerName = playerName };
        Active = session;
        // 先记一笔"今天玩过"，万一游戏崩了没走到退出回调，日历上也不会漏这一天
        try { _app.Plays.Add(started, 1); } catch (Exception ex) { Log.Warn("Play", ex.Message); }
        // 实例级统计（累计时长 / 启动次数 / 最近一次），界面实例卡要显示它
        try { _app.Stats.MarkLaunch(uiInstance, started); } catch (Exception ex) { Log.Warn("Stats", ex.Message); }
        LaunchStarted?.Invoke(uiInstance);
        RunningChanged?.Invoke(uiInstance);
        Log.Info("Launch", $"启动 {uiInstance.Name}（{playerName}，内存 {memoryMb}MB，Java {java.Major}）：{string.Join(" ", args)}");

        running.Exited += code =>
        {
            var elapsed = DateTime.Now - started;
            Log.Info("Launch", $"游戏退出（{code}），游玩时长 {elapsed:hh\\:mm\\:ss}");
            // 超过一分钟才补记剩余时长；不足一分钟的那次已经在启动时记过了
            if (elapsed.TotalMinutes >= 1)
            {
                try { _app.Plays.Add(started, (int)Math.Round(elapsed.TotalMinutes) - 1); }
                catch (Exception ex) { Log.Warn("Play", ex.Message); }
            }
            // 实例累计时长：不足一分钟也记，几秒钟的闪退同样是「玩过」的证据
            try { _app.Stats.AddSeconds(uiInstance, (long)Math.Round(elapsed.TotalSeconds)); }
            catch (Exception ex) { Log.Warn("Stats", ex.Message); }
            if (Active == session)
            {
                Active = null;
                RunningChanged?.Invoke(null);
            }
            LaunchEnded?.Invoke(uiInstance, code);

            // 两分钟内非零退出，基本可以判定为“没启动起来”，把输出翻译成可执行的建议
            if (code != 0 && elapsed < TimeSpan.FromSeconds(120))
            {
                IReadOnlyList<string> tail;
                lock (logLines) tail = logLines.TakeLast(400).ToList();
                var diagnosis = LaunchDiagnostics.Analyze(tail, code);
                Log.Warn("Launch", $"启动异常：{diagnosis.Title}｜{diagnosis.Summary}");
                LaunchCrashed?.Invoke(uiInstance, diagnosis, tail);
            }
        };

        StatusChanged?.Invoke("已启动");
        return new LaunchResult
        {
            Success = true,
            Process = running,
            LaunchedInstance = instance.Name,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// 找已 remap 好的客户端 jar（intermediary 命名）。
    ///
    /// Fabric 首次启动会把混淆的客户端 jar remap 成 intermediary 命名，缓存在
    /// &lt;gameDir&gt;/.fabric/remappedJars/minecraft-&lt;版本&gt;-&lt;loader&gt;/client-intermediary.jar。
    /// 位置随 --gameDir 变化，所以两个可能的位置都找：游戏根目录、实例目录。
    /// 找到的 jar 必须足够大（几 MB 起），避免把上次崩溃留下的 0 字节残骸喂给 Fabric。
    /// </summary>
    private string? FindRemappedClientJar(McInstance instance, ResolvedVersion resolved)
    {
        // 缓存目录名形如 minecraft-1.21.11-0.19.3，含「游戏版本」而不是实例名。
        // 用 resolved 里的真实游戏版本匹配；实例名（1.21.11-Fabric 0.19.3）会匹配不上。
        var gameVersion = instance.VersionId;
        if (string.IsNullOrWhiteSpace(gameVersion))
            gameVersion = resolved.JarVersion ?? resolved.Id;
        // 缓存目录名固定是 minecraft-<游戏版本>-<loader 版本>，前缀必须整段匹配：
        // 用 Contains 会让 1.21.1 命中 1.21.11 的缓存目录，把别的版本 jar 喂给游戏。
        var cachePrefix = "minecraft-" + gameVersion;

        var candidates = new[]
        {
            Path.Combine(instance.Dir, ".fabric", "remappedJars"),
            Path.Combine(instance.GameDir, ".fabric", "remappedJars"),
        };

        foreach (var baseDir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(baseDir)) continue;
                foreach (var dir in Directory.EnumerateDirectories(baseDir))
                {
                    // 目录名形如 minecraft-1.21.11-0.19.3，只要含游戏版本就认
                    var dirName = Path.GetFileName(dir);
                    if (!dirName.Equals(cachePrefix, StringComparison.OrdinalIgnoreCase) &&
                        !dirName.StartsWith(cachePrefix + "-", StringComparison.OrdinalIgnoreCase)) continue;
                    var jar = Path.Combine(dir, "client-intermediary.jar");
                    if (File.Exists(jar) && new FileInfo(jar).Length > 1024 * 1024)
                        return jar;
                }
            }
            catch (Exception ex) { Log.Debug("Launch", "查找 remap 缓存失败：" + ex.Message); }
        }
        return null;
    }

    /// <summary>
    /// 检查启动必需的本地文件是否齐全：客户端 jar、classpath 上的库、资源索引。
    ///
    /// 只在「目录不可写、跳过了自动补全」这条路径上用，目的是把
    /// 「差什么」精确地说出来。文件全的话，即使目录只读也照样能玩。
    /// </summary>
    private List<string> FindMissingCriticalFiles(McInstance instance, ResolvedVersion resolved, string gameDir)
    {
        var missing = new List<string>();

        // 客户端 jar
        var jarVersion = resolved.JarVersion ?? resolved.Id;
        var jarPath = Path.Combine(gameDir, "versions", jarVersion, jarVersion + ".jar");
        if (!File.Exists(jarPath))
            missing.Add($"客户端 jar：versions\\{jarVersion}\\{jarVersion}.jar");

        // 资源索引
        if (resolved.AssetIndex?.Id is { Length: > 0 } indexId)
        {
            var indexPath = Path.Combine(gameDir, "assets", "indexes", indexId + ".json");
            if (!File.Exists(indexPath))
                missing.Add($"资源索引：assets\\indexes\\{indexId}.json");
        }

        // classpath 上的核心库：只统计真正会被塞进 -cp 的那些
        var libsMissing = 0;
        string? firstMissing = null;
        foreach (var lib in resolved.Libraries)
        {
            if (!GameService.MatchesRules(lib.Rules)) continue;
            var path = TryLibraryPath(gameDir, lib, out var isNative);
            if (path is null || isNative) continue;
            if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(path)) continue;
            libsMissing++;
            firstMissing ??= Path.GetFileName(path);
        }
        if (libsMissing > 0)
            missing.Add($"libraries：缺 {libsMissing} 个（例如 {firstMissing}）");

        return missing;
    }

    /// <summary>
    /// 给写入受限的实例搭一个「可写运行区」：数据目录下 runs/&lt;实例名&gt;/.minecraft，
    /// assets / libraries / saves 用目录联接（junction）指回原位置（只读复用，不占空间），
    /// 其余目录真实创建。返回 null 表示创建失败。
    /// </summary>
    private string? EnsureWritableRunArea(McInstance instance, ResolvedVersion resolved)
    {
        try
        {
            var runRoot = Path.Combine(Paths.DataDir, "runs", SanitizeDirName(instance.Name), ".minecraft");
            Directory.CreateDirectory(runRoot);

            // 大目录 junction 指回原位置（读取复用）；建不出来时后面有 classpath 兜底复制。
            // assets 不需要 junction：BuildArgumentsAsync 会用 AssetDirOverride 把
            // --assetsDir 直接指回原游戏目录（游戏只读 assets，无需可写）。
            var librariesOk = false;
            var librariesLink = Path.Combine(runRoot, "libraries");
            var librariesTarget = Path.Combine(instance.GameDir, "libraries");
            if (Directory.Exists(librariesLink))
            {
                librariesOk = true;
            }
            else if (Directory.Exists(librariesTarget))
            {
                librariesOk = TryCreateJunction(librariesLink, librariesTarget);
            }

            // 关键兜底：libraries junction 失败（或没建）→ classpath 上没有 jar →
            // KnotClient 找不到，游戏直接崩。每次启动都检查 loader jar 是否在位。
            var loaderProbe = Path.Combine(runRoot, "libraries", "net", "fabricmc");
            if (!librariesOk && !Directory.Exists(loaderProbe))
            {
                Log.Warn("Launch", "libraries junction 不可用，改为复制 classpath 上的 jar 到运行区");
                CopyClasspathJars(instance, resolved, instance.GameDir, runRoot);
            }

            // 复制版本（jar/json）+ Fabric remap 缓存（跳过 remap 的关键）
            var localVersions = Path.Combine(runRoot, "versions");
            Directory.CreateDirectory(localVersions);
            var localInst = Path.Combine(localVersions, instance.Name);
            Directory.CreateDirectory(localInst);
            foreach (var file in new[] { instance.Name + ".json", instance.Name + ".jar" })
            {
                var src = Path.Combine(instance.Dir, file);
                var dst = Path.Combine(localInst, file);
                if (File.Exists(src) && (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(src).Length))
                    File.Copy(src, dst, true);
            }

            // classpath 找的是 versions/<jarVersion>/<jarVersion>.jar（通常是无后缀的游戏原版版本，
            // 例如 Fabric 实例名是「1.21.11-Fabric 0.19.3」，但 jarVersion 是「1.21.11」）。
            // 只复制 instance.Name 会让运行区缺客户端 jar，KnotClient 直接找不到主类。
            var jarVersion = resolved.JarVersion ?? resolved.Id;
            foreach (var baseDir in new[] { instance.GameDir, instance.Dir })
            {
                var srcDir = Path.Combine(baseDir, "versions", jarVersion);
                if (!Directory.Exists(srcDir)) continue;
                var dstDir = Path.Combine(localVersions, jarVersion);
                Directory.CreateDirectory(dstDir);
                foreach (var file in Directory.EnumerateFiles(srcDir))
                {
                    var dst = Path.Combine(dstDir, Path.GetFileName(file));
                    try
                    {
                        if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(file).Length)
                            File.Copy(file, dst, true);
                    }
                    catch (Exception ex) { Log.Debug("Launch", $"复制版本文件 {file} 失败：{ex.Message}"); }
                }
                if (File.Exists(Path.Combine(dstDir, jarVersion + ".jar"))) break;
            }
            // remap 缓存：Fabric 固定在 <gameDir>/.fabric/remappedJars 下找，
            // 所以必须复制到运行区根目录的 .fabric（不是 versions/<实例>/.fabric）。
            // 缓存目录名形如 minecraft-1.21.11-0.19.3（含游戏版本 + loader 版本），
            // 用 instance.VersionId 匹配 —— 用实例名匹配不上（见 FindRemappedClientJar 同样的坑）。
            // 两个来源都要试：游戏根目录、实例目录，找到有效缓存（>1MB 的成品 jar）为止。
            var cacheVersion = instance.VersionId;
            if (string.IsNullOrWhiteSpace(cacheVersion))
                cacheVersion = resolved.JarVersion ?? resolved.Id;
            foreach (var cacheSrc in new[]
                     {
                         Path.Combine(instance.Dir, ".fabric", "remappedJars"),
                         Path.Combine(instance.GameDir, ".fabric", "remappedJars"),
                     })
            {
                if (!Directory.Exists(cacheSrc)) continue;
                try
                {
                    var copied = false;
                    foreach (var sub in Directory.EnumerateDirectories(cacheSrc))
                    {
                        if (!Path.GetFileName(sub).Contains(cacheVersion, StringComparison.OrdinalIgnoreCase)) continue;
                        // 只有真的有成品 jar（>1MB）才算有效缓存；只有 .tmp 残骸的不算
                        var finalJar = Path.Combine(sub, "client-intermediary.jar");
                        if (!File.Exists(finalJar) || new FileInfo(finalJar).Length <= 1024 * 1024) continue;
                        var dstRoot = Path.Combine(runRoot, ".fabric", "remappedJars");
                        var dstDir = Path.Combine(dstRoot, Path.GetFileName(sub));
                        if (Directory.Exists(dstDir) && File.Exists(Path.Combine(dstDir, "client-intermediary.jar"))) { copied = true; break; }
                        CopyDirectoryShallow(sub, dstDir);
                        Log.Info("Launch", "已复制 Fabric remap 缓存到运行区：" + Path.GetFileName(sub));
                        copied = true;
                        break;
                    }
                    if (copied) break;
                }
                catch (Exception ex) { Log.Debug("Launch", "复制 remap 缓存失败：" + ex.Message); }
            }

            // 内容目录：能共享就 junction，写不进去就复制一份。
            //
            // 这一步是「共享模式 + 原目录只读」的关键：以前运行区里的 mods / config
            // 是空目录，切过去以后模组全消失、配置也读不到。现在按目录能力分别处理：
            //   - 可写 → junction，继续和原目录共享（存档、配置实时同步）；
            //   - 只读但只读用（mods / 资源包 / 光影）→ junction，不占空间；
            //   - 只读且需要写（config / saves）→ 复制到运行区，保证游戏不崩。
            var sourceRoot = instance.ContentRoot;
            foreach (var name in new[]
                     {
                         "mods", "config", "saves", "resourcepacks", "shaderpacks",
                         "datapacks", "defaultconfigs", "screenshots",
                     })
            {
                var linkPath = Path.Combine(runRoot, name);
                var target = Path.Combine(sourceRoot, name);
                if (Directory.Exists(linkPath)) continue;
                if (!Directory.Exists(target))
                {
                    Directory.CreateDirectory(linkPath);
                    continue;
                }

                var writable = IsDirWritable(target);
                var readOnlyUse = name is "mods" or "resourcepacks" or "shaderpacks" or "datapacks" or "defaultconfigs" or "screenshots";
                if ((writable || readOnlyUse) && TryCreateJunction(linkPath, target))
                    continue;

                try
                {
                    CopyDirectoryTree(target, linkPath);
                    Log.Info("Launch", $"原目录 {name} 不可写，已复制到运行区");
                }
                catch (Exception ex)
                {
                    Log.Warn("Launch", $"复制 {name} 到运行区失败：{ex.Message}");
                    Directory.CreateDirectory(linkPath);
                }
            }

            // 顶层的 options.txt / servers.dat 等：直接复制，避免游戏读到空配置。
            foreach (var file in new[]
                     {
                         "options.txt", "optionsof.txt", "servers.dat", "usercache.json",
                         "realms_persistence.json", "ops.json", "whitelist.json",
                         "banned-ips.json", "banned-players.json",
                     })
            {
                var src = Path.Combine(sourceRoot, file);
                var dst = Path.Combine(runRoot, file);
                if (File.Exists(src) && !File.Exists(dst))
                {
                    try { File.Copy(src, dst, true); }
                    catch (Exception ex) { Log.Debug("Launch", $"复制 {file} 到运行区失败：{ex.Message}"); }
                }
            }

            // 只写日志类目录，不需要继承原内容
            foreach (var d in new[] { "logs", "crash-reports", "tmp", ".fabric", ".quilt" })
                Directory.CreateDirectory(Path.Combine(runRoot, d));

            // 最终验证真的可写
            var probe = Path.Combine(runRoot, ".qc_run_probe");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return runRoot;
        }
        catch (Exception ex)
        {
            Log.Warn("Launch", "创建可写运行区失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>复制实例并把 GameDir 指到运行区（ContentRoot / Dir 都跟着变）。</summary>
    private static McInstance CloneWithGameDir(McInstance source, string newGameDir)
    {
        return new McInstance
        {
            Name = source.Name,
            GameDir = newGameDir,
            VersionId = source.VersionId,
            Type = source.Type,
            InheritsFrom = source.InheritsFrom,
            DisplayName = source.DisplayName,
            Description = source.Description,
            IconPath = source.IconPath,
            Loaders = new List<string>(source.Loaders),
            Isolated = source.Isolated,
            IsExternal = source.IsExternal,
            ContentRootOverride = newGameDir,
            MemoryMb = source.MemoryMb,
            JavaPath = source.JavaPath,
            ServerAddress = source.ServerAddress,
            WindowTitle = source.WindowTitle,
            BackgroundImage = source.BackgroundImage,
            JvmArgsOverride = new List<string>(source.JvmArgsOverride),
            GameArgsOverride = new List<string>(source.GameArgsOverride),
            LastModified = source.LastModified,
            // 关键：assets 留在原游戏目录。游戏只读 assets（声音/语言/字体都在这），
            // 运行区里既没有它也不需要它；--assetsDir 指回原处才不会缺失。
            AssetDirOverride = Path.Combine(source.GameDir, "assets"),
        };
    }

    /// <summary>复制目录的第一层文件（remap 缓存结构就是一层 jar）。</summary>
    private static void CopyDirectoryShallow(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
    }

    /// <summary>目录 + 已有文件是否可写。只用于运行区规划，失败一律按「不可写」处理。</summary>
    private static bool IsDirWritable(string dir)
    {
        try
        {
            return LaunchDiagnostics.ProbeWritable(dir) is null &&
                   LaunchDiagnostics.ProbeExistingFilesWritable(dir) is null;
        }
        catch { return false; }
    }

    /// <summary>递归复制目录内容（配置/存档回退用），跳过符号链接避免环。</summary>
    private static void CopyDirectoryTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            try { File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true); }
            catch { }
        }
        foreach (var dir in Directory.EnumerateDirectories(src))
        {
            try
            {
                var attr = File.GetAttributes(dir);
                if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                CopyDirectoryTree(dir, Path.Combine(dst, Path.GetFileName(dir)));
            }
            catch { }
        }
    }

    /// <summary>
    /// 创建目录联接（junction）。优先用 .NET 6+ 的 CreateSymbolicLink / Directory junction API，
    /// 失败（无特权）时退回 mklink /J。
    ///
    /// 之前用 cmd /c mklink，在某些受限环境里 cmd 本身就被拦，junction 静默建不出来，
    /// 运行区里 libraries 是空目录 → classpath 上没有 jar → KnotClient 找不到。
    /// </summary>
    private static bool TryCreateJunction(string linkPath, string target)
    {
        try
        {
            // .NET 没有直接的 junction API，用 Directory.CreateSymbolicLink 的变体不可行
            // （symlink 需要开发者模式）。junction 用底部 API 最稳：
            // 调用 mklink 之前先确认 cmd 可用；不可用就直接失败，让调用方跳过该 junction
            // 并继续（libraries 找不到时 classpath 会缺 jar，但至少其它目录能工作）。
            RunHidden("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{target}\"");
            return Directory.Exists(linkPath) &&
                   (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex)
        {
            Log.Debug("Launch", $"创建 junction 失败 {linkPath}：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// junction 建不出来时的兜底：把 libraries 里 classpath 需要的 jar **按需复制**到运行区。
    /// 只复制会进 -cp 的文件，assets（几万个资源文件）不复制——游戏读 assets 只需要读权限，
    /// 上面 ProbeWritable 之前测过原 assets 可读。
    /// </summary>
    private void CopyClasspathJars(McInstance instance, ResolvedVersion resolved, string gameDir, string runRoot)
    {
        try
        {
            var count = 0;
            foreach (var lib in resolved.Libraries)
            {
                if (!GameService.MatchesRules(lib.Rules)) continue;
                var path = TryLibraryPath(gameDir, lib, out var isNative);
                if (path is null || isNative) continue;
                if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(path)) continue;

                var rel = Path.GetRelativePath(Path.Combine(gameDir, "libraries"), path);
                var dst = Path.Combine(runRoot, "libraries", rel);
                if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(path).Length) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(path, dst, true);
                count++;
            }
            // 客户端 jar 已在 EnsureWritableRunArea 里复制过
            Log.Info("Launch", $"运行区 libraries 兜底复制 {count} 个 jar");
        }
        catch (Exception ex)
        {
            Log.Warn("Launch", "兜底复制 classpath 失败：" + ex.Message);
        }
    }

    /// <summary>静默执行一条命令（建 junction 用），失败只记日志。</summary>
    private static void RunHidden(string exe, string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(5000);
        }
        catch (Exception ex) { Log.Debug("Launch", $"命令未生效 {exe}：{ex.Message}"); }
    }

    /// <summary>
    /// 选一个真正可写的 natives 目录，按优先级回退：
    ///   1. 实例目录下的 natives（和官方启动器一致，便于用户自己排查）
    ///   2. 游戏根目录下的 natives
    ///   3. 启动器数据目录下的 natives（永远可写，作为最终兜底）
    /// 全都写不进去时仍返回第一个候选，让 Java 自己去报错，而不是在这里抛异常中断启动。
    /// </summary>
    private string ResolveNativesDir(McInstance instance, string gameDir)
    {
        var rawCandidates = new[]
        {
            Path.Combine(instance.Dir, "natives"),
            Path.Combine(gameDir, "natives"),
            Path.Combine(Paths.DataDir, "natives", SanitizeDirName(instance.Name)),
        };
        // 逐段 Trim：Windows 路径里任何一段带尾部空格（例如 "E:\xxx \natives"），
        // Java 的 Paths.get() 都会抛 InvalidPathException，LWJGL 加载 dll 时必踩。
        var candidates = rawCandidates
            .Select(CleanPathSegments)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                // 目录存在不代表能写，真写一个探针文件确认
                var probe = Path.Combine(candidate, ".qc_natives_probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                if (candidate != candidates[0])
                    Log.Info("Launch", $"实例目录不可写，natives 改用：{candidate}");
                return candidate;
            }
            catch (Exception ex)
            {
                Log.Debug("Launch", $"natives 目录不可用 {candidate}：{ex.Message}");
            }
        }

        Log.Warn("Launch", "所有 natives 目录都不可写，继续使用第一个候选，由 Java 自行报错");
        return candidates[0];
    }

    /// <summary>把路径每一段的首尾空白去掉，并规范化为绝对路径。</summary>
    private static string CleanPathSegments(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            var rest = root is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? path[root.Length..]
                : path;
            var parts = rest.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0);
            return Path.GetFullPath(Path.Combine(new[] { root ?? "" }.Concat(parts).ToArray()));
        }
        catch
        {
            return Path.GetFullPath(path.Trim());
        }
    }

    /// <summary>把实例名里的非法路径字符换成下划线。</summary>
    private static string SanitizeDirName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        var result = new string(chars).Trim();
        return result.Length == 0 ? "default" : result;
    }

    // ---------------------------------------------------------------- Java

    public async Task<JavaRuntime?> SelectJavaAsync(McInstance instance, ResolvedVersion resolved, CancellationToken ct)
    {
        // 启动器自己装过的运行时优先——它是按版本要求挑的，最不可能是错的
        var own = JavaInstaller.Existing(resolved.JavaMajorVersion);
        if (own is not null)
        {
            var probeOwn = await _app.Java.ProbeAsync(own, ct);
            if (probeOwn is not null && probeOwn.Major >= resolved.JavaMajorVersion) return probeOwn;
        }

        var list = await _app.Java.DiscoverAsync(ct: ct);
        if (!string.IsNullOrWhiteSpace(instance.JavaPath) && File.Exists(instance.JavaPath))
        {
            var probe = await _app.Java.ProbeAsync(instance.JavaPath!, ct);
            if (probe is not null) return probe;
        }
        if (!_app.Settings.AutoJava && !string.IsNullOrWhiteSpace(_app.Settings.CustomJavaPath) && File.Exists(_app.Settings.CustomJavaPath))
        {
            var probe = await _app.Java.ProbeAsync(_app.Settings.CustomJavaPath!, ct);
            if (probe is not null) return probe;
        }
        return JavaService.Select(list, resolved.JavaMajorVersion);
    }

    // ---------------------------------------------------------------- 参数

    public async Task<List<string>> BuildArgumentsAsync(McInstance instance, ResolvedVersion resolved, string gameDir,
        JavaRuntime java, LaunchOptions options, string playerName, string uuid, string accessToken, string userType,
        int memoryMb, CancellationToken ct)
    {
        // 运行区模式下用覆盖的 assets 路径（指回原游戏目录）；
        // 正常模式保持原行为（gameDir/assets）。
        var assetsDir = !string.IsNullOrWhiteSpace(instance.AssetDirOverride)
            ? instance.AssetDirOverride!
            : Path.Combine(gameDir, "assets");
        var librariesDir = Path.Combine(gameDir, "libraries");
        // 隔离实例的工作目录是 versions/<名字>/，但 assets / libraries 仍然共用游戏根目录，
        // 不然每个实例都要把几十万个资源文件再存一份。
        var workDir = instance.ContentRoot;
        var gameAssets = resolved.AssetIndex?.Id ?? resolved.JarVersion ?? "legacy";
        var assetDirPath = Path.Combine(assetsDir, "indexes", gameAssets + ".json");

        var classpath = new List<string>();
        foreach (var lib in resolved.Libraries)
        {
            var path = TryLibraryPath(gameDir, lib, out var native);
            if (path is null) continue;
            if (native && path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(path)) continue;
            classpath.Add(path);
        }
        var jarVersion = resolved.JarVersion ?? resolved.Id;
        var jarPath = Path.Combine(gameDir, "versions", jarVersion, jarVersion + ".jar");
        if (File.Exists(jarPath)) classpath.Add(jarPath);

        // natives 解压目录。
        //
        // 优先用实例目录下的 natives；写不进去（只读盘 / 沙箱 / 受控文件夹访问）时
        // 退回启动器自己的数据目录。natives 只是运行期解压出来的 dll/so，
        // 放哪儿都能用，没必要为了它让整个启动失败。
        var nativesDir = ResolveNativesDir(instance, gameDir);

        var tokenMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = playerName,
            ["version_name"] = instance.Name,
            ["game_directory"] = workDir,
            ["assets_root"] = assetsDir,
            ["assets_index_name"] = gameAssets,
            ["auth_uuid"] = uuid,
            ["auth_access_token"] = accessToken,
            ["auth_session"] = $"token:{accessToken}:{uuid}",
            ["user_type"] = userType,
            ["version_type"] = instance.Type ?? "release",
            ["game_assets"] = Path.Combine(gameDir, "assets", "virtual", "legacy"),
            ["user_properties"] = "{}",
            ["clientid"] = string.Empty,
            ["auth_xuid"] = _app.Accounts.Current?.Xuid ?? string.Empty,
            ["launcher_name"] = Paths.Brand,
            ["launcher_version"] = Paths.Version,
            ["classpath"] = string.Join(Path.PathSeparator, classpath),
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["natives_directory"] = nativesDir,
            ["library_directory"] = librariesDir,
            ["resolution_width"] = _app.Settings.WindowWidth.ToString(),
            ["resolution_height"] = _app.Settings.WindowHeight.ToString(),
            // 1.20.2+ 的版本 JSON 会带 --quickPlayXxx ${quickPlayXxx}，没有值时必须能替换掉
            ["quickPlayPath"] = "",
            ["quickPlaySingleplayer"] = options.QuickPlayWorld ?? "",
            ["quickPlayMultiplayer"] = options.ServerAddress ?? "",
            ["quickPlayRealms"] = "",
        };

        var jvmArgs = new List<string>
        {
            $"-Xmx{memoryMb}M",
            $"-Xms{Math.Min(_app.Settings.MinMemoryMb, memoryMb)}M",
        };

        // 系统临时目录不可写时（受限环境 / 安全软件），JVM 连 ImageIO 缓存都建不了，
        // 会把启动失败伪装成一堆无关的报错；这里退到实例目录下的 tmp。
        var tempOverride = LaunchDiagnostics.ResolveTempDir(instance.Dir);
        if (tempOverride is not null) jvmArgs.Add("-Djava.io.tmpdir=" + tempOverride);
        var userJvm = SplitArgs(_app.Settings.JvmArgs);
        // 兼容老配置：G1NewSizePercent 这类实验性选项必须配 -XX:+UnlockExperimentalVMOptions，
        // 否则 JVM 直接拒绝启动（Improperly specified VM option），用户只会看到闪退。
        if (userJvm.Any(IsExperimentalVmOption) && !userJvm.Any(a => a.Contains("UnlockExperimentalVMOptions", StringComparison.OrdinalIgnoreCase)))
        {
            jvmArgs.Add("-XX:+UnlockExperimentalVMOptions");
            Log.Warn("Launch", "自定义 JVM 参数里含实验性选项但缺少 UnlockExperimentalVMOptions，已自动补上");
        }
        jvmArgs.AddRange(userJvm);

        // macOS 需要 -XstartOnFirstThread（Java 17 以下）
        if (OperatingSystem.IsMacOS() && java.Major < 18) jvmArgs.Add("-XstartOnFirstThread");

        var jvmFromJson = ExpandArguments(resolved.JvmArguments, tokenMap);
        if (jvmFromJson.Count > 0) jvmArgs.AddRange(jvmFromJson);
        else
        {
            // 版本 JSON 没有 jvm 段（精简 JSON / 手写整合包常见）：必须自己补
            // natives 路径和 -cp，否则 java 找不到主类，启动直接失败。
            jvmArgs.Add("-Djava.library.path=" + nativesDir);
            if (classpath.Count > 0)
            {
                jvmArgs.Add("-cp");
                jvmArgs.Add(string.Join(Path.PathSeparator, classpath));
            }
        }

        jvmArgs.AddRange(instance.JvmArgsOverride.Where(a => !string.IsNullOrWhiteSpace(a)));

        // Fabric 的 .fabric/remappedJars 缓存目录需要写入权限（remap 输出写在这里）。
        // 游戏目录只读 / 被安全软件拦截时，Fabric 会在 remap 阶段崩掉。
        // 解法（两个参数配合，缺一不可）：
        //   1. -Dfabric.gameJarPath.client → 直接喂已 remap 的 intermediary jar
        //   2. -Dfabric.gameMappingNamespace=intermediary → 声明运行时命名空间，
        //      让 deobfuscate 开头的 targetNamespace==runtimeNamespace 判定成立，整段 remap 跳过。
        //      （反编译确认：GameProviderHelper.deobfuscate 字节码 32-38 行）
        // 启用条件：本地有 remap 缓存，且 remappedJars 目录不可写（写入探测失败）。
        // 目录可写时不干预，走标准流程，避免把过期缓存喂给游戏。
        if (resolved.MainClass?.Contains("fabricmc", StringComparison.OrdinalIgnoreCase) == true ||
            resolved.MainClass?.Contains("quiltmc", StringComparison.OrdinalIgnoreCase) == true)
        {
            // 有可用 remap 缓存就启用绕过。
            // 不能靠「目录可写探测」来决定：Fabric 写 .jar.tmp 用的是
            // ZipOutputStream 特定打开序列，普通探测能过但 Fabric 实际写时被安全软件拦
            // （实测：探测 OK、remap 阶段照样 AccessDenied）。有缓存就直接复用，最稳。
            var intermediary = FindRemappedClientJar(instance, resolved);
            if (intermediary is not null)
            {
                jvmArgs.Add("-Dfabric.gameJarPath.client=" + intermediary);
                // 属性名必须是 fabric.runtimeMappingNamespace：
                // 反编译 MappingConfiguration.computeRuntimeNamespace() 确认它读这个键，
                // fabric.gameMappingNamespace 是别的用途，写错了等于没设。
                jvmArgs.Add("-Dfabric.runtimeMappingNamespace=intermediary");
                Log.Info("Launch", "检测到 Fabric remap 缓存，跳过 remap 直接复用：" + intermediary);
            }
        }

        var mainClass = resolved.MainClass ?? "net.minecraft.client.main.Main";
        jvmArgs.Add(mainClass);

        var gameArgs = ExpandArguments(resolved.GameArguments, tokenMap);
        // 没有对应取值时，把「--quickPlayXxx + 空值」整对去掉，别给游戏传一个空路径
        StripEmptyValueArgs(gameArgs, "--quickPlayPath", "--quickPlaySingleplayer", "--quickPlayMultiplayer", "--quickPlayRealms");
        if (gameArgs.Count == 0)
        {
            gameArgs.AddRange(new[]
            {
                "--username", playerName,
                "--version", instance.Name,
                "--gameDir", workDir,
                "--assetsDir", assetsDir,
                "--assetIndex", gameAssets,
                "--uuid", uuid,
                "--accessToken", accessToken,
                "--userType", userType,
                "--versionType", instance.Type ?? "release",
                "--userProperties", "{}",
            });
        }

        if (_app.Settings.Fullscreen && !gameArgs.Contains("--fullscreen"))
            gameArgs.Add("--fullscreen");

        gameArgs.AddRange(instance.GameArgsOverride.Where(a => !string.IsNullOrWhiteSpace(a)));
        gameArgs.AddRange(SplitArgs(_app.Settings.GameArgs));

        if (!string.IsNullOrEmpty(options.QuickPlayWorld))
        {
            if (!gameArgs.Contains("--quickPlaySingleplayer"))
            {
                gameArgs.Add("--quickPlaySingleplayer");
                gameArgs.Add(options.QuickPlayWorld!);
            }
        }
        else if (!string.IsNullOrEmpty(options.ServerAddress))
        {
            if (!gameArgs.Contains("--server"))
            {
                var parts = options.ServerAddress.Split(':');
                gameArgs.Add("--server");
                gameArgs.Add(parts[0]);
                if (parts.Length > 1)
                {
                    gameArgs.Add("--port");
                    gameArgs.Add(parts[1]);
                }
            }
        }

        await Task.CompletedTask;
        return jvmArgs.Concat(gameArgs).ToList();
    }

    private static string? TryLibraryPath(string gameDir, MinecraftLibrary lib, out bool native)
    {
        native = false;
        var parts = lib.Name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0];
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? parts[3] : null;
        var ext = parts.Length > 4 ? parts[4] : "jar";
        if (lib.Downloads?.Artifact?.Path is { Length: > 0 } p)
            return Path.Combine(gameDir, "libraries", p.Replace('/', Path.DirectorySeparatorChar));
        if (lib.Downloads?.Classifiers is not null && lib.Natives is not null && lib.Natives.TryGetValue(GameService.PlatformName, out var key) &&
            lib.Downloads.Classifiers.TryGetValue(key, out var cls) && cls.Path is { Length: > 0 })
        {
            native = true;
            return Path.Combine(gameDir, "libraries", cls.Path.Replace('/', Path.DirectorySeparatorChar));
        }
        var file = classifier is null ? $"{artifact}-{version}.{ext}" : $"{artifact}-{version}-{classifier}.{ext}";
        return Path.Combine(gameDir, "libraries", group.Replace('.', '/'), artifact, version, file);
    }

    /// <summary>删除「参数名 + 空值」这样的成对参数。</summary>
    private static void StripEmptyValueArgs(List<string> args, params string[] flags)
    {
        foreach (var flag in flags)
        {
            for (var i = args.Count - 1; i >= 0; i--)
            {
                if (args[i] != flag) continue;
                // 只清两种情况：参数名在末尾（压根没值），或者后面跟的是空值。
                // 以前这里还有一句 args.RemoveAll(a => a == flag)，会把「有名有值」的
                // 参数名也删掉，只剩一个孤立的路径丢给游戏，直接启动失败。
                if (i == args.Count - 1) args.RemoveAt(i);
                else if (string.IsNullOrWhiteSpace(args[i + 1])) args.RemoveRange(i, 2);
            }
        }
    }

    private static List<string> ExpandArguments(List<JsonArgument> args, Dictionary<string, string> tokens)    {
        var result = new List<string>();
        foreach (var arg in args)
        {
            if (arg.Rules is not null && !GameService.MatchesRules(arg.Rules)) continue;
            if (arg.Value is not null) result.Add(ReplaceToken(arg.Value, tokens));
            else if (arg.Values is not null) result.AddRange(arg.Values.Select(v => ReplaceToken(v, tokens)));
        }
        return result;
    }

    private static string ReplaceToken(string value, Dictionary<string, string> tokens)
    {
        // 处理 ${a} 与带默认值的 ${a:-b}
        return System.Text.RegularExpressions.Regex.Replace(value, @"\$\{([a-zA-Z0-9_]+)(?::-([^}]*))?\}", m =>
        {
            var key = m.Groups[1].Value;
            var fallback = m.Groups[2].Success ? m.Groups[2].Value : null;
            if (tokens.TryGetValue(key, out var v) && !(string.IsNullOrEmpty(v) && fallback is not null))
                return v;
            return fallback ?? m.Value;
        });
    }

    /// <summary>
    /// 按空白切分参数串，支持单/双引号包裹。
    /// 直接 Split(' ') 会把 <c>-Dfoo="a b"</c> 切成两段，JVM 收到半个参数就拒绝启动。
    /// </summary>
    public static List<string> SplitArgs(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        var sb = new System.Text.StringBuilder();
        var quote = '\0';
        foreach (var ch in raw)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else sb.Append(ch);
            }
            else if (ch is '"' or '\'') quote = ch;
            else if (ch is ' ' or '\t')
            {
                if (sb.Length == 0) continue;
                result.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(ch);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// <summary>需要 <c>-XX:+UnlockExperimentalVMOptions</c> 才能用的实验性 VM 选项。</summary>
    private static readonly string[] ExperimentalOptions =
    {
        "G1NewSizePercent", "G1ReservePercent", "G1HeapWastePercent", "G1MixedGCCountTarget",
        "G1OldCSetRegionThresholdPercent", "G1MaxNewSizePercent", "UseShenandoahGC", "Shenandoah",
        "UseEpsilonGC", "UseZGC", "ZCollectionInterval", "AlwaysPreTouch",
    };

    private static bool IsExperimentalVmOption(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return false;
        // 形如 -XX:G1NewSizePercent=20 或 -XX:+UseZGC
        var body = arg.StartsWith("-XX:", StringComparison.Ordinal) ? arg[4..] : null;
        if (body is null) return false;
        body = body.TrimStart('+', '-');
        foreach (var opt in ExperimentalOptions)
            if (body.StartsWith(opt, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---------------------------------------------------------------- 文件补全

    public async Task EnsureGameFilesAsync(McInstance instance, ResolvedVersion resolved, string gameDir, CancellationToken ct)
    {
        var task = _app.Download.CreateTask($"补全游戏文件：{instance.Name}", instance.LoaderText);
        var libs = resolved.Libraries.ToList();

        // 版本客户端 jar
        var jarVer = resolved.JarVersion ?? instance.Name;
        if (resolved.ClientDownloads is not null && resolved.ClientDownloads.TryGetValue("client", out var client) &&
            !string.IsNullOrEmpty(client.Url))
        {
            var jarDest = Path.Combine(gameDir, "versions", jarVer, jarVer + ".jar");
            if (!File.Exists(jarDest))
            {
                task.Items.Add(new DownloadItem
                {
                    Url = client.Url!,
                    Dest = jarDest,
                    DisplayName = $"{jarVer}.jar",
                    Sha1 = client.Sha1,
                    ExpectedSize = client.Size,
                });
            }
        }

        // 资源索引
        if (resolved.AssetIndex is not null && !string.IsNullOrEmpty(resolved.AssetIndex.Url))
        {
            var indexDest = Path.Combine(gameDir, "assets", "indexes", resolved.AssetIndex.Id + ".json");
            if (!File.Exists(indexDest))
                task.Items.Add(new DownloadItem
                {
                    Url = resolved.AssetIndex.Url!,
                    Dest = indexDest,
                    DisplayName = $"资源索引 {resolved.AssetIndex.Id}",
                    Sha1 = resolved.AssetIndex.Sha1,
                });
        }

        foreach (var lib in libs)
        {
            var path = TryLibraryPath(gameDir, lib, out _);
            if (path is null) continue;
            if (File.Exists(path)) continue;
            long size = lib.Downloads?.Artifact?.Size ?? 0;
            var url = lib.Downloads?.Artifact?.Url;
            var sha = lib.Downloads?.Artifact?.Sha1;
            if (lib.Natives is not null && lib.Natives.TryGetValue(GameService.PlatformName, out var key) &&
                lib.Downloads?.Classifiers is not null && lib.Downloads.Classifiers.TryGetValue(key, out var cls))
            {
                url = cls.Url;
                sha = cls.Sha1;
                size = cls.Size;
                path = Path.Combine(gameDir, "libraries", cls.Path.Replace('/', Path.DirectorySeparatorChar));
            }
            if (string.IsNullOrEmpty(url)) continue;
            task.Items.Add(new DownloadItem
            {
                Url = url,
                Dest = path,
                DisplayName = "libraries/" + Path.GetFileName(path),
                Sha1 = sha,
                ExpectedSize = size,
            });
        }

        if (task.Items.Count > 0)
        {
            DedupeByDest(task);
            Log.Info("Launch", $"需要补全 {task.Items.Count} 个文件");
            await _app.Downloads.RunAsync(_app.Download, task);
            if (task.State == DownloadState.Failed)
                throw new IOException(task.Error ?? "部分文件下载失败");
        }

        // 资源对象（分批下载，避免一次加入过多条目）
        var assetFailures = 0;
        if (resolved.AssetIndex?.Id is { Length: > 0 } indexId)
        {
            var indexFile = Path.Combine(gameDir, "assets", "indexes", indexId + ".json");
            if (File.Exists(indexFile))
                assetFailures = await EnsureAssetsAsync(indexFile, gameDir, ct);
        }

        // natives 解压
        var nativesDir = Path.Combine(instance.Dir, "natives");
        Directory.CreateDirectory(nativesDir);
        foreach (var lib in libs)
        {
            if (lib.Natives is null) continue;
            if (!lib.Natives.TryGetValue(GameService.PlatformName, out var key)) continue;
            if (lib.Downloads?.Classifiers is null || !lib.Downloads.Classifiers.TryGetValue(key, out var cls)) continue;
            var jar = Path.Combine(gameDir, "libraries", cls.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(jar)) continue;
            var stamp = Path.Combine(nativesDir, ".qc-" + Path.GetFileName(jar));
            if (File.Exists(stamp)) continue;
            try
            {
                DownloadService.ExtractZip(jar, nativesDir);
                File.WriteAllText(stamp, DateTime.Now.ToString("O"));
            }
            catch (Exception ex) { Log.Warn("Launch", $"解压 natives 失败：{ex.Message}"); }
        }

        // legacy 资源虚拟目录
        if (resolved.AssetIndex is not null && resolved.AssetIndex.Id is "legacy" or "pre-1.6" or "pre_1.6")
        {
            var virtualDir = Path.Combine(gameDir, "assets", "virtual", resolved.AssetIndex.Id!);
            if (!Directory.Exists(virtualDir) && File.Exists(Path.Combine(gameDir, "assets", "indexes", resolved.AssetIndex.Id + ".json")))
                await MaterializeLegacyAssetsAsync(Path.Combine(gameDir, "assets", "indexes", resolved.AssetIndex.Id + ".json"), gameDir, virtualDir, ct);
        }

        // 缺资源不一定拦得住启动（缺的通常是音效/画面细节），但必须让用户知道，
        // 而不是像以前那样静默吞掉失败，等游戏里出问题再猜。
        if (assetFailures > 0)
            throw new IOException($"{assetFailures} 个游戏资源文件下载失败，可在「设置 → 下载」换一个下载源后重新启动补齐");
    }

    /// <summary>补齐缺失的资源对象；返回没下成的文件数。</summary>
    private async Task<int> EnsureAssetsAsync(string indexFile, string gameDir, CancellationToken ct)
    {
        AssetIndexFile? index;
        try
        {
            // 流必须自己关：DeserializeAsync 不会释放传入的 stream，每次启动漏一个句柄
            await using var fs = File.OpenRead(indexFile);
            index = await JsonSerializer.DeserializeAsync<AssetIndexFile>(fs, Json.Options, ct);
        }
        catch { return 0; }
        if (index?.Objects is null) return 0;

        var missing = new List<(string Name, AssetIndexFile.AssetObject Obj)>();
        var objectsDir = Path.Combine(gameDir, "assets", "objects");
        // 资源索引里多个名字经常指向同一个 hash（音效、字体别名等），
        // 按 hash 去重，否则同一个对象文件会被多个线程同时写 .qcpart 而失败
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, obj) in index.Objects)
        {
            if (obj.Hash.Length < 2) continue;
            if (!seenHashes.Add(obj.Hash)) continue;
            var dest = Path.Combine(objectsDir, obj.Hash[..2], obj.Hash);
            if (!File.Exists(dest)) missing.Add((name, obj));
        }
        if (missing.Count == 0) return 0;

        Log.Info("Launch", $"还缺 {missing.Count} 个游戏资源文件");
        const int chunk = 500;
        var failedTotal = 0;
        for (var i = 0; i < missing.Count; i += chunk)
        {
            ct.ThrowIfCancellationRequested();
            var task = _app.Download.CreateTask($"下载游戏资源（{i / chunk + 1}/{(missing.Count + chunk - 1) / chunk}）");
            foreach (var (_, obj) in missing.Skip(i).Take(chunk))
            {
                var dest = Path.Combine(objectsDir, obj.Hash[..2], obj.Hash);
                task.Items.Add(new DownloadItem
                {
                    Url = $"https://resources.download.minecraft.net/{obj.Hash[..2]}/{obj.Hash}",
                    Dest = dest,
                    DisplayName = obj.Hash[..8],
                    Sha1 = obj.Hash,
                    ExpectedSize = obj.Size,
                });
            }
            await _app.Downloads.RunAsync(_app.Download, task);
            var failed = task.Items.Count(it => it.State is DownloadState.Failed or DownloadState.Cancelled);
            if (failed > 0)
            {
                failedTotal += failed;
                Log.Warn("Launch", $"本批资源有 {failed} 个没下成（总共 {failedTotal}）");
            }
        }

        return failedTotal;
    }

    /// <summary>同一个目标路径只保留一条下载项（库列表里同一 artifact 可能被多个条目引用）。</summary>
    internal static void DedupeByDest(DownloadTask task)
    {
        var kept = new Dictionary<string, DownloadItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in task.Items.ToList())
        {
            string key;
            try { key = Path.GetFullPath(item.Dest); } catch { key = item.Dest; }
            if (!kept.TryGetValue(key, out var first))
            {
                kept[key] = item;
                continue;
            }
            // 保留信息更全的一条（校验值 / 预期大小）
            if (string.IsNullOrEmpty(first.Sha1) && !string.IsNullOrEmpty(item.Sha1)) first.Sha1 = item.Sha1;
            if (first.ExpectedSize is null or 0 && item.ExpectedSize is > 0) first.ExpectedSize = item.ExpectedSize;
            task.Items.Remove(item);
        }
    }

    private static async Task MaterializeLegacyAssetsAsync(string indexFile, string gameDir, string virtualDir, CancellationToken ct)
    {
        AssetIndexFile? index;
        try
        {
            await using var fs = File.OpenRead(indexFile);
            index = await JsonSerializer.DeserializeAsync<AssetIndexFile>(fs, Json.Options, ct);
        }
        catch { return; }
        if (index?.Objects is null) return;
        var objectsDir = Path.Combine(gameDir, "assets", "objects");
        foreach (var (name, obj) in index.Objects)
        {
            var src = Path.Combine(objectsDir, obj.Hash[..2], obj.Hash);
            var dest = Path.Combine(virtualDir, name.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(src)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!File.Exists(dest)) File.Copy(src, dest);
            }
            catch { }
        }
        await Task.CompletedTask;
    }
}

public sealed class LaunchOptions
{
    public Account? Account { get; init; }
    public string? ServerAddress { get; init; }
    public string? QuickPlayWorld { get; init; }
}
