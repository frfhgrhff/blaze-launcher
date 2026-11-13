using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>跨平台 Java 运行时探测：常见安装目录、PATH、注册表（Windows）、/usr/libexec/java_home（macOS）。</summary>
public sealed class JavaService
{
    private List<JavaRuntime>? _cache;

    /// <summary>探测完成后触发，界面可据此刷新（首页的运行时数量等）。</summary>
    public event Action? Updated;

    /// <summary>已完成探测的数量（未探测时为 0）。</summary>
    public int CachedCount => _cache?.Count ?? 0;

    /// <summary>已探测到的运行时快照（未探测时为空列表，不会触发新的探测）。</summary>
    public IReadOnlyList<JavaRuntime> Cached => _cache ?? (IReadOnlyList<JavaRuntime>)Array.Empty<JavaRuntime>();

    public static string ExeName => OperatingSystem.IsWindows() ? "java.exe" : "java";

    public async Task<List<JavaRuntime>> DiscoverAsync(bool force = false, CancellationToken ct = default, bool deep = false)
    {
        if (_cache is not null && !force && !deep) return _cache;

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) 从 PATH 中查找
        foreach (var v in FindOnPath())
            candidates.Add(v);

        // 2) 常见安装目录
        foreach (var root in CommonRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    foreach (var bin in new[] { Path.Combine(dir, "bin", ExeName), Path.Combine(dir, "Contents", "Home", "bin", ExeName) })
                        if (File.Exists(bin)) candidates.Add(bin);
                }
            }
            catch { }
        }

        // 3) 环境变量
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(javaHome))
        {
            var p = Path.Combine(javaHome, "bin", ExeName);
            if (File.Exists(p)) candidates.Add(p);
        }

        // 4) 启动器自己装过的（我们是按版本要求挑的，最靠谱）
        foreach (var major in new[] { 8, 11, 16, 17, 21, 25 })
        {
            if (JavaInstaller.Existing(major) is { } own) candidates.Add(own);
        }

        // 5) 全盘检测：逐个盘符按关键词找 jdk / jre / 启动器自带运行时
        if (deep)
        {
            foreach (var path in await Task.Run(() => DeepScan(ct), ct))
                candidates.Add(path);
        }

        var list = new List<JavaRuntime>();
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var rt = await ProbeAsync(path, ct);
            if (rt is not null && list.All(x => !string.Equals(x.Path, rt.Path, StringComparison.OrdinalIgnoreCase)))
                list.Add(rt);
        }

        _cache = list.OrderByDescending(x => x.Major).ToList();
        Log.Info("Java", $"发现 {_cache.Count} 个 Java：{string.Join(", ", _cache.Select(j => j.Version + "@" + Path.GetDirectoryName(Path.GetDirectoryName(j.Path))))}");
        Updated?.Invoke();
        return _cache;
    }

    public async Task<JavaRuntime?> ProbeAsync(string javaPath, CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(javaPath)) return null;
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try { File.SetUnixFileMode(javaPath, File.GetUnixFileMode(javaPath) | UnixFileMode.UserExecute); } catch { }
            }
            var psi = new ProcessStartInfo(javaPath, "-XshowSettings:properties -version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.StandardOutput.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            try { await proc.WaitForExitAsync(cts.Token); } catch { try { proc.Kill(true); } catch { } }

            var text = stderr + "\n" + proc.StandardOutput;
            var versionMatch = Regex.Match(text, "java\\.version\\s*=\\s*\"?([^\"\\r\\n]+)", RegexOptions.IgnoreCase);
            if (!versionMatch.Success) versionMatch = Regex.Match(text, "version \"([^\"]+)\"");
            var vendorMatch = Regex.Match(text, "java\\.vendor\\s*=\\s*(.+)");
            var archMatch = Regex.Match(text, "os\\.arch\\s*=\\s*(.+)");

            var version = versionMatch.Success ? versionMatch.Groups[1].Value.Trim() : "";
            if (string.IsNullOrEmpty(version)) return null;

            var major = ParseMajor(version);
            return new JavaRuntime
            {
                Path = Path.GetFullPath(javaPath),
                Version = version,
                Major = major,
                Vendor = Clean(vendorMatch.Success ? vendorMatch.Groups[1].Value : ""),
                Arch = Clean(archMatch.Success ? archMatch.Groups[1].Value : ""),
                Is64Bit = !Clean(archMatch.Success ? archMatch.Groups[1].Value : "").Contains("32", StringComparison.Ordinal),
            };
        }
        catch (Exception ex)
        {
            Log.Debug("Java", $"探测 {javaPath} 失败：{ex.Message}");
            return null;
        }
    }

    private static string Clean(string s) => s.Trim().TrimEnd('\r', '\n');

    public static int ParseMajor(string version)
    {
        var v = version.TrimStart('1', '.');
        if (version.StartsWith("1.8") || version.StartsWith("1.7") || version.StartsWith("1.6")) return 8;
        var m = Regex.Match(version, @"^(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }

    private static IEnumerable<string> FindOnPath()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, ExeName);
            if (File.Exists(p)) yield return p;
        }
    }

    /// <summary>
    /// 全盘检测：不做整盘递归（几百万个目录会卡死），而是按"名字像 Java"筛目录，再往下探三层。
    /// 关键词覆盖 JDK / JRE / GraalVM / 各家启动器自带的运行时目录。
    /// </summary>
    private static List<string> DeepScan(CancellationToken ct)
    {
        var found = new List<string>();

        static bool LooksLikeJava(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower.Contains("jdk") || lower.Contains("jre") || lower.Contains("java")
                   || lower.Contains("graal") || lower.Contains("temurin") || lower.Contains("adoptium")
                   || lower.Contains("zulu") || lower.Contains("corretto") || lower.Contains("liberica");
        }

        static bool LooksLikeRuntimeRoot(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower is "runtime" or "runtimes" or "jvm" or "java";
        }

        void Probe(string dir, int depth)
        {
            if (depth < 0) return;
            ct.ThrowIfCancellationRequested();
            try
            {
                var bin = Path.Combine(dir, "bin", ExeName);
                if (File.Exists(bin))
                {
                    found.Add(bin);
                    return;
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    // 名字对得上才继续往下，或者还有余量时看一层
                    if (LooksLikeJava(name) || depth > 1) Probe(sub, depth - 1);
                }
            }
            catch { }
        }

        IEnumerable<string> Drives()
        {
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch { yield break; }
            foreach (var d in drives)
            {
                bool ok;
                try { ok = d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable); }
                catch { ok = false; }
                if (ok) yield return d.RootDirectory.FullName;
            }
        }

        foreach (var drive in Drives())
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                foreach (var first in Directory.EnumerateDirectories(drive))
                {
                    if (ct.IsCancellationRequested) break;
                    var name = Path.GetFileName(first);
                    try
                    {
                        if (LooksLikeJava(name)) Probe(first, 2);
                        else if (LooksLikeRuntimeRoot(name)) Probe(first, 2);
                        else
                        {
                            // 盘符根下的普通文件夹，只在 names 看起来像开发工具时再进一层
                            var lower = name.ToLowerInvariant();
                            if (lower is "program files" or "program files (x86)" or "tools" or "dev" or "apps" or "software" or "sdk" or "scoop")
                            {
                                foreach (var second in Directory.EnumerateDirectories(first))
                                {
                                    if (ct.IsCancellationRequested) break;
                                    if (LooksLikeJava(Path.GetFileName(second))) Probe(second, 2);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        return found;
    }

    private static IEnumerable<string> CommonRoots()
    {
        var roots = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            roots.Add(@"C:\Program Files\Java");
            roots.Add(@"C:\Program Files\Eclipse Adoptium");
            roots.Add(@"C:\Program Files\Microsoft");
            roots.Add(@"C:\Program Files\BellSoft");
            roots.Add(@"C:\Program Files\Zulu");
            roots.Add(@"C:\Program Files\Amazon Corretto");
            roots.Add(@"C:\Program Files (x86)\Java");
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "runtime"));
            roots.Add(Path.Combine(home, ".jdks"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            roots.Add("/Library/Java/JavaVirtualMachines");
            roots.Add(Path.Combine(home, "Library", "Java", "JavaVirtualMachines"));
            roots.Add("/opt/homebrew/opt");
            roots.Add("/usr/local/opt");
        }
        else
        {
            roots.Add("/usr/lib/jvm");
            roots.Add("/usr/java");
            roots.Add("/opt/java");
            roots.Add(Path.Combine(home, ".jdks"));
            roots.Add(Path.Combine(home, ".sdkman", "candidates", "java"));
        }
        return roots;
    }

    /// <summary>为版本选择最合适的 Java。优先完全匹配，其次选择不低于要求的最低版本。</summary>
    public static JavaRuntime? Select(IReadOnlyList<JavaRuntime> list, int requiredMajor)
    {
        if (list.Count == 0) return null;
        var exact = list.Where(j => j.Major == requiredMajor).OrderByDescending(j => j.Is64Bit).FirstOrDefault();
        if (exact is not null) return exact;
        var above = list.Where(j => j.Major > requiredMajor).OrderBy(j => j.Major).ThenByDescending(j => j.Is64Bit).FirstOrDefault();
        if (above is not null) return above;
        return list.OrderByDescending(j => j.Major).FirstOrDefault();
    }
}
