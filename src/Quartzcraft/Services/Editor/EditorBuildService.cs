using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Quartzcraft.Services.Editor;

/// <summary>真实调用 dotnet build / dotnet publish，逐行把 stdout/stderr 抛给界面。</summary>
public sealed class EditorBuildService
{
    private Process? _process;
    private bool _stopRequested;

    public bool IsRunning { get; private set; }

    /// <summary>正在执行的完整命令行，未执行时为 null。</summary>
    public string? CommandLine { get; private set; }

    /// <summary>stdout / stderr 的每一行（后台线程）。</summary>
    public event Action<string, bool>? Line;

    public void Stop()
    {
        _stopRequested = true;
        var p = _process;
        if (p is null) return;
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { }
    }

    /// <summary>执行构建/发布；target 可以是 .csproj 或 .sln。</summary>
    public async Task<(int ExitCode, TimeSpan Elapsed, bool Stopped)> RunAsync(string target, bool publish)
    {
        if (IsRunning) return (-1, TimeSpan.Zero, false);

        var workDir = Path.GetDirectoryName(target);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir)) workDir = Environment.CurrentDirectory;

        var args = publish
            ? $"publish \"{target}\" -c Release -r win-x64 --self-contained false --nologo"
            : $"build \"{target}\" -c Release --nologo";
        CommandLine = "dotnet " + args;

        var psi = new ProcessStartInfo("dotnet", args)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        // 固定英文诊断：MSBuild 的「文件(行,列): error CSxxxx」格式不会随系统语言变，
        // 界面上的错误行解析与点击跳转才有稳定的正则可用。
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";

        var sw = Stopwatch.StartNew();
        _stopRequested = false;
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process = process;
        IsRunning = true;

        void Emit(string? line, bool error)
        {
            if (line is null) return;
            try { Line?.Invoke(line, error); } catch { }
        }

        process.OutputDataReceived += (_, e) => Emit(e.Data, false);
        process.ErrorDataReceived += (_, e) => Emit(e.Data, true);

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // 编译超时：dotnet 恢复阶段可能因网络问题长时间挂住（NuGet 源不可达时尤其明显）。
            // 之前没有超时，界面会永远停在「正在编译…」，用户只能强杀。
            // 10 分钟足够任何正常项目的完整构建；超时按失败处理并给出明确原因。
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                sw.Stop();
                Emit("编译超时（10 分钟），已终止。常见原因：NuGet 还原卡住 / 网络不可达。", true);
                return (-1, sw.Elapsed, false);
            }

            // 关键：WaitForExitAsync 返回时，BeginOutputReadLine 的异步回调可能还没把
            // 最后几行投递完（尤其是以 error 结尾的诊断行）。不等这一步的话，
            // 用户会看到「编译失败但输出是空的」「最后一个错误不显示」——
            // 这正是此前「编译好像有问题但又说不上来」的根因。
            // 无参 WaitForExit() 会等到所有异步输出事件都处理完毕。
            try { process.WaitForExit(); } catch { }

            sw.Stop();
            return (process.ExitCode, sw.Elapsed, _stopRequested);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Emit("启动 dotnet 失败：" + ex.Message, true);
            return (-1, sw.Elapsed, false);
        }
        finally
        {
            IsRunning = false;
            _process = null;
        }
    }

    /// <summary>把耗时显示成 1.2 s / 2 分 3 秒。</summary>
    public static string FormatElapsed(TimeSpan span)
    {
        if (span.TotalSeconds < 60) return span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        return $"{(int)span.TotalMinutes} 分 {span.Seconds} 秒";
    }
}
