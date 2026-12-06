using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>本机安装的一个基岩版（Minecraft for Windows）包。</summary>
public sealed record BedrockInstall(
    string Name,
    string PackageFamilyName,
    string Version,
    string? InstallLocation)
{
    public string DisplayName => Name.Contains("Beta", StringComparison.OrdinalIgnoreCase)
        ? "Minecraft for Windows（预览版）"
        : "Minecraft for Windows";
}

/// <summary>
/// 基岩版检测与启动。基岩版没有 Java 那套 version.json / 启动参数，
/// 只能通过 MSIX 包信息 + `shell:AppsFolder\&lt;PackageFamilyName&gt;!App` 唤起，
/// 存档位置也固定在包容器的 LocalState 下。
/// </summary>
public static class BedrockService
{
    private static readonly string[] PackageNames =
    {
        "Microsoft.MinecraftUWP",
        "Microsoft.MinecraftWindowsBeta",
    };

    /// <summary>检测已安装的基岩版。没有安装返回空列表，不抛异常。</summary>
    public static async Task<List<BedrockInstall>> DetectAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return new List<BedrockInstall>();

        try
        {
            var names = string.Join(",", PackageNames.Select(n => $"'{n}'"));
            var script =
                "$ErrorActionPreference='SilentlyContinue';" +
                $"$p=Get-AppxPackage {names};" +
                "if($null -eq $p){'[]'}else{$p|Select-Object Name,PackageFamilyName,Version,InstallLocation|ConvertTo-Json -Compress}";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script + "\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };

            using var process = Process.Start(psi);
            if (process is null) return new List<BedrockInstall>();

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var finished = await Task.WhenAny(stdoutTask, Task.Delay(TimeSpan.FromSeconds(15), ct));
            if (finished != stdoutTask)
            {
                try { process.Kill(true); } catch { }
                return new List<BedrockInstall>();
            }
            var json = (await stdoutTask).Trim();
            try { process.WaitForExit(3000); } catch { }

            if (string.IsNullOrWhiteSpace(json) || json == "[]") return new List<BedrockInstall>();
            if (json.StartsWith('{'))
            {
                var one = JsonSerializer.Deserialize<BedrockInstall>(json, JsonOptions());
                return one is null ? new List<BedrockInstall>() : new List<BedrockInstall> { one };
            }
            return JsonSerializer.Deserialize<List<BedrockInstall>>(json, JsonOptions()) ?? new List<BedrockInstall>();
        }
        catch (Exception ex)
        {
            Log.Warn("Bedrock", "检测基岩版失败：" + ex.Message);
            return new List<BedrockInstall>();
        }
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>包容器里的存档根目录（可能还不存在）。</summary>
    public static string? WorldsDir(BedrockInstall install)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(install.PackageFamilyName)) return null;
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages",
                install.PackageFamilyName,
                "LocalState",
                "games",
                "com.mojang",
                "minecraftWorlds");
            return root;
        }
        catch { return null; }
    }

    /// <summary>用 shell:AppsFolder 唤起基岩版。返回是否成功把进程拉起来（不代表游戏已进主菜单）。</summary>
    public static bool Launch(BedrockInstall install, out string error)
    {
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(install.PackageFamilyName))
            {
                error = "包信息不完整，无法启动";
                return false;
            }
            var target = $"shell:AppsFolder\\{install.PackageFamilyName}!App";
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + target + "\"",
                UseShellExecute = true,
            };
            Process.Start(psi);
            Log.Info("Bedrock", "已请求启动 " + install.DisplayName + "（" + install.Version + "）");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Warn("Bedrock", "启动基岩版失败：" + ex.Message);
            return false;
        }
    }

    public static bool IsBedrockEdition(string? edition) =>
        string.Equals(edition, "bedrock", StringComparison.OrdinalIgnoreCase);
}
