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
using Quartzcraft.WebShell;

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

    /// <summary>
    /// 一句一行的状态文本（旧接口，保留兼容）。启动进度已经改走 <see cref="ProgressChanged"/>：
    /// 阶段名、明细、计数、百分比、耗时都在进度事件里，不再用一句含糊的话冒充进度。
    /// 故意不再触发它 —— 主窗口（旧版）订阅后会把浮层文字改成单行，反而盖掉阶段明细。
    /// </summary>
#pragma warning disable CS0067
    public event Action<string>? StatusChanged;
#pragma warning restore CS0067

    /// <summary>逐条上报的真实启动进度（阶段 / 明细 / 计数 / 百分比 / 耗时）。</summary>
    public event Action<LaunchProgress>? ProgressChanged;

    /// <summary>一次启动结束（成功 / 失败 / 取消）。界面据此收尾，并把失败阶段与原因留在屏幕上。</summary>
    public event Action<LaunchOutcome>? LaunchFinished;

    /// <summary>
    /// 进度上行通道。用自己实现的同步 IProgress，而不是 <c>Progress&lt;T&gt;</c>：
    /// 后者在没有同步上下文（启动线程）时会把回调丢到线程池，进度会乱序，百分比看着会来回跳。
    /// </summary>
    private readonly InlineProgress _progress = new();

    private sealed class InlineProgress : IProgress<LaunchProgress>
    {
        public event Action<LaunchProgress>? Handler;
        public void Report(LaunchProgress value) => Handler?.Invoke(value);
    }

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

        /// <summary>用户点了「结束游戏」：退出码非 0 是主动结束造成的，不能再当崩溃弹窗。</summary>
        public bool StopRequested { get; set; }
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
        session.StopRequested = true;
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

    public LaunchService(AppServices app)
    {
        _app = app;
        // 事件订阅是后加的，所以这里不能捕获 ProgressChanged 的当前值，必须每次现取。
        _progress.Handler += p =>
        {
            try { ProgressChanged?.Invoke(p); }
            catch (Exception ex) { Log.Debug("Launch", "进度事件处理失败：" + ex.Message); }
        };
    }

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

        var reporter = new LaunchStageReporter(_progress);
        LaunchResult result;
        try
        {
            result = await LaunchCoreAsync(instance, options, reporter, ct);
        }
        catch (OperationCanceledException)
        {
            reporter.Abort("已取消");
            result = new LaunchResult { Success = false, Error = "已取消启动" };
        }
        catch (Exception ex)
        {
            // 阶段内部没兜住的异常：也要留下「卡在哪个阶段」，不能只剩一句「启动失败」
            Log.Error("Launch", "启动流程异常", ex);
            reporter.Abort("异常：" + ex.Message);
            result = new LaunchResult { Success = false, Error = "启动失败：" + ex.Message };
        }
        finally
        {
            Interlocked.Exchange(ref _launchGate, 0);
        }

        // 取消有两种来源：token 被取消，或阶段里主动返回「已取消启动」。
        var cancelled = ct.IsCancellationRequested ||
                        (!result.Success && result.Error is "已取消" or "已取消启动" or "启动器正在关闭，已取消启动");
        var outcome = new LaunchOutcome(
            result.Success,
            cancelled,
            reporter.Stage,
            reporter.StageName,
            reporter.StageIndex,
            LaunchStages.Count,
            reporter.Detail,
            reporter.Done,
            reporter.Total,
            result.Success ? null : result.Error,
            reporter.Elapsed);
        try { LaunchFinished?.Invoke(outcome); }
        catch (Exception ex) { Log.Debug("Launch", "启动结束事件处理失败：" + ex.Message); }
        return result;
    }

    private int _launchGate;

    private async Task<LaunchResult> LaunchCoreAsync(McInstance instance, LaunchOptions options,
        LaunchStageReporter reporter, CancellationToken ct = default)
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

        // ---------------------------------------------------------------- 阶段 1/9 目录与账号
        // 账号只依赖设置，和版本无关，提前拿：阶段内部真实步骤数要用它决定（微软账号多一步登录校验）。
        var account = options.Account ?? _app.Accounts.Current;
        account ??= _app.Accounts.Store.Snapshot().FirstOrDefault();
        var microsoft = account is { Type: AccountType.Microsoft };
        reporter.Begin(LaunchStage.Environment, microsoft ? 3 : 2, "正在检查游戏目录写入权限…");

        var gameDir = instance.GameDir;

        // 0) 目录自检：只作为预警，绝不改变游戏目录。
        //
        // 这里曾经有一条错误设计：探测到「不可写」就把实例复制/联接出一份
        // 「可写运行区」，然后把 --gameDir 指过去。后果很严重——共享（引用原位置）
        // 实例一旦走进这条路，游戏读写的 config / saves / mods 全落在数据目录的
        // runs\<实例名> 下，用户在存档里看到的一切改动都不会回到原目录，
        // 共享模式名存实亡，还多出一份 400MB 的副本。
        //
        // 现在的原则很简单：共享模式就是原目录模式。探测结果只用来提示，
        // 目录能写就直接写原目录；写不进去就让游戏自己报错（启动后诊断会翻译成人话），
        // 绝不替用户换一个目录跑。
        var envError = LaunchDiagnostics.Prepare(instance.ContentRoot, instance.Dir);
        if (envError is not null)
        {
            Log.Warn("Launch", "目录自检未通过，仍按原目录启动（写入类操作可能失败）：" + envError.Replace('\n', ' '));
            // 只留一行摘要，完整原因在日志里。注意措辞：不再说「已切换运行区」。
            warnings.Add("目录写入受限，仍按原目录启动（共享模式不会复制文件）：" + envError.Split('\n')[0]);
        }
        reporter.Report(1, 1, envError is null
            ? $"目录可写：{gameDir}"
            : $"目录写入受限，仍按原目录启动：{envError.Split('\n')[0]}", force: true);

        // 3) 准备账号（提前到这里：账号只依赖设置，和版本无关）
        reporter.NextStep(microsoft ? 3 : 2, "正在准备启动账号…");
        string playerName, uuid, accessToken, userType;
        if (account is null)
        {
            playerName = string.IsNullOrWhiteSpace(_app.Settings.PlayerName) ? "Player" : _app.Settings.PlayerName;
            uuid = AccountService.OfflineUuid(playerName);
            accessToken = "0";
            userType = "legacy";
            Log.Info("Launch", "未选择账号，使用默认离线玩家名启动");
            reporter.Report(1, 1, $"使用离线玩家名：{playerName}", force: true);
        }
        else
        {
            if (microsoft)
            {
                reporter.NextStep(3, $"正在校验微软登录（{account.Name}）…");
                var ok = await _app.Accounts.EnsureValidAsync(account, ct);
                if (!ok)
                    return new LaunchResult { Success = false, Error = "微软账号登录已过期且无法自动刷新，请在「账号」页重新登录。" };
            }
            playerName = account.Name;
            uuid = account.Uuid;
            accessToken = account.AccessToken ?? "0";
            userType = account.Type == AccountType.Microsoft ? "msa" : account.Type == AccountType.ThirdParty ? "mojang" : "legacy";
            // 干跑只验证流程，不动「最近使用」这类用户状态
            if (!options.DryRun)
            {
                account.LastUsedAt = DateTime.Now;
                _app.Accounts.Select(account);
            }
            reporter.Report(1, 1,
                $"账号就绪：{playerName}（{(microsoft ? "微软登录已校验" : "离线账号")}）", force: true);
        }

        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 阶段 2/9 版本
        reporter.Begin(LaunchStage.Version, 2, "正在读取版本 JSON…");
        ResolvedVersion resolved;
        try
        {
            resolved = await ResolveVersionWithProgressAsync(instance, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new LaunchResult { Success = false, Error = "版本解析失败：" + ex.Message };
        }
        reporter.Report(1, 1,
            $"版本已解析：游戏版本 {resolved.JarVersion}，主类 {resolved.MainClass}", force: true);

        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 阶段 3/9 Java
        reporter.Begin(LaunchStage.Java, 1, $"正在查找可用的 Java {resolved.JavaMajorVersion}…");
        var java = await SelectJavaAsync(instance, resolved, ct);
        reporter.Report(1, 1, java is null
            ? $"本机没有满足 Java {resolved.JavaMajorVersion} 的运行时"
            : $"已定位 Java {java.Major}：{java.Path}", force: true);

        if (java is null && _app.Settings.AutoCheckJava && resolved.JavaMajorVersion > 0)
        {
            var major = resolved.JavaMajorVersion;
            if (options.DryRun)
            {
                // 干跑不装东西：只说明「本来会装什么」，避免把一次自检变成一次下载
                reporter.Note($"干跑：未找到 Java {major}，跳过自动安装");
            }
            else
            {
                Log.Info("Launch", $"没有找到合适的 Java {major}，开始自动安装");
                reporter.NextStep(2, $"未找到 Java {major}，正在自动下载安装…");
                try
                {
                    var installed = await JavaInstaller.InstallAsync(major, m =>
                    {
                        Log.Info("Java", m);
                        reporter.Report(0, 0, m);
                    }, ct);
                    if (installed is not null)
                    {
                        reporter.Note("正在校验新装的 Java…");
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
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log.Warn("Java", "自动安装失败：" + ex.Message);
                }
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
        reporter.Report(1, 1, $"Java 已就绪：{java.Major}（{java.Path}）", force: true);

        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 阶段 4/9 库文件
        // 客户端 jar 与 libraries：逐文件计数，缺失时按文件补齐。
        // 两个子步骤：校验（前一半权重）+ 补齐（后一半权重），补齐时进度条也不会停。
        reporter.Begin(LaunchStage.Libraries, 2, "正在检查客户端 jar 与 libraries…");
        await VerifyLibrariesAsync(instance, resolved, gameDir,
            !options.DryRun && _app.Settings.AutoVerifyFiles, warnings, reporter, ct);

        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 阶段 5/9 资源
        // 资源索引与 assets：按索引里的对象（hash 去重）逐文件计数；同样分「校验 / 补齐」两步。
        reporter.Begin(LaunchStage.Assets, 2, "正在检查资源索引与 assets…");
        await VerifyAssetsAsync(instance, resolved, gameDir,
            !options.DryRun && _app.Settings.AutoVerifyFiles, warnings, reporter, ct);

        ct.ThrowIfCancellationRequested();

        // ---------------------------------------------------------------- 阶段 6/9 natives
        // natives 解压。必须无条件做，而且做在「真正会被 -Djava.library.path 指向的那个目录」。
        //
        // 之前只在文件补全成功时顺带解压到 instance.Dir\natives；一旦补全抛错（镜像连不上），
        // 这一步就被跳过，游戏启动直接 UnsatisfiedLinkError: Failed to locate library: lwjgl.dll。
        // 共享实例更明显：原目录从来没解压过 natives，只有旧的运行区副本里有。
        reporter.Begin(LaunchStage.Natives, 1, "正在检查本平台的 natives…");
        try
        {
            await EnsureNativesAsync(instance, resolved, gameDir, reporter, options.DryRun, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn("Launch", "natives 解压失败：" + ex.Message);
            warnings.Add("natives 解压未完成：" + ex.Message);
        }

        ct.ThrowIfCancellationRequested();

        // 1.5) 启动必需文件是否齐全：缺了直接给出精确清单，
        // 而不是让用户去猜 Java 的 FileNotFoundException。
        var missingCritical = FindMissingCriticalFiles(instance, resolved, gameDir);
        if (missingCritical.Count > 0)
        {
            return new LaunchResult
            {
                Success = false,
                PermissionBlocked = false,
                Error = "缺少启动必需的游戏文件，无法继续：\n· " +
                        string.Join("\n· ", missingCritical.Take(10)) +
                        (missingCritical.Count > 10 ? $"\n…共缺 {missingCritical.Count} 项" : "") +
                        "\n\n请在实例详情页运行「校验文件」补齐，或检查游戏目录是否被移动。",
            };
        }

        // ---------------------------------------------------------------- 阶段 7/9 classpath
        reporter.Begin(LaunchStage.Classpath, 1, "正在拼装 classpath…");
        // 6 GB 是启动器允许的上限：旧配置或智能建议再高也压回来，避免一开游戏整机卡死。
        var memoryMb = Math.Clamp(instance.MemoryMb ?? _app.Settings.MaxMemoryMb, 256, 6144);
        if (instance.MemoryMb is null && _app.Settings.SmartMemory)
        {
            // 智能分配：模组越多给得越多，但一定给系统留够余量，避免整机被拖死。
            var advice = MemoryAdvisor.Recommend(MemoryAdvisor.CountMods(instance.ContentRoot));
            memoryMb = Math.Clamp(advice.MemoryMb, _app.Settings.MinMemoryMb, 6144);
            Log.Info("Launch", $"智能内存：{advice.Reason}");
        }
        var args = await BuildArgumentsAsync(instance, resolved, gameDir, java, options, playerName, uuid, accessToken, userType, memoryMb, ct,
            (done, total) => reporter.Report(done, total,
                total > 0 ? $"已加入 classpath {done:N0} / {total:N0} 个库" : $"已加入 classpath {done:N0} 个库"));
        reporter.Report(1, 1, $"启动参数已就绪（{args.Count} 个参数，内存 {memoryMb}MB）", force: true);

        if (options.DryRun)
        {
            // 干跑（自检用）：版本解析、文件校验、参数拼装全部走真流程，只是不 spawn java。
            // 这样能验证进度上报本身是真的，又不会真的把游戏拉起来。
            Log.Info("Launch", "干跑：解析与文件校验已完成，未启动 java 进程");
            warnings.Add("干跑：只做了版本解析与文件校验，没有启动游戏");
            return new LaunchResult { Success = true, LaunchedInstance = instance.Name, Warnings = warnings };
        }

        // 启动前把界面语言写进实例的 options.txt：启动器选什么语言，进游戏就是什么语言。
        // 写失败只记日志、不拦启动（游戏会沿用上一次的语言）。
        try
        {
            var mcLanguage = GameLanguage.Map(_app.Settings.Language);
            if (GameLanguage.ApplyToGameDir(instance.ContentRoot, _app.Settings.Language, out var langChanged) && langChanged)
                Log.Info("Launch", $"游戏语言已同步为 {mcLanguage}（{GameLanguage.OptionsPath(instance.ContentRoot)}）");
        }
        catch (Exception ex)
        {
            Log.Warn("Launch", "同步游戏语言失败：" + ex.Message);
        }

        // 新世界预设：只对「上次启动之后新出现」的存档应用一次，已存在的世界不动。
        try
        {
            var applied = WorldPresets.ApplyPending(_app, instance);
            if (applied > 0) Log.Info("Launch", $"启动前对 {applied} 个新世界应用了预设「{WorldPresets.ActiveName}」");
        }
        catch (Exception ex)
        {
            Log.Warn("Preset", "应用新世界预设失败（不影响启动）：" + ex.Message);
        }

        // 自动更新资源：只替换「与当前实例兼容」的最新版本，失败不拦启动。
        if (_app.Settings.AutoUpdateResources)
        {
            try
            {
                var updated = await _app.Updater.AutoApplyCompatibleAsync(instance,
                    msg => Log.Info("Update", msg), ct);
                if (updated > 0) Log.Info("Update", "启动前自动更新了 " + updated + " 个资源");
            }
            catch (Exception ex)
            {
                Log.Warn("Update", "自动更新资源失败（不影响启动）：" + ex.Message);
            }
        }

        // ---------------------------------------------------------------- 阶段 8/9
        //
        // 真正开进程之前再确认一次：①用户是否取消了启动（浮层的「取消」必须立刻生效，
        // 不能等下载/校验走完才理人）；②启动器是否正在关窗（否则关了窗还冒出一个游戏）。
        reporter.Begin(LaunchStage.Process, 1, "正在拉起 Java 进程…");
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

            reporter.Report(0, 1, $"正在拉起 Java 进程（{Path.GetFileName(java.Path)}）…", force: true);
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
        reporter.Report(1, 1, $"Java 进程已启动（PID {running.Process.Id}）", force: true);

        // 进程一拉起就占住 Active，避免这段时间里再点一次启动又拉一个 java。
        // 但「结束游戏」按钮要等窗口信号出现后再切（RunningChanged 在下面才触发）。
        var started = DateTime.Now;
        // Instance 记的是界面实例（身份不变），RunInstance 记的是真正跑的目录（可能是运行区克隆）
        var session = new GameSession { Instance = uiInstance, RunInstance = instance, Process = running, StartedAt = started, PlayerName = playerName };
        Active = session;

        var announced = false;                 // 是否已经向界面宣告「游戏起来了」
        var cancelledDuringWait = false;       // 用户主动取消：别再把这次退出当成崩溃弹窗
        string? lastGameLine = null;           // 游戏最新一行输出：等待窗口时显示给用户，证明进程真的在动
        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        running.OutputReceived += line =>
        {
            if (!string.IsNullOrWhiteSpace(line)) lastGameLine = line.Trim();
            var marker = DetectLaunchSignal(line);
            if (marker is not null && signalTcs.TrySetResult(marker))
                Log.Info("LaunchStage", $"检测到启动信号（{marker}）：{line.Trim()}");
        };

        running.Exited += code =>
        {
            exitTcs.TrySetResult(code);
            var elapsed = DateTime.Now - started;
            Log.Info("Launch", $"游戏进程退出（{code}），进程存活 {elapsed:hh\\:mm\\:ss}");
            if (announced)
            {
                // 超过一分钟才补记剩余时长；不足一分钟的那次已经在启动时记过了
                if (elapsed.TotalMinutes >= 1)
                {
                    try { _app.Plays.Add(started, (int)Math.Round(elapsed.TotalMinutes) - 1, uiInstance.Name); }
                    catch (Exception ex) { Log.Warn("Play", ex.Message); }
                }
                // 实例累计时长：不足一分钟也记，几秒钟的闪退同样是「玩过」的证据
                try { _app.Stats.AddSeconds(uiInstance, (long)Math.Round(elapsed.TotalSeconds)); }
                catch (Exception ex) { Log.Warn("Stats", ex.Message); }
            }
            if (Active == session)
            {
                Active = null;
                RunningChanged?.Invoke(null);
            }
            LaunchEnded?.Invoke(uiInstance, code);

            // 两分钟内非零退出，基本可以判定为“没启动起来”，把输出翻译成可执行的建议。
            // 用户自己点取消的不弹：那是主动行为，不是崩溃。
            // 另外：玩了一段时间才退出、但这次启动之后确实新写出了 crash-report / hs_err，
            // 同样是真崩溃，不能因为超过两分钟就静默（这是「异常退出自动分析」的兜底）。
            var freshCrash = CrashAnalyzer.HasFreshCrashArtifacts(instance.ContentRoot, started);
            if (code != 0 && (elapsed < TimeSpan.FromSeconds(120) || freshCrash) && !cancelledDuringWait && !session.StopRequested)
            {
                IReadOnlyList<string> tail;
                lock (logLines) tail = logLines.TakeLast(400).ToList();
                var diagnosis = LaunchDiagnostics.Analyze(tail, code) with { SecondsSinceLaunch = elapsed.TotalSeconds };
                Log.Warn("Launch", $"启动异常：{diagnosis.Title}｜{diagnosis.Summary}");
                LaunchCrashed?.Invoke(uiInstance, diagnosis, tail);
            }
        };

        // ---------------------------------------------------------------- 阶段 9/9
        // 等真实信号：游戏窗口句柄出现，或日志里出现 Setting user / LWJGL / Created 等。
        // 这一步不是假等待——每 0.5s 重新看一次进程状态、窗口句柄和日志行数，界面同步显示。
        reporter.Begin(LaunchStage.Window, 1, "已发出启动命令，正在等待游戏窗口…");
        var waitSw = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(300);
        string? signal = null;
        var exitCode = int.MinValue;

        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                cancelledDuringWait = true;
                Log.Info("Launch", "等待窗口阶段被取消，结束刚拉起的 Java 进程");
                running.Kill();
                reporter.Abort("已取消");
                if (Active == session)
                {
                    Active = null;
                    RunningChanged?.Invoke(null);
                }
                return new LaunchResult { Success = false, Error = "已取消启动" };
            }
            if (signalTcs.Task.IsCompleted)
            {
                signal = signalTcs.Task.Result;
                break;
            }
            if (TryHasExited(running, out var code))
            {
                exitCode = exitTcs.Task.IsCompleted ? exitTcs.Task.Result : code;
                break;
            }
            if (TryGetWindowHandle(running, out var hwnd))
            {
                signal = $"游戏窗口已出现（HWND 0x{hwnd:X}）";
                Log.Info("LaunchStage", $"检测到启动信号（{signal}），等待 {waitSw.Elapsed.TotalSeconds:0.0}s");
                break;
            }
            if (waitSw.Elapsed >= limit) break;

            int logCount;
            lock (logLines) logCount = logLines.Count;
            // 这一步拿不到总数（游戏多久出窗口无法预知），所以只报「已等待 X 秒 + 真实日志行数 + 最新一行」，
            // 不假造百分比；用户能清楚看到进程还活着、走到哪一步了。
            var latest = lastGameLine is { Length: > 0 } l ? ProgressText.Short(l, 44) : null;
            reporter.Report(0, 0, latest is null
                ? $"已等待 {waitSw.Elapsed.TotalSeconds:0.0}s · 日志 {logCount:N0} 行 · 正在等待窗口句柄"
                : $"已等待 {waitSw.Elapsed.TotalSeconds:0.0}s · 日志 {logCount:N0} 行 · 最新：{latest}", force: true);
            await Task.WhenAny(signalTcs.Task, exitTcs.Task, Task.Delay(500, ct));
        }

        if (signal is null && exitCode != int.MinValue)
        {
            IReadOnlyList<string> tail;
            lock (logLines) tail = logLines.TakeLast(400).ToList();
            var diagnosis = LaunchDiagnostics.Analyze(tail, exitCode);
            reporter.Report(1, 1, $"游戏在窗口出现前退出（代码 {exitCode}）：{diagnosis.Title}", force: true);
            reporter.FinishStage("游戏提前退出");
            Log.Warn("Launch", $"游戏在窗口出现前退出（{exitCode}）：{diagnosis.Title}｜{diagnosis.Summary}");

            // JVM 秒退时 Exited 订阅有可能还没接上（Process 已经退出，事件不再补发），
            // 这里必须主动收尾：否则 Active 永远非空，按钮卡在「结束游戏」，下次启动被闸门挡住。
            if (Active == session)
            {
                Active = null;
                RunningChanged?.Invoke(null);
            }

            return new LaunchResult
            {
                Success = false,
                Error = $"游戏进程在窗口出现前退出（代码 {exitCode}）：{diagnosis.Title}。{diagnosis.Summary}",
                Warnings = warnings,
            };
        }
        if (signal is null)
        {
            signal = "超时未捕获窗口，但进程仍在运行";
            warnings.Add($"等待 {limit.TotalSeconds:0}s 未检测到游戏窗口，但 Java 进程仍在运行（PID {running.Process.Id}），按启动成功处理。");
        }

        announced = true;
        int finalLogCount;
        lock (logLines) finalLogCount = logLines.Count;
        reporter.Report(1, 1,
            $"游戏已启动：{signal}（等待 {waitSw.Elapsed.TotalSeconds:0.0}s，日志 {finalLogCount:N0} 行，启动总耗时 {reporter.Elapsed.TotalSeconds:0.0}s）",
            force: true);
        reporter.FinishStage("成功");

        uiInstance.LastModified = DateTime.Now;
        try { _app.Game.SaveInstanceMetadata(uiInstance); } catch { }

        _app.Recent.RecordInstance(uiInstance);
        if (!string.IsNullOrEmpty(uiInstance.ServerAddress))
            _app.Recent.RecordServer(uiInstance, uiInstance.ServerAddress!, uiInstance.DisplayName ?? uiInstance.Name);

        // 先记一笔"今天玩过"，万一游戏崩了没走到退出回调，日历上也不会漏这一天
        try { _app.Plays.Add(started, 1, uiInstance.Name); } catch (Exception ex) { Log.Warn("Play", ex.Message); }
        // 实例级统计（累计时长 / 启动次数 / 最近一次），界面实例卡要显示它
        try { _app.Stats.MarkLaunch(uiInstance, started); } catch (Exception ex) { Log.Warn("Stats", ex.Message); }
        LaunchStarted?.Invoke(uiInstance);
        RunningChanged?.Invoke(uiInstance);
        Log.Info("Launch", $"启动 {uiInstance.Name}（{playerName}，内存 {memoryMb}MB，Java {java.Major}）：{MaskSecrets(args)}");

        return new LaunchResult
        {
            Success = true,
            Process = running,
            LaunchedInstance = instance.Name,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// 启动参数脱敏：日志会被用户整份贴到群里/反馈区，accessToken 与
    /// token:xxx:uuid 这类会话凭据不能原样落盘。
    /// </summary>
    private static string MaskSecrets(IReadOnlyList<string> args)
    {
        var sb = new System.Text.StringBuilder(args.Count * 12);
        var hideNext = false;
        foreach (var arg in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (hideNext)
            {
                sb.Append("***");
                hideNext = false;
                continue;
            }
            if (string.Equals(arg, "--accessToken", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(arg);
                hideNext = true;
                continue;
            }
            if (arg.StartsWith("token:", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("token:***");
                continue;
            }
            sb.Append(arg);
        }
        return sb.ToString();
    }

    private static bool TryHasExited(ProcessLauncher.RunningProcess running, out int code)
    {
        code = 0;
        try
        {
            if (!running.Process.HasExited) return false;
            code = running.Process.ExitCode;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 游戏主窗口句柄：这是「窗口真的出来了」最硬的证据，比按时间猜可靠。
    /// 只读进程状态，不写任何东西，等待阶段每 0.5s 看一次。
    /// </summary>
    private static bool TryGetWindowHandle(ProcessLauncher.RunningProcess running, out long handle)
    {
        handle = 0;
        try
        {
            if (running.Process.HasExited) return false;
            running.Process.Refresh();
            var hwnd = running.Process.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            handle = hwnd.ToInt64();
            return true;
        }
        catch { return false; }
    }

    /// <summary>从一行游戏日志里认出「已经起来了」的真实信号；认不出返回 null。</summary>
    private static string? DetectLaunchSignal(string line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        if (line.Contains("Setting user", StringComparison.OrdinalIgnoreCase)) return "日志出现 Setting user";
        if (line.Contains("LWJGL Version", StringComparison.OrdinalIgnoreCase)) return "日志出现 LWJGL Version";
        if (line.Contains("Backend library", StringComparison.OrdinalIgnoreCase)) return "日志出现 Backend library";
        if (line.Contains("Created:", StringComparison.Ordinal)) return "日志出现 Created:（窗口已创建）";
        if (line.Contains("Sound engine started", StringComparison.OrdinalIgnoreCase)) return "日志出现 Sound engine started";
        return null;
    }

    /// <summary>
    /// 版本解析也要回报：先把继承链逐层读一遍（每层都真的打开一次 JSON），
    /// 再交给 GameService 做完整合并。这样「解析版本」不再是黑盒。
    /// </summary>
    private async Task<ResolvedVersion> ResolveVersionWithProgressAsync(McInstance instance, LaunchStageReporter reporter, CancellationToken ct)
    {
        var chain = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = instance.Name;
        while (!string.IsNullOrEmpty(current))
        {
            if (!seen.Add(current))
                throw new InvalidDataException($"版本继承链存在循环：{current}");
            var jsonPath = Path.Combine(instance.GameDir, "versions", current, current + ".json");
            if (!File.Exists(jsonPath))
                throw new FileNotFoundException($"缺少依赖版本：{current}（{jsonPath}）");
            chain.Add(current);
            // 继承链是逐层展开的，真实总数事先不可知：报「已读取 N 层」而不是假造 X/Y
            reporter.Report(chain.Count, 0,
                $"已读取 {chain.Count:N0} 层版本 JSON · versions/{current}/{current}.json", force: true);
            current = ReadInheritsFrom(jsonPath);
            ct.ThrowIfCancellationRequested();
        }

        reporter.NextStep(2, $"继承链共 {chain.Count:N0} 层，正在合并参数与依赖…");
        var resolved = await _app.Game.ResolveAsync(instance, ct);
        reporter.Report(1, 1,
            $"合并完成：{resolved.Libraries.Count:N0} 个库，继承链 {chain.Count:N0} 层", force: true);
        return resolved;
    }

    private static string? ReadInheritsFrom(string jsonPath)
    {
        try
        {
            using var fs = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(fs);
            return doc.RootElement.TryGetProperty("inheritsFrom", out var el) ? el.GetString() : null;
        }
        catch { return null; }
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
    /// 把 natives（lwjgl / glfw / OpenAL 等 dll）解压到真正会被 -Djava.library.path 指向的目录。
    ///
    /// 关键点：
    /// · 无条件执行，不受「文件补全是否成功」影响 —— 否则补全过程一抛错，游戏就缺 lwjgl.dll 直接崩；
    /// · 目录由 ResolveNativesDir 决定，保证和启动参数里的是同一个，不会出现「解压到 A、参数指向 B」；
    /// · 共享实例下优先用实例自己的 natives 目录，也就是原位置，不在别处另建一份。
    /// </summary>
    private async Task EnsureNativesAsync(McInstance instance, ResolvedVersion resolved, string gameDir,
        LaunchStageReporter? reporter, bool dryRun, CancellationToken ct)
    {
        var nativesDir = ResolveNativesDir(instance, gameDir);

        // 先把本平台的 natives 包列出来，总数就是真实的「要检查的包数」。
        var jars = new List<string>();
        foreach (var lib in resolved.Libraries)
        {
            var jar = NativeJarOf(lib, gameDir);
            if (jar is not null && File.Exists(jar)) jars.Add(jar);
        }
        reporter?.Report(0, jars.Count, ProgressText.Line("检查 natives 包", 0, jars.Count), force: true);

        var extracted = 0;
        var upToDate = 0;
        for (var i = 0; i < jars.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var jar = jars[i];
            if (dryRun)
            {
                // 干跑只数不写：不在用户的游戏目录里落下 .qc-* 标记，也不解压
                reporter?.Report(i + 1, jars.Count,
                    ProgressText.Line("干跑：检查 natives 包", i + 1, jars.Count, Path.GetFileName(jar)));
                continue;
            }
            var stamp = Path.Combine(nativesDir, ".qc-" + Path.GetFileName(jar));
            // jar 比上次解压新才重解，避免 jar 升级后继续用旧 dll
            if (File.Exists(stamp))
            {
                try
                {
                    if (File.GetLastWriteTime(stamp) >= File.GetLastWriteTime(jar))
                    {
                        upToDate++;
                        reporter?.Report(i + 1, jars.Count,
                            ProgressText.Line("natives 已是最新", i + 1, jars.Count, Path.GetFileName(jar)));
                        continue;
                    }
                }
                catch { }
            }
            reporter?.Report(i, jars.Count, ProgressText.Line("解压 natives", i, jars.Count, Path.GetFileName(jar)));
            try
            {
                ExtractNativesFlat(jar, nativesDir);
                File.WriteAllText(stamp, DateTime.Now.ToString("O"));
                extracted++;
                Log.Info("LaunchStage", $"natives 解压 {Path.GetFileName(jar)} → {nativesDir}（{i + 1}/{jars.Count}）");
            }
            catch (Exception ex) { Log.Warn("Launch", $"解压 natives 失败（{Path.GetFileName(jar)}）：{ex.Message}"); }
            reporter?.Report(i + 1, jars.Count,
                ProgressText.Line("解压 natives", i + 1, jars.Count, Path.GetFileName(jar)));
        }

        if (extracted > 0)
            Log.Info("Launch", $"natives 已解压 {extracted} 个到 {nativesDir}");

        // 缺 lwjgl.dll 游戏必崩（UnsatisfiedLinkError），提前把话说清楚，别让用户对着堆栈猜。
        var dllCount = 0;
        try
        {
            dllCount = Directory.EnumerateFiles(nativesDir, "*.dll", SearchOption.AllDirectories).Count();
            if (dllCount == 0)
                Log.Warn("Launch", "natives 目录里没有任何 dll，游戏很可能启动失败：" + nativesDir);
        }
        catch { }

        if (jars.Count == 0)
            reporter?.Report(1, 1, "该版本没有独立的 natives 包，跳过解压", force: true);
        else
            reporter?.Report(jars.Count, jars.Count, dryRun
                ? $"干跑：{jars.Count:N0} 个 natives 包已检查（未解压），natives 目录现有 {dllCount:N0} 个 DLL"
                : $"natives 已就绪：{dllCount:N0} 个 DLL（本次解压 {extracted} 个，{upToDate} 个已是最新）", force: true);

        await Task.CompletedTask;
    }

    /// <summary>
    /// 找出一个库对应的「本平台 natives jar」路径，没有则返回 null。
    ///
    /// 两种版本 JSON 结构都要认：
    /// · 旧式（1.18 及以前）：libraries 里有 natives 映射 + downloads.classifiers；
    /// · 新式（1.19+，1.21.11 就是这种）：natives 直接作为独立库出现，
    ///   坐标形如 org.lwjgl:lwjgl:3.3.3:natives-windows，没有 natives 字段。
    ///   以前只认旧式，结果现代版本一个 dll 都不解压 —— 共享实例一换回原目录，
    ///   游戏立刻 UnsatisfiedLinkError: Failed to locate library: lwjgl.dll。
    /// </summary>
    private static string? NativeJarOf(MinecraftLibrary lib, string gameDir)
    {
        // 旧式：natives map + classifiers
        if (lib.Natives is not null &&
            lib.Natives.TryGetValue(GameService.PlatformName, out var key) &&
            lib.Downloads?.Classifiers is not null &&
            lib.Downloads.Classifiers.TryGetValue(key, out var cls) &&
            !string.IsNullOrEmpty(cls.Path))
            return Path.Combine(gameDir, "libraries", cls.Path.Replace('/', Path.DirectorySeparatorChar));

        // 新式：坐标里带 natives-<平台> 分类器
        var parts = lib.Name.Split(':');
        if (parts.Length < 4) return null;
        var classifier = parts[3];
        if (!classifier.StartsWith("natives-", StringComparison.OrdinalIgnoreCase)) return null;
        var plat = classifier["natives-".Length..];
        // arm64 的 natives 只有在 arm64 机器上才用
        var isArm64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64;
        if (plat.EndsWith("-arm64", StringComparison.OrdinalIgnoreCase) != isArm64) return null;
        if (!plat.StartsWith(GameService.PlatformName, StringComparison.OrdinalIgnoreCase)) return null;
        // 64 位机器不需要 32 位 natives：旧逻辑把 windows-x86 也一起解压了，
        // 每次启动白解十几个包（实测能占掉十几秒），还可能把 32 位 dll 混进库路径。
        if (!isArm64 && plat.EndsWith("-x86", StringComparison.OrdinalIgnoreCase)) return null;

        if (lib.Downloads?.Artifact?.Path is { Length: > 0 } p)
            return Path.Combine(gameDir, "libraries", p.Replace('/', Path.DirectorySeparatorChar));

        // 没有 downloads 段时按 Maven 坐标拼路径
        var file = $"{parts[1]}-{parts[2]}-{classifier}.jar";
        return Path.Combine(gameDir, "libraries",
            parts[0].Replace('.', Path.DirectorySeparatorChar), parts[1], parts[2], file);
    }

    /// <summary>
    /// 解压 natives jar：**拍平**到目录根，而不是保留 jar 里的 windows/x64/org/lwjgl 层级。
    ///
    /// 官方启动器就是这么做的：让 -Djava.library.path 指向的目录里直接有 lwjgl.dll。
    /// 保留原层级的话 LWJGL 在 java.library.path 根下找不到 dll，
    /// 就会报 UnsatisfiedLinkError: Failed to locate library: lwjgl.dll（这次实测踩到的坑）。
    /// 只取本平台的动态库后缀，jar 里的 .sha1 / .git 之类不释放。
    /// </summary>
    private static void ExtractNativesFlat(string jarPath, string nativesDir)
    {
        Directory.CreateDirectory(nativesDir);
        using var zip = System.IO.Compression.ZipFile.OpenRead(jarPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var name = entry.Name;
            var isLib = OperatingSystem.IsWindows()
                ? name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                : OperatingSystem.IsMacOS()
                    ? name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)
                    : name.EndsWith(".so", StringComparison.OrdinalIgnoreCase);
            if (!isLib) continue;
            var dest = Path.Combine(nativesDir, name);
            using (var src = entry.Open())
            using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                src.CopyTo(dst);
        }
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

        // 实例指定 / 用户指定的 java 也优先：先把已知路径探一遍，
        // 别一上来就全盘扫描（那会多花十几秒，进度条只能干等）。
        if (!string.IsNullOrWhiteSpace(instance.JavaPath) && File.Exists(instance.JavaPath))
        {
            var probe = await _app.Java.ProbeAsync(instance.JavaPath!, ct);
            if (probe is not null) return probe;
        }
        if (!_app.Settings.AutoJava && !string.IsNullOrWhiteSpace(_app.Settings.CustomJavaPath) && File.Exists(_app.Settings.CustomJavaPath))
        {
            var probe = await _app.Java.ProbeAsync(_app.Settings.CustomJavaPath!, ct);
            if (probe is not null) return probe;
            Log.Warn("Launch", "指定的 Java 不可用，改为扫描本机运行时：" + _app.Settings.CustomJavaPath);
        }

        var list = await _app.Java.DiscoverAsync(ct: ct);
        return JavaService.Select(list, resolved.JavaMajorVersion);
    }

    // ---------------------------------------------------------------- 参数

    public async Task<List<string>> BuildArgumentsAsync(McInstance instance, ResolvedVersion resolved, string gameDir,
        JavaRuntime java, LaunchOptions options, string playerName, string uuid, string accessToken, string userType,
        int memoryMb, CancellationToken ct, Action<int, int>? onClasspathProgress = null)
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
        var libsTotal = resolved.Libraries.Count;
        for (var li = 0; li < libsTotal; li++)
        {
            ct.ThrowIfCancellationRequested();
            var lib = resolved.Libraries[li];
            onClasspathProgress?.Invoke(li, libsTotal);
            var path = TryLibraryPath(gameDir, lib, out var native);
            if (path is null) continue;
            if (native && path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(path)) continue;
            classpath.Add(path);
        }
        onClasspathProgress?.Invoke(libsTotal, libsTotal);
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
            else
            {
                // 首次启动没有 remap 缓存，Fabric 会自己 remap。某些受限环境里
                // Files.isWritable 对新创建的临时 jar 误报只读，ZipFileSystem 直接抛
                // 「client-intermediary.jar.tmp can't be written」/ ReadOnlyFileSystemException，
                // 启动就停在这里。这里挂一个随启动器发布的小代理，只修正只读误判，不动游戏内容。
                var remapAgent = Path.Combine(AppContext.BaseDirectory, "Assets", "java", "fabric-remap-agent.jar");
                if (File.Exists(remapAgent))
                {
                    jvmArgs.Add("-javaagent:" + remapAgent);
                    Log.Info("Launch", "Fabric 首次 remap：已挂载可写性兼容代理 " + remapAgent);
                }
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

    internal static List<string> ExpandArguments(List<JsonArgument> args, Dictionary<string, string> tokens)    {
        // 优先 Rust 原生核心：规则求值（os / arch / features）+ 占位符展开（含 ${key:-默认值}）都在 breeze_core 里做；
        // 原生不可用 / 返回 null（QC_NO_RUST_CORE=1、DLL 缺失）时回退下面的 C# 实现，两边逐字一致。
        if (args.Count == 0) return new List<string>();
        var viaNative = BreezeCore.TryExpandArguments(
            JsonSerializer.Serialize(args, Json.Compact),
            JsonSerializer.Serialize(tokens, Json.Compact),
            GameService.PlatformName,
            GameService.PlatformArch);
        if (viaNative is not null) return viaNative;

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

    /// <summary>
    /// 兼容旧调用（安装器 / 实例页「校验文件」）：等价于「库文件 + 资源」两段全量补全。
    /// 启动流程不再走这里，而是分别走带进度回报的 VerifyLibrariesAsync / VerifyAssetsAsync。
    /// </summary>
    public async Task EnsureGameFilesAsync(McInstance instance, ResolvedVersion resolved, string gameDir, CancellationToken ct)
    {
        var warnings = new List<string>();
        var libs = await VerifyLibrariesAsync(instance, resolved, gameDir, true, warnings, null, ct);
        if (libs.Failed > 0)
            throw new IOException($"{libs.Failed} 个游戏库文件下载失败");
        var assets = await VerifyAssetsAsync(instance, resolved, gameDir, true, warnings, null, ct);
        if (assets.Failed > 0)
            throw new IOException($"{assets.Failed} 个游戏资源文件下载失败，可在「设置 → 下载」换一个下载源后重新启动补齐");
    }

    /// <summary>
    /// 校验 classpath 上的客户端 jar 与 libraries（逐文件计数），缺失时可自动补齐。
    /// 返回（缺失数，补齐失败数）。reporter 为空时（安装器调用）只做工作不报进度。
    /// </summary>
    private async Task<(int Missing, int Failed)> VerifyLibrariesAsync(
        McInstance instance, ResolvedVersion resolved, string gameDir, bool repair,
        List<string> warnings, LaunchStageReporter? reporter, CancellationToken ct)
    {
        var jarVersion = resolved.JarVersion ?? resolved.Id;
        var clientJarPath = Path.Combine(gameDir, "versions", jarVersion, jarVersion + ".jar");

        var entries = new List<(string Path, DownloadItem? Item)>(resolved.Libraries.Count + 1);
        DownloadItem? clientItem = null;
        if (resolved.ClientDownloads is not null &&
            resolved.ClientDownloads.TryGetValue("client", out var client) &&
            !string.IsNullOrEmpty(client.Url))
        {
            clientItem = new DownloadItem
            {
                Url = client.Url!,
                Dest = clientJarPath,
                DisplayName = jarVersion + ".jar",
                Sha1 = client.Sha1,
                ExpectedSize = client.Size,
            };
        }
        entries.Add((clientJarPath, clientItem));

        foreach (var lib in resolved.Libraries)
        {
            var path = TryLibraryPath(gameDir, lib, out var isNative);
            if (path is null) continue;
            // 和 classpath 拼装同一条规则：native 分类器的 jar 不进 -cp
            if (isNative && path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

            var url = lib.Downloads?.Artifact?.Url;
            var sha = lib.Downloads?.Artifact?.Sha1;
            var size = lib.Downloads?.Artifact?.Size ?? 0;
            if (lib.Natives is not null && lib.Natives.TryGetValue(GameService.PlatformName, out var key) &&
                lib.Downloads?.Classifiers is not null && lib.Downloads.Classifiers.TryGetValue(key, out var cls))
            {
                url = cls.Url;
                sha = cls.Sha1;
                size = cls.Size;
            }
            DownloadItem? item = string.IsNullOrEmpty(url) ? null : new DownloadItem
            {
                Url = url!,
                Dest = path,
                DisplayName = "libraries/" + Path.GetFileName(path),
                Sha1 = sha,
                ExpectedSize = size,
            };
            entries.Add((path, item));
        }

        // 逐文件检查：Done/Total 都是真实文件数，明细里带上当前文件，用户能看出到底在查什么
        var total = entries.Count;
        var missing = new List<DownloadItem>();
        var missingCount = 0;
        var sw = Stopwatch.StartNew();
        reporter?.Report(0, total, ProgressText.Line("校验库文件", 0, total), force: true);
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (path, item) = entries[i];
            if (!File.Exists(path))
            {
                missingCount++;
                if (item is not null) missing.Add(item);
            }
            if (i == total - 1 || i % 50 == 0 || sw.ElapsedMilliseconds >= 180)
            {
                sw.Restart();
                reporter?.Report(i + 1, total,
                    ProgressText.Line("校验库文件", i + 1, total, Path.GetFileName(path) + $"（缺 {missingCount:N0} 个）"));
            }
        }
        Log.Info("LaunchStage", $"libraries 检查完成：共 {total} 个，缺 {missingCount} 个（可下载补齐 {missing.Count} 个）");

        var failed = 0;
        if (missing.Count > 0 && repair)
        {
            var task = _app.Download.CreateTask($"补全库文件：{instance.Name}", instance.LoaderText);
            task.Items.AddRange(missing);
            DedupeByDest(task);
            Log.Info("Launch", $"需要补全 {task.Items.Count} 个库文件");
            using var link = ct.Register(() => { try { task.Cts.Cancel(); } catch { } });
            // 校验只占本阶段前一半，补齐占后一半：这样补齐期间进度条仍然在动，不会卡在同一个数字上
            reporter?.NextStep(2, $"开始补齐 {task.Items.Count:N0} 个库文件…");
            task.ProgressChangedInternal += t => reporter?.Report(t.CompletedCount, t.Items.Count,
                ProgressText.Line("补齐库文件", t.CompletedCount, t.Items.Count, t.Current));
            await _app.Downloads.RunAsync(_app.Download, task);
            ct.ThrowIfCancellationRequested();
            failed = task.Items.Count(it => it.State is DownloadState.Failed or DownloadState.Cancelled);
            if (failed > 0)
            {
                warnings.Add($"{failed} 个库文件未能补齐");
                Log.Warn("Launch", $"{failed} 个库文件补全失败");
            }
        }
        else if (missingCount > 0)
        {
            warnings.Add($"缺少 {missingCount} 个库文件（设置里已关闭自动校验，未自动补齐）");
        }

        reporter?.Report(total, total, missingCount == 0
            ? $"库文件完整：{total:N0} 个全部就绪"
            : $"库文件校验完成：共 {total:N0} 个，缺 {missingCount:N0} 个，已补 {missing.Count - failed:N0} 个", force: true);
        return (missingCount, failed);
    }

    /// <summary>
    /// 校验资源索引与 assets 对象（按 hash 去重后逐文件计数），缺失时分批补齐。
    /// 返回（对象总数，缺失数，补齐失败数）。
    /// </summary>
    private async Task<(int Total, int Missing, int Failed)> VerifyAssetsAsync(
        McInstance instance, ResolvedVersion resolved, string gameDir, bool repair,
        List<string> warnings, LaunchStageReporter? reporter, CancellationToken ct)
    {
        var indexId = resolved.AssetIndex?.Id;
        if (string.IsNullOrEmpty(indexId))
        {
            reporter?.Report(1, 1, "该版本没有资源索引，跳过 assets 校验", force: true);
            return (0, 0, 0);
        }

        var indexFile = Path.Combine(gameDir, "assets", "indexes", indexId + ".json");

        // 索引本身缺失时先补索引，否则后面既没法计数也没法判断缺什么
        if (!File.Exists(indexFile) && repair && resolved.AssetIndex?.Url is { Length: > 0 } indexUrl)
        {
            reporter?.Report(0, 1, $"正在下载资源索引 {indexId}.json…", force: true);
            var task = _app.Download.CreateTask($"资源索引 {indexId}");
            task.Items.Add(new DownloadItem
            {
                Url = indexUrl,
                Dest = indexFile,
                DisplayName = indexId + ".json",
                Sha1 = resolved.AssetIndex.Sha1,
            });
            using var link = ct.Register(() => { try { task.Cts.Cancel(); } catch { } });
            await _app.Downloads.RunAsync(_app.Download, task);
            ct.ThrowIfCancellationRequested();
        }

        AssetIndexFile? index = null;
        if (File.Exists(indexFile))
        {
            try
            {
                // 流必须自己关：DeserializeAsync 不会释放传入的 stream，每次启动漏一个句柄
                await using var fs = File.OpenRead(indexFile);
                index = await JsonSerializer.DeserializeAsync<AssetIndexFile>(fs, Json.Options, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Warn("Launch", "资源索引读取失败：" + ex.Message); }
        }
        if (index?.Objects is null)
        {
            warnings.Add($"资源索引 {indexId}.json 缺失或无法读取");
            reporter?.Report(1, 1, $"资源索引 {indexId} 缺失或无法读取", force: true);
            return (0, 1, 0);
        }

        var objectsDir = Path.Combine(gameDir, "assets", "objects");
        // 资源索引里多个名字经常指向同一个 hash（音效、字体别名等），
        // 按 hash 去重，否则同一个对象文件会被多个线程同时写 .qcpart 而失败。
        // 去重时保留第一个「资源名」（minecraft/textures/block/stone.png），明细里直接显示它，
        // 用户才知道启动器在翻哪一类文件。
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects = new List<(string Name, AssetIndexFile.AssetObject Obj)>(index.Objects.Count);
        foreach (var (name, obj) in index.Objects)
        {
            if (obj.Hash.Length < 2) continue;
            if (seenHashes.Add(obj.Hash)) objects.Add((name, obj));
        }

        var total = objects.Count;
        var missing = new List<AssetIndexFile.AssetObject>();
        var sw = Stopwatch.StartNew();
        reporter?.Report(0, total,
            ProgressText.Line("校验资源", 0, total) + $"（索引项 {index.Objects.Count:N0} 个）", force: true);
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (name, obj) = objects[i];
            var dest = Path.Combine(objectsDir, obj.Hash[..2], obj.Hash);
            if (!File.Exists(dest)) missing.Add(obj);
            if (i == total - 1 || i % 200 == 0 || sw.ElapsedMilliseconds >= 180)
            {
                sw.Restart();
                reporter?.Report(i + 1, total,
                    ProgressText.Line("校验资源", i + 1, total, $"{name}（缺 {missing.Count:N0} 个）"));
            }
        }
        Log.Info("LaunchStage", $"assets 检查完成：去重后 {total} 个对象，缺 {missing.Count} 个");

        var failed = 0;
        if (missing.Count > 0 && repair)
        {
            const int chunk = 500;
            var chunks = (missing.Count + chunk - 1) / chunk;
            Log.Info("Launch", $"还缺 {missing.Count} 个游戏资源文件，分 {chunks} 批补齐");
            // 校验只占本阶段前一半，补齐占后一半，补齐期间进度条继续走
            reporter?.NextStep(2, $"开始补齐 {missing.Count:N0} 个资源对象…");
            for (var start = 0; start < missing.Count; start += chunk)
            {
                ct.ThrowIfCancellationRequested();
                var task = _app.Download.CreateTask($"下载游戏资源（{start / chunk + 1}/{chunks}）");
                foreach (var obj in missing.Skip(start).Take(chunk))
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
                using var link = ct.Register(() => { try { task.Cts.Cancel(); } catch { } });
                var baseDone = start;
                task.ProgressChangedInternal += t => reporter?.Report(baseDone + t.CompletedCount, missing.Count,
                    ProgressText.Line("补齐资源", baseDone + t.CompletedCount, missing.Count, t.Current));
                await _app.Downloads.RunAsync(_app.Download, task);
                var bad = task.Items.Count(it => it.State is DownloadState.Failed or DownloadState.Cancelled);
                if (bad > 0)
                {
                    failed += bad;
                    Log.Warn("Launch", $"本批资源有 {bad} 个没下成（总共 {failed}）");
                }
            }
            ct.ThrowIfCancellationRequested();
            if (failed > 0) warnings.Add($"{failed} 个资源文件未能补齐");
        }
        else if (missing.Count > 0)
        {
            warnings.Add($"缺少 {missing.Count} 个资源文件（设置里已关闭自动校验，未自动补齐）");
        }

        // legacy 资源虚拟目录（老版本才需要，仍然按需生成）
        if (repair && indexId is "legacy" or "pre-1.6" or "pre_1.6")
        {
            var virtualDir = Path.Combine(gameDir, "assets", "virtual", indexId);
            if (!Directory.Exists(virtualDir))
                await MaterializeLegacyAssetsAsync(indexFile, gameDir, virtualDir, ct);
        }

        reporter?.Report(total, total, missing.Count == 0
            ? $"资源完整：{total:N0} 个对象全部就绪"
            : $"资源校验完成：共 {total:N0} 个，缺 {missing.Count:N0} 个，已补 {missing.Count - failed:N0} 个", force: true);
        return (total, missing.Count, failed);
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

    /// <summary>
    /// 干跑：把版本解析、文件校验、参数拼装完整走一遍，但不 spawn java。
    /// 只给自检 / 排查用（--launch-probe），正常启动必须为 false。
    /// 干跑不下载缺失文件、不装 Java、不写 natives，进度上报的是真实检查结果。
    /// </summary>
    public bool DryRun { get; init; }
}