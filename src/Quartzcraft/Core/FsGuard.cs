using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace Quartzcraft.Core;

/// <summary>
/// 目录写入的兜底与自愈。
///
/// 起因：用户的机器上装了火绒 HIPS 与金山毒霸，陌生程序写 <c>%APPDATA%\.minecraft</c>
/// 会被直接拒绝，日志里表现为 "Access to the path ... is denied"。单纯 try/catch 只能
/// 把异常吞掉，用户仍然装不上。这里的策略是：
///   1) 先试写；不行就用 icacls 把当前用户加进 ACL 再试；
///   2) 还不行就换到「便携目录 / 用户目录」下的同名位置；
///   3) 全都失败时，返回一句人能看懂的话，而不是异常堆栈。
/// </summary>
public static class FsGuard
{
    private static readonly bool IsWindows = OperatingSystem.IsWindows();

    /// <summary>确保目录存在且可写，返回 null 表示成功，否则是失败原因。</summary>
    public static string? EnsureWritable(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "路径为空";
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".qc_probe_" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return null;
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        catch (Exception ex) { return OneLine(ex); }

        // 第二步：尝试给当前用户补权限
        if (IsWindows && TryGrant(dir)) return null;

        return $"目录不可写：{dir}";
    }

    /// <summary>建目录，失败时先尝试修权限，再失败就抛一句人话。</summary>
    public static void EnsureOrThrow(string dir)
    {
        if (EnsureWritable(dir) is { } err)
            throw new IOException(err + "。把它加进安全软件信任列表，或换到 D 盘这类普通目录后重试。");
    }

    /// <summary>
    /// 修目录权限：接管所有权 + 给当前用户/Users 完全控制 + 清只读属性。仅 Windows。
    ///
    /// 实际踩过的坑（按出现频率）：
    ///   1) **目录能建新文件，但里面已有的配置文件写不了**：之前只测 Paths.CanWrite(dir)，
    ///      它只写一个随机新文件就返回 true。而别的启动器以管理员身份创建的 config/*.json
    ///      所有者是 BUILTIN\Administrators，普通权限进程用 FileWriter 打开会被拒——
    ///      表现就是模组报 "FileNotFoundException: xxx.json (拒绝访问)"。必须 takeown 改所有者。
    ///   2) 目录被设为只读：icacls 授权后仍写不进去，要一并清属性；
    ///   3) 个别文件被独占，icacls /T 整批失败：加 /C 继续处理；
    ///   4) 启动器没提权：takeown 可能失败，退回只处理当前目录。
    /// 返回 true 表示「目录 + 已有文件」都验证可写。
    /// </summary>
    public static bool TryGrant(string dir)
    {
        if (!IsWindows || string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            Directory.CreateDirectory(dir);
            // 注意：这里不做「已经可写就跳过」的短路。
            // 曾经有这个判断，但它只测顶层文件，遇到 config/*.json 只读时会误判为正常，
            // 直接 return true，把下面真正的修复流程全跳过了。
            // 修复动作（接管所有权 / 授权 / 清只读）都幂等且便宜，每次都跑一遍更可靠。

            var user = GetWindowsUser();
            if (user is not null)
            {
                // 先接管所有权：文件属于 Administrators 组时，普通令牌写入会被拒。
                TryRun("takeown", $"/f \"{dir}\" /r /d y");
                TryRun("icacls", $"\"{dir}\" /grant \"{user}:(OI)(CI)F\" /T /C /Q");
                // Users 组也显式给一份，覆盖「启动器提权、游戏子进程普通令牌」的情况
                TryRun("icacls", $"\"{dir}\" /grant \"*S-1-5-32-545:(OI)(CI)F\" /T /C /Q");
            }

            // 清只读属性必须用 .NET 逐文件处理：attrib 的 /S /D 通配符在带引号路径下
            // 经常不生效，而且单个文件失败会让整条命令抛异常被 catch 吞掉。
            ClearReadOnly(dir);

            // 整批授权未必能覆盖所有文件（个别文件可能带显式 DENY，或所有权特殊）。
            // 这里把仍然写不进去的文件逐个接管 + 重置 ACL 再试一次：
            // 模组是「哪个 config 写不进去就崩哪个」，漏一个就会在游戏里报
            // FileNotFoundException: xxx.json (拒绝访问)。
            foreach (var file in FindUnwritableFiles(dir, 60))
                TryFixFileCore(file);

            return DirectoryWritableAndFilesWritable(dir);
        }
        catch { return false; }
    }

    /// <summary>
    /// 找出目录里「已有文件但当前进程打不开写」的文件。
    ///
    /// 扫描范围：目录顶层所有文件 + config 子目录（递归）。这两处是模组启动时
    /// 真正会 FileWriter 打开的位置；漏掉一个，游戏就会在加载阶段崩给用户看。
    /// 返回空列表表示没有发现写权限问题（被别的进程正常占用的文件不算）。
    /// </summary>
    public static IReadOnlyList<string> FindUnwritableFiles(string dir, int limit = 600)
    {
        var bad = new List<string>();
        if (!IsWindows || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return bad;

        var files = new List<string>();
        try { files.AddRange(Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)); }
        catch { }
        try
        {
            var config = Path.Combine(dir, "config");
            if (Directory.Exists(config))
                files.AddRange(Directory.EnumerateFiles(config, "*", SearchOption.AllDirectories));
        }
        catch { }

        foreach (var file in files)
        {
            if (bad.Count >= Math.Max(1, limit)) break;
            if (FileWritable(file)) continue;
            bad.Add(file);
        }
        return bad;
    }

    /// <summary>单独修一个文件的写权限（清只读 → 接管所有权 → 重置 ACL → 显式授权）。</summary>
    public static bool TryFixFile(string file)
    {
        if (!IsWindows || string.IsNullOrWhiteSpace(file)) return false;
        TryFixFileCore(file);
        return File.Exists(file) ? FileWritable(file) : true;
    }

    private static void TryFixFileCore(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                var attr = File.GetAttributes(file);
                if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
            }

            // /reset 会丢掉文件上的显式 ACE（包括 DENY）并恢复继承，比单纯 /grant 更彻底。
            var user = GetWindowsUser();
            TryRun("takeown", $"/f \"{file}\"");
            TryRun("icacls", $"\"{file}\" /reset");
            if (user is not null)
                TryRun("icacls", $"\"{file}\" /grant \"{user}:F\"");
            TryRun("icacls", $"\"{file}\" /grant \"*S-1-5-32-545:F\"");
        }
        catch (Exception ex) { Log.Debug("FsGuard", $"修文件权限失败 {file}：{ex.Message}"); }
    }

    /// <summary>试打开写（不写内容）。返回 true 表示可写；被其他进程占用不算权限问题。</summary>
    private static bool FileWritable(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return true; }
        catch { return true; }
    }

    /// <summary>跑一条外部命令，失败只记日志不抛（没提权 / 文件被占用都属正常）。</summary>
    private static void TryRun(string exe, string args)
    {
        try { Run(exe, args); }
        catch (Exception ex) { Log.Debug("FsGuard", $"{exe} 未生效：{ex.Message}"); }
    }

    /// <summary>
    /// 目录能写，且目录里已有的普通文件也能写（至少抽查几个）。
    /// 只看目录会漏掉「文件所有者是 Administrators」这类真实故障。
    /// </summary>
    private static bool DirectoryWritableAndFilesWritable(string dir)
    {
        if (!Paths.CanWrite(dir)) return false;
        // 检查目录树里**已有的文件**，尤其是 config/ 子目录里的模组配置。
        // 只查顶层会漏掉真正的故障点：模组写的都是 config/*.json，
        // 顶层恰好没文件时就会误判「一切正常」，短路掉后面的自愈流程。
        // 这里改成全量扫描（顶层 + config 递归），避免只抽查前 3 个文件时
        // 恰好漏掉那个真正写不进去的配置。
        return FindUnwritableFiles(dir, 400).Count == 0;
    }

    /// <summary>
    /// 取当前 Windows 用户名（DOMAIN\User）。
    ///
    /// 单独抽出来是为了让平台判断集中在一处：WindowsIdentity 只存在于 Windows 运行时，
    /// 直接把调用点写在跨平台方法里，静态分析会报 CA1416，运行时在 Linux/macOS 也会抛异常。
    /// 这里显式判断平台，取不到就返回 null，调用方据此跳过授权步骤。
    /// </summary>
    private static string? GetWindowsUser()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return System.Security.Principal.WindowsIdentity.GetCurrent().Name; }
        catch { return null; }
    }


    /// <summary>把整个目录树的只读属性去掉（从别处拷来的 .minecraft 常见问题）。</summary>
    public static int ClearReadOnly(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        var n = 0;
        try
        {
            var rootAttr = File.GetAttributes(dir);
            if ((rootAttr & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(dir, rootAttr & ~FileAttributes.ReadOnly);
                n++;
            }
        }
        catch { }
        // 显式两层遍历：子目录里的 config/*.json 才是模组实际要写的文件。
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var a = File.GetAttributes(sub);
                    if ((a & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(sub, a & ~FileAttributes.ReadOnly);
                        n++;
                    }
                }
                catch { }
            }
        }
        catch { }
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var a = File.GetAttributes(file);
                    if ((a & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, a & ~FileAttributes.ReadOnly);
                        n++;
                    }
                }
                catch { }
            }
        }
        catch { }
        return n;
    }
    /// <summary>给一条失败路径挑一个可写的替代位置。</summary>
    public static string? SuggestAlternative(string failedPath, string fallbackRoot)
    {
        var name = Path.GetFileName(failedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = "game";
        foreach (var root in new[] { Path.Combine(Paths.AppDir, ".minecraft"), fallbackRoot, Paths.DataDir })
        {
            try
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var candidate = Path.Combine(root, name);
                if (EnsureWritable(candidate) is null) return candidate;
            }
            catch { }
        }
        return null;
    }

    /// <summary>把异常翻译成一句用户能照着动手的话。</summary>
    public static string Explain(Exception ex, string? path = null)
    {
        var target = path;
        if (string.IsNullOrEmpty(target) && ex is IOException io) target = null;

        return ex switch
        {
            UnauthorizedAccessException =>
                (string.IsNullOrEmpty(target) ? "目标目录" : target) +
                " 被系统拒绝了写入。多半是安全软件（火绒 / 毒霸 / 360）拦住了，或在受保护的目录里。\n" +
                "可以在「设置 → 启动 → 修复游戏目录权限」点一下，或把启动器换到 D 盘这类普通目录再试。",
            DirectoryNotFoundException => "目标目录不存在，可能已被移动或删除。",
            PathTooLongException => "路径太长，Windows 认不出来。把游戏目录挪到层级浅一点的位置，比如 D:\\mc。",
            IOException when ex.Message.Contains("being used", StringComparison.OrdinalIgnoreCase)
                          || ex.Message.Contains("占用", StringComparison.Ordinal) =>
                "文件正被别的程序占用，先把游戏和其它启动器关掉再试。",
            _ => ex.Message,
        };
    }

    private static string OneLine(Exception ex) => ex.Message.Replace("\r", " ").Replace("\n", " ");

    private static void Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(8000);
    }
}
