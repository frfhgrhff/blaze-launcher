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
/// 直接下 JDK 的 zip 解到一个独立目录，不去动系统环境变量，也不影响其它启动器。
/// </summary>
public sealed class JavaInstaller
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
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
        var image = os == "windows" ? "zip" : "tar.gz";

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

        log?.Invoke($"正在下载 Java {major}（{pkg.Version}，{pkg.Size / 1024.0 / 1024.0:0.#} MB）…");
        using (var resp = await Http.GetAsync(pkg.Url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(archive);
            await src.CopyToAsync(dst, 81920, ct);
        }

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
