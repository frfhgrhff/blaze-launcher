using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Quartzcraft.Core;

public static class Paths
{
    /// <summary>启动器自身的数据目录（便携优先：默认就是 exe 同级的 QuartzcraftData）。</summary>
    public static string DataDir { get; } = ResolveDataDir();

    /// <summary>应用根目录（exe 所在目录，便携模式的根）。</summary>
    public static string AppDir { get; } = AppContext.BaseDirectory;

    /// <summary>便携游戏目录：exe 同级的 .minecraft。</summary>
    public static string PortableGameDir => Path.Combine(AppDir, ".minecraft");

    public static string LogsDir => EnsureDir(Path.Combine(DataDir, "logs"));
    public static string CacheDir => EnsureDir(Path.Combine(DataDir, "cache"));
    public static string AccountsFile => Path.Combine(DataDir, "accounts.json");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LauncherFile => Path.Combine(DataDir, "launcher.json");
    public static string RecentFile => Path.Combine(DataDir, "recent.json");
    public static string ServersFile => Path.Combine(DataDir, "servers.json");
    public static string CartFile => Path.Combine(DataDir, "cart.json");
    public static string SkinsDir => EnsureDir(Path.Combine(DataDir, "skins"));
    public static string PlaysFile => Path.Combine(DataDir, "playtime.json");
    public static string ScreenshotsCache => EnsureDir(Path.Combine(CacheDir, "shots"));
    public static string AssetsCache => EnsureDir(Path.Combine(CacheDir, "assets"));

    private static string ResolveDataDir()
    {
        // 1) 环境变量覆盖（测试 / 强制指定）
        //    必须 Trim：cmd 里 "set QC_HOME=xxx && ..." 很容易把 && 前的空格带进变量值，
        //    尾部空格会让 Java 拼出 "E:\xxx \natives\..." 这种非法路径（InvalidPathException）。
        var env = Environment.GetEnvironmentVariable("QC_HOME")?.Trim();
        if (!string.IsNullOrWhiteSpace(env))
        {
            var normalized = Path.GetFullPath(env);
            Directory.CreateDirectory(normalized);
            return normalized;
        }

        var appDir = AppContext.BaseDirectory;

        // 2) exe 同级可写就用便携模式。放在这里而不是 AppData，是因为部分安全软件
        //    （火绒 HIPS / 毒霸）会把「陌生程序写 Roaming」当成勒索行为直接拒绝，
        //    用户看到的就是 "Access to the path ... is denied"。
        if (CanWrite(appDir))
            return EnsureDir(Path.Combine(appDir, "QuartzcraftData"));

        // 3) 老版本留下的 portable 标记
        var portableMark = Path.Combine(appDir, "portable");
        if (File.Exists(portableMark))
            return EnsureDir(Path.Combine(appDir, "QuartzcraftData"));

        // 4) 回退到标准用户目录
        string baseDir;
        if (OperatingSystem.IsWindows())
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        else if (OperatingSystem.IsMacOS())
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        else
            baseDir = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

        return EnsureDir(Path.Combine(baseDir, "Quartzcraft"));
    }

    /// <summary>真正建个临时文件试一下——只判断 Directory.Exists 是不够的。</summary>
    public static bool CanWrite(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".qc_probe_" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    public static string EnsureDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    /// <summary>跨平台默认 (.minecraft) 位置候选，按优先级排列。</summary>
    public static IEnumerable<string> DefaultGameDirs()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            yield return Path.Combine(appData, ".minecraft");
            yield return Path.Combine(home, "curseforge", "minecraft");
            yield return Path.Combine(home, "AppData", "Roaming", "PrismLauncher", "instances");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(home, "Library", "Application Support", "minecraft");
        }
        else
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                      ?? Path.Combine(home, ".local", "share");
            yield return Path.Combine(xdg, "minecraft");
            yield return Path.Combine(home, ".minecraft");
        }
    }

    /// <summary>
    /// 在其它盘符上找"看起来装了游戏"的目录：目录本身叫 .minecraft，或者里面有 versions。
    /// 只在首次启动（还没绑定任何目录）时调用，所以可以多花一两秒。
    /// </summary>
    public static IEnumerable<string> ScanDrivesForMinecraft()
    {
        if (!OperatingSystem.IsWindows()) yield break;

        // 常见的放置位置：根目录、Games、游戏、Minecraft，以及我们家目录下的几个文件夹
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var parentNames = new[]
        {
            "Games", "Game", "游戏", "Minecraft", "MC", "我的游戏",
            Path.Combine(home, "Desktop"), Path.Combine(home, "Downloads"), Path.Combine(home, "Documents"),
        };

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { yield break; }

        foreach (var drive in drives)
        {
            bool ok;
            try { ok = drive.IsReady && drive.DriveType == DriveType.Fixed; }
            catch { ok = false; }
            if (!ok) continue;

            var root = drive.RootDirectory.FullName;

            // 盘符根目录直接放 .minecraft
            var direct = Path.Combine(root, ".minecraft");
            if (LooksLikeGameDir(direct)) yield return direct;

            foreach (var name in parentNames)
            {
                var parent = Path.IsPathRooted(name) ? name : Path.Combine(root, name);
                if (!Directory.Exists(parent)) continue;

                if (LooksLikeGameDir(parent)) yield return parent;

                string[] subs;
                try { subs = Directory.GetDirectories(parent); }
                catch { continue; }
                if (subs.Length > 400) continue;    // 太杂的目录不值得一个个看

                foreach (var sub in subs)
                {
                    if (LooksLikeGameDir(sub)) yield return sub;
                    // 再深一层：Games\某整合包\.minecraft
                    var nested = Path.Combine(sub, ".minecraft");
                    if (LooksLikeGameDir(nested)) yield return nested;
                }
            }
        }
    }

    public static bool LooksLikeGameDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            var versions = Path.Combine(dir, "versions");
            if (Directory.Exists(versions) && Directory.EnumerateDirectories(versions).Any()) return true;
            return File.Exists(Path.Combine(dir, "launcher_profiles.json"));
        }
        catch { return false; }
    }

    public static string Expand(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = Path.Combine(home, path.Length <= 2 ? "" : path[2..]);
        }
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
    }

    public static bool IsSubPath(string parent, string candidate)
    {
        try
        {
            var p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var c = Path.GetFullPath(candidate);
            return c.StartsWith(p, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch { return false; }
    }
}
