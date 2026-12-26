using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 自动装 Java。
///
/// 走 Adoptium 的公开接口（Eclipse Temurin，免费、无需登录、无 Key），
/// 直接下 JDK 的 zip 解到一个独立目录，不去动系统环境变量，也不影响其它启动器。Windows x64 优先走清华 TUNA 的 Adoptium 镜像，失败再回退 GitHub 官方。
/// </summary>
public sealed class JavaInstaller
{
    /// <summary>
    /// 元数据查询用的短超时客户端。
    ///
    /// 之前整段共用一个 10 分钟超时的 client：Adoptium 的 release 查询一旦网络不通，
    /// 用户要干等 10 分钟才看到「安装失败」——自检也会被这一个用例卡满十分钟。
    /// 元数据只是几 KB 的 JSON，30 秒足够；真正的安装包下载才需要长超时。
    /// </summary>
    private static readonly HttpClient Http = CreateClient(TimeSpan.FromSeconds(30));

    /// <summary>下载安装包用的长超时客户端（一百多 MB，慢网要几分钟）。</summary>
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(15));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",
        Justification = "FastHttp.CreateHandler() 返回的 handler 所有权交给 HttpClient（disposeHandler: true）。")]
    private static HttpClient CreateClient(TimeSpan timeout)
    {
        // 复用 FastHttp 的 handler：IPv4 优先。
        // 裸 HttpClient 在本机会因为「通告了 IPv6 但没有路由」卡满超时，
        // 表现为「Java 自动安装一直转圈然后失败」。
        var c = new HttpClient(FastHttp.CreateHandler(), disposeHandler: true) { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Quartzcraft/" + Views.Ui.AppVersion);
        return c;
    }

    public static string RuntimesDir => Paths.EnsureDir(Path.Combine(Paths.DataDir, "runtimes"));

    public static string TargetDir(int major) => Path.Combine(RuntimesDir, $"temurin-{major}");

    /// <summary>已经装过就直接返回 java.exe 路径。</summary>
    public static string? Existing(int major)
    {
        var dir = TargetDir(major);
        if (!Directory.Exists(dir)) return null;
        return FindJava(dir);
    }

    private static string? FindJava(string dir)
    {
        var exe = JavaService.ExeName;
        try
        {
            // 一般解压出来会多一层 jdk-xx 目录
            var direct = Path.Combine(dir, "bin", exe);
            if (File.Exists(direct)) return direct;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var p = Path.Combine(sub, "bin", exe);
                if (File.Exists(p)) return p;
            }
            foreach (var f in Directory.EnumerateFiles(dir, exe, SearchOption.AllDirectories).Take(1))
                return f;
        }
        catch { }
        return null;
    }

    public sealed record Package(string Url, string Version, long Size);

    /// <summary>问 Adoptium 要指定主版本的 Windows x64 JDK 下载地址。</summary>
    public static async Task<Package?> ResolveAsync(int major, CancellationToken ct = default)
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "mac" : "linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "aarch64",
            _ => "x64",
        };
        var url = $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot" +
                  $"?architecture={arch}&image_type=jdk&os={os}&vendor=eclipse&project=jdk";

        var json = await Http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;

        var first = doc.RootElement[0];
        string? link = null;
        long size = 0;
        if (first.TryGetProperty("binary", out var binary) &&
            binary.TryGetProperty("package", out var package))
        {
            link = package.TryGetProperty("link", out var l) ? l.GetString() : null;
            if (package.TryGetProperty("size", out var s) && s.TryGetInt64(out var n)) size = n;
        }
        var version = first.TryGetProperty("release", out var rel) && rel.TryGetProperty("version", out var v)
            ? v.GetString() ?? major.ToString()
            : major.ToString();

        if (string.IsNullOrWhiteSpace(link)) return null;
        return new Package(link!, version, size);
    }

    /// <summary>下载并解压到 runtimes 目录，返回 java 可执行文件路径。</summary>
    public static async Task<string?> InstallAsync(int major, Action<string>? log = null, CancellationToken ct = default)
    {
        var existing = Existing(major);
        if (existing is not null)
        {
            log?.Invoke($"Java {major} 已就绪");
            return existing;
        }

        log?.Invoke($"正在查询 Java {major} 下载地址…");
        var pkg = await ResolveAsync(major, ct);
        if (pkg is null)
        {
            log?.Invoke($"没有找到 Java {major} 的可用包");
            return null;
        }

        var archiveName = Path.GetFileName(new Uri(pkg.Url).AbsolutePath);
        var archive = Path.Combine(Paths.CacheDir, archiveName);
        Paths.EnsureDir(Paths.CacheDir);

        log?.Invoke($"正在下载 Java {major}（JDK {pkg.Version}，{pkg.Size / 1024.0 / 1024.0:0.#} MB）…");
        // 国内直连 GitHub Release 经常卡在 0 字节（实测 2 分钟无进展）。Windows x64 优先用清华 TUNA 的 Adoptium 镜像，
        // 失败或下载过小再回退 Adoptium 官方链接（与 Axolotl 对 Java 下载做镜像 / 顺序回退的思路一致）。
        var sources = new List<string>();
        var fname = Path.GetFileName(new Uri(pkg.Url).AbsolutePath);
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.X64
            && pkg.Url.Contains("github.com/adoptium/", StringComparison.OrdinalIgnoreCase))
            sources.Add($"https://mirrors.tuna.tsinghua.edu.cn/Adoptium/{major}/jdk/x64/windows/{fname}");
        sources.Add(pkg.Url);
        Exception? lastError = null;
        var downloaded = false;
        foreach (var src in sources)
        {
            try
            {
                log?.Invoke(src.StartsWith("https://mirrors.tuna", StringComparison.Ordinal) ? "下载源：清华 TUNA Adoptium 镜像" : "下载源：Adoptium 官方（GitHub）");
                using var resp = await DownloadHttp.GetAsync(src, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(archive);
                await s.CopyToAsync(dst, 81920, ct);
                if (new FileInfo(archive).Length < 4 * 1024 * 1024) throw new IOException("下载的文件不完整");
                downloaded = true;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                log?.Invoke("该下载源失败，换下一个：" + ex.Message);
                try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            }
        }
        if (!downloaded) throw new IOException("Java 下载失败：" + (lastError?.Message ?? "没有可用的下载源"));

        var dir = TargetDir(major);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        FsGuard.EnsureOrThrow(dir);

        log?.Invoke("正在解压…");
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, dir, true), ct);
        }
        else
        {
            // 非 Windows 下是 tar.gz，交给系统 tar
            await Task.Run(() =>
            {
                var psi = new System.Diagnostics.ProcessStartInfo("tar", $"-xzf \"{archive}\" -C \"{dir}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                p?.WaitForExit(180_000);
            }, ct);
        }

        try { File.Delete(archive); } catch { }

        var java = FindJava(dir);
        log?.Invoke(java is null ? "解压完成但没找到 java 可执行文件" : $"Java {major} 已安装：{java}");
        return java;
    }

    /// <summary>给某个版本挑一个合适的 Java 主版本。</summary>
    public static int RequiredMajor(McInstance instance)
    {
        var id = instance.VersionId ?? "";
        return GameService.GuessJavaVersion(id);
    }
}
