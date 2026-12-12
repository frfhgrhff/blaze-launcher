using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 一次启动失败的诊断结论：给用户看的标题、建议，以及是否为权限问题。
/// <see cref="ExitCode"/> / <see cref="SecondsSinceLaunch"/> 由启动器在进程退出时补上，
/// 崩溃分析窗口据此还原「退出码 + 存活时长」，不需要额外改事件签名。
/// </summary>
public sealed record LaunchDiagnosis(
    string Title,
    string Summary,
    IReadOnlyList<string> Advice,
    string? CrashReport,
    bool Permission,
    int ExitCode = 0,
    double? SecondsSinceLaunch = null);

/// <summary>
/// 启动前的环境自检与启动后失败诊断。
///
/// 背景：Minecraft 的加载器（Fabric / Quilt / Forge）第一次启动要在游戏目录里
/// 建 <c>.fabric/remappedJars</c> 之类的目录，并把改造后的 jar 写回去；Java 自身还要用
/// 系统临时目录做 ImageIO 缓存。只要进程对这两个位置没有写权限，用户看到的就只有
/// 一大段 <c>AccessDeniedException</c> 堆栈。这里把这些情况提前拦住并翻译成人话。
/// </summary>
public static class LaunchDiagnostics
{
    /// <summary>游戏与常见模组加载器都会用到的子目录。</summary>
    private static readonly string[] GameSubDirectories =
    {
        "mods", "config", "logs", "crash-reports", "saves",
        "resourcepacks", "shaderpacks", "datapacks", "screenshots",
    };

    /// <summary>加载器运行期自己创建、但最容易被安全软件拦下的目录。</summary>
    private static readonly string[] LoaderDirectories =
    {
        Path.Combine(".fabric", "remappedJars"),
        Path.Combine(".quilt", "remappedJars"),
        "versions",
    };

    // --------------------------------------------------------------- 目录准备

    /// <summary>
    /// 预先建好游戏目录骨架。返回 null 表示一切就绪，否则返回给用户看的失败原因。
    /// 提前建好 <c>.fabric/remappedJars</c> 可以让 Fabric 跳过“首次启动创建目录”这一步，
    /// 绕过一部分安全软件对 java.exe 建目录的拦截。
    /// </summary>
    public static string? Prepare(string gameDir, string instanceDir)
    {
        var failures = new List<string>();

        foreach (var dir in new[] { gameDir, instanceDir })
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex)
            {
                failures.Add($"{dir}（{Short(ex)}）");
                Log.Warn("Launch", $"创建目录失败 {dir}：{ex.Message}");
            }
        }

        foreach (var sub in GameSubDirectories.Concat(LoaderDirectories))
        {
            try { Directory.CreateDirectory(Path.Combine(gameDir, sub)); }
            catch (Exception ex) { Log.Debug("Launch", $"预建目录跳过 {sub}：{ex.Message}"); }
        }

        // 真正的判据是有没有写权限，而不是目录在不在。
        //
        // 重要：这里不只要测「目录能不能建新文件」，还要确认「目录里已有的配置文件能不能被改写」。
        // 模组启动时用 FileWriter 打开 config/*.json，若这些文件属于 Administrators 组，
        // 启动器自己能建文件、但游戏子进程写不进去 —— 表现为一堆 Permission denied 堆栈。
        foreach (var dir in new[] { gameDir, instanceDir }.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct())
        {
            var err = ProbeWritable(dir);
            if (err is null)
            {
                // 目录能写，再抽查子目录里已有的文件（尤其 config）
                err = ProbeExistingFilesWritable(dir);
            }
            if (err is not null)
            {
                // 先自动修一轮：接管所有权 + 显式授权 + 清只读。
                // 这是最常见也最容易被忽略的成因，别让用户自己去点「修复目录权限」。
                Log.Warn("Launch", $"检测到写入受限（{dir}：{err}），尝试自动修复权限…");
                try
                {
                    if (FsGuard.TryGrant(dir))
                    {
                        var again = ProbeWritable(dir) ?? ProbeExistingFilesWritable(dir);
                        if (again is null)
                        {
                            Log.Info("Launch", $"{dir} 权限已自动修复");
                            continue;   // 修好了，不算失败
                        }
                        err = again;    // 仍失败：把最新的原因写进提示，而不是修复前的
                    }
                }
                catch (Exception ex) { Log.Warn("Launch", "自动修复权限失败：" + ex.Message); }

                failures.Add($"{dir}（{err}）");
            }
        }

        if (failures.Count == 0) return null;

        var text = string.Join("；", failures);
        Log.Error("Launch", $"游戏目录不可写：{text}");
        return $"启动器无法写入下列目录：{text}\n\n" +
               "这通常不是启动器本身的问题，而是运行环境限制了对该目录的写入：\n" +
               "· 请直接在资源管理器里双击 BreezeLauncher.exe，不要在沙箱 / 预览窗口 / 受限终端中启动；\n" +
               "· 把游戏目录和启动器加入安全软件白名单（火绒、金山毒霸、360 的「文件保护 / 勒索防护」最常见）；\n" +
               "· Windows 安全中心 → 勒索软件防护 → 受控文件夹访问，允许 java.exe 写入；\n" +
               "· 检查目录是否被设为只读或被网盘同步软件占用；必要时以管理员身份运行启动器。";
    }

    /// <summary>试写一个临时文件，验证目录可写。返回 null 表示可写。</summary>
    public static string? ProbeWritable(string dir)
    {
        // 不用 DeleteOnClose：网盘同步 / 杀软实时扫描会短暂锁住句柄，导致「关闭时删除」
        // 失败被误判成没权限。改成普通写入 + 尽力删除：写成功就是可写，删除失败不算数。
        // 失败后再试一次（150ms 间隔），躲开瞬时占用。
        Directory.CreateDirectory(dir);
        string? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var probe = Path.Combine(dir, ".breeze-write-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            try
            {
                File.WriteAllBytes(probe, new byte[] { 0x51 });
            }
            catch (Exception ex)
            {
                last = Short(ex);
                if (attempt == 0) System.Threading.Thread.Sleep(150);
                continue;
            }
            try { File.Delete(probe); } catch { }
            return null;
        }
        return last;
    }

    /// <summary>
    /// 检查游戏目录里「已有的关键文件」能不能被改写。
    ///
    /// 为什么单独做：模组（ThreadTweak、FerriteCore、ImmediatelyFast…）在启动时会用
    /// FileWriter 打开 config/*.json。如果这些文件是别的启动器以管理员身份创建的，
    /// 所有者是 BUILTIN\Administrators，普通权限进程打开就会被拒，报成
    /// "FileNotFoundException: xxx.json (拒绝访问)"。只测「目录能否创建新文件」发现不了。
    ///
    /// 遍历目录顶层与 config 子树里的**全部**已有文件，逐个用 Open(Write, ReadWrite) 试探，
    /// 不实际写入内容。返回第一个不可写的文件名（并附上总数），供自动修复和崩溃窗口定位。
    /// </summary>
    public static string? ProbeExistingFilesWritable(string gameDir)
    {
        try
        {
            var bad = FsGuard.FindUnwritableFiles(gameDir);
            if (bad.Count == 0) return null;

            var names = string.Join("、", bad.Take(3).Select(Path.GetFileName));
            var more = bad.Count > 3 ? $" 等 {bad.Count} 个文件" : "";
            return $"已有配置文件不可写：{names}{more}";
        }
        catch (UnauthorizedAccessException ex)
        {
            return "无法遍历目录（" + ex.Message + "）";
        }
        catch (Exception ex)
        {
            Log.Debug("Launch", "抽查已有文件跳过：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 给 JVM 挑临时目录。
    ///
    /// 之前只在「系统临时目录写不进」时才回退，但实测暴露了一个更隐蔽的情况：
    /// 启动器进程自己能写 %TEMP%，它拉起的 java 子进程却写不进去（安全软件按进程名拦截，
    /// 或者 UAC / 作业对象造成的令牌差异）。这时启动器判断「系统临时目录可用」→ 不传 tmpdir
    /// → 游戏运行时 ImageIO / LWJGL 全崩，用户只看到一堆无关堆栈。
    ///
    /// 现在反过来：优先给 JVM 一个**和启动器同源、确定可写**的目录（启动器数据目录），
    /// 只有当那里也写不进去时，才依次退到实例目录 tmp、系统临时目录。
    /// </summary>
    public static string? ResolveTempDir(string instanceDir)
    {
        var candidates = new[]
        {
            Path.Combine(Paths.DataDir, "tmp"),
            Path.Combine(instanceDir, "tmp"),
            Path.GetTempPath(),
        };

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateDirectory(dir);
                if (ProbeWritable(dir) is null)
                {
                    if (!string.Equals(dir, Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                        Log.Info("Launch", "JVM 临时目录改用：" + dir);
                    return dir;
                }
            }
            catch { }
        }
        return null;
    }

    // --------------------------------------------------------------- 失败诊断

    /// <summary>根据游戏输出与退出码给出可执行的结论。</summary>
    public static LaunchDiagnosis Analyze(IReadOnlyList<string> output, int exitCode)
    {
        // 把退出码带在结论里：崩溃窗口需要它来读 crash-report / 判定「没起来」，
        // 而 MainWindow 只会把 LaunchDiagnosis 传进来，事件签名不必改。
        var diagnosis = AnalyzeCore(output, exitCode);
        return diagnosis with { ExitCode = exitCode };
    }

    private static LaunchDiagnosis AnalyzeCore(IReadOnlyList<string> output, int exitCode)
    {
        var text = string.Join('\n', output);
        var log = output.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        bool Has(params string[] keys) =>
            keys.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

        // 注意：Windows 上用 FileWriter 打开被拒时，Java 报的常是
        // "FileNotFoundException: xxx (拒绝访问)" 而不是 AccessDeniedException。
        // 两种形态都要认，否则用户只看到一堆堆栈。
        if (Has("AccessDeniedException", "Access to the path", "Permission denied",
                "UnauthorizedAccessException", "FileNotFoundException", "(拒绝访问"))
            return new LaunchDiagnosis(
                "游戏进程无法写入文件",
                "Java 在创建或写入文件时被系统拒绝，加载器无法继续（常见于 config/*.json 或 Fabric 的 .fabric 目录）。",
                new[]
                {
                    "启动器已尝试自动修复权限（接管所有权并重新授权）。如果仍失败，请右键 BreezeLauncher.exe → 以管理员身份运行一次。",
                    "把游戏目录与 java.exe 加入安全软件白名单。火绒的「文件保护」、金山毒霸的「文档保护」、360 的「防护中心」都容易拦这一步。",
                    "Windows 安全中心 → 病毒和威胁防护 → 勒索软件防护 → 受控文件夹访问 → 添加允许的应用，把 java.exe 加进去。",
                    "到「设置 → 启动 → 游戏目录」点「修复目录权限」，或确认目录没有被设为只读、被 OneDrive / 网盘同步锁住。",
                    "直接在资源管理器里双击 BreezeLauncher.exe 运行；不要从沙箱、预览窗口或受限终端启动，子进程会继承同样的写入限制。",
                },
                FindCrashReport(log),
                true);

        if (Has("UnsupportedClassVersionError", "class file version"))
            return new LaunchDiagnosis(
                "Java 版本太低",
                "游戏要求更高的 Java 版本，当前选中的运行时无法加载游戏类文件。",
                new[]
                {
                    "到「设置 → Java」把自动选择关掉，手动指定与版本匹配的 Java（1.17~1.20.1 用 Java 17，1.20.2 及以上用 Java 21 或更高）。",
                    "点「重新检测」确认启动器能发现新装的 Java。",
                },
                FindCrashReport(log), false);

        if (Has("Invalid maximum heap size", "Improperly specified VM option", "Could not reserve enough space"))
            return new LaunchDiagnosis(
                "内存参数不被接受",
                "JVM 拒绝了你设置的最大内存，通常是数值超出物理内存或带了实验性参数。",
                new[]
                {
                    "到「设置 → 启动」把最大内存调到物理内存的一半左右（例如 16G 内存填 8192）。",
                    "如果改过自定义 JVM 参数，把它清空恢复默认：默认参数里已经包含 -XX:+UnlockExperimentalVMOptions。",
                    "32 位 Java 最大只能用约 1.5G 内存，遇到这种限制请换 64 位运行时。",
                },
                FindCrashReport(log), false);

        if (Has("OutOfMemoryError", "java.lang.OutOfMemoryError"))
            return new LaunchDiagnosis(
                "内存不足",
                "游戏在运行中耗尽了分配到的内存。",
                new[]
                {
                    "调高「设置 → 启动」里的最大内存，同时确认没有把最小内存设得过大。",
                    "如果装了大量模组，可以换用更省的整合包版本，或移除重复功能的重型模组。",
                },
                FindCrashReport(log), false);

        if (Has("Could not find or load main class", "NoClassDefFoundError", "ClassNotFoundException", "Unable to access jarfile"))
            return new LaunchDiagnosis(
                "游戏文件不完整",
                "启动器找不到主类或某个依赖 jar，通常是版本文件缺失或被杀软删除。",
                new[]
                {
                    "到实例详情页运行「校验文件」，让启动器补齐缺失的库与资源。",
                    "若某个 jar 反复被删，检查安全软件的隔离区并加入白名单。",
                },
                FindCrashReport(log), false);

        if (Has("Missing or unsupported mandatory dependencies", "Incompatible mod set", "Incompatible mods found"))
            return new LaunchDiagnosis(
                "模组与当前版本不匹配",
                "模组之间或模组与游戏版本存在依赖冲突，加载器拒绝启动。",
                new[]
                {
                    "按提示里的模组名到「实例 → 模组」逐个禁用排查。",
                    "确认模组支持当前游戏版本与加载器版本；跨大版本升级后尤其常见。",
                },
                FindCrashReport(log), false);

        if (Has("UnknownHostException", "SocketTimeoutException", "Failed to download", "Connection refused", "SSLException"))
            return new LaunchDiagnosis(
                "启动过程中网络请求失败",
                "补齐游戏文件或验证登录时连不上服务器。",
                new[]
                {
                    "到「设置 → 下载」换一个下载源，然后重新启动。",
                    "检查代理 / VPN 是否拦截了 Mojang 与 Fabric 的域名。",
                },
                FindCrashReport(log), false);

        if (FindCrashReport(log) is not null)
            return new LaunchDiagnosis(
                "游戏崩溃了",
                "游戏进程异常退出，已生成崩溃报告。",
                new[]
                {
                    "先看崩溃报告里的 “Description” 与 “Caused by”，通常能直接定位到某个模组。",
                    "移除最近新增的模组或资源包后重试。",
                    "把报告与日志一起发给模组作者求助时，这两份文件就够了。",
                },
                FindCrashReport(log), false);

        return new LaunchDiagnosis(
            exitCode == 0 ? "游戏已退出" : "游戏异常退出",
            exitCode == 0
                ? "进程正常结束，没有留下错误信息。"
                : $"进程在启动后很快退出（退出码 {exitCode}），没有匹配到已知的错误特征。",
            new[]
            {
                "展开下面的输出，查看第一条 Exception 或 ERROR 行。",
                "查看日志目录里最新的日志文件，里面保留了完整输出。",
                "如果是刚改过 Java、内存或模组，先恢复上一次能用的配置再试。",
            },
            FindCrashReport(log), false);
    }

    /// <summary>从输出里找崩溃报告路径（游戏会打印 “Crash report saved to …”）。</summary>
    public static string? FindCrashReport(IReadOnlyList<string> lines)
    {
        var rx = new Regex(@"([A-Za-z]:\\[^\r\n]*?crash-[^\r\n]*?\.txt)", RegexOptions.IgnoreCase);
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var m = rx.Match(lines[i]);
            if (!m.Success) continue;
            var path = m.Groups[1].Value.Trim().TrimEnd('.', '"', ')');
            if (File.Exists(path)) return path;
        }
        return null;
    }

    // 带上 HResult：0x80070005 是真没权限，0x80070020 只是别的进程正占着这个文件。
    // 两者以前都显示成「拒绝访问」，排障时完全分不清，误判会把可写目录当成只读。
    private static string Short(Exception ex) => ex switch
    {
        UnauthorizedAccessException u => $"拒绝访问(0x{u.HResult:X8})",
        DirectoryNotFoundException => "目录不存在",
        IOException io => $"{io.Message}(0x{io.HResult:X8})",
        _ => ex.GetType().Name,
    };
}
