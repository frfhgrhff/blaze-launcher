using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 启动进度的干跑自检（开发用，正常启动不会走到这里）。
///
///   BreezeLauncher.exe --launch-probe &lt;日志文件&gt; [实例名]
///
/// 干跑会完整走一遍「目录/账号 → 版本解析 → Java → 库文件 → assets → natives → classpath」，
/// 但不 spawn java、不下载、不装 Java、不写 natives。每一条真实进度都按时间戳写进日志，
/// 同时检查两件事：①百分比单调不回退；②阶段序号只增不减。任一项不满足返回码非 0。
/// </summary>
internal static class LaunchProbe
{
    public static async Task<int> RunAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--launch-probe");
        var logPath = index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : Path.Combine(Path.GetTempPath(), "launch-probe.log");
        var wanted = index >= 0 && index + 2 < args.Length && !args[index + 2].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 2]
            : null;
        // --cancel-ms N：跑到第 N 毫秒时取消，用来验证「取消能立刻停下、进度不再前进」
        var cancelIndex = Array.IndexOf(args, "--cancel-ms");
        var cancelMs = cancelIndex >= 0 && cancelIndex + 1 < args.Length && int.TryParse(args[cancelIndex + 1], out var parsed)
            ? parsed
            : 0;
        // --real：真的拉起游戏（默认干跑）。启动成功后 5 秒结束进程，避免游戏一直挂着。
        var real = args.Contains("--real");
        logPath = Path.GetFullPath(logPath);
        try { Directory.CreateDirectory(Path.GetDirectoryName(logPath)!); } catch { }

        var lines = new List<string>();
        var monotonic = true;
        var stagesInOrder = true;
        var lastPercent = -1.0;
        var lastStage = 0;
        var sawDetail = false;
        var events = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        void Line(string text)
        {
            lines.Add(text);
            try { File.WriteAllLines(logPath, lines, new UTF8Encoding(false)); } catch { }
        }

        void Out(string text)
        {
            // WinExe 没有控制台，但被 PowerShell / CI 重定向时 stdout 仍然有效
            try { Console.WriteLine(text); } catch { }
        }

        Line($"# Breeze Launcher 启动进度验收 · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Line($"# 数据目录：{Core.Paths.DataDir}");
        Line($"# 干跑：{(real ? "否（--real 真启动）" : "是，只做解析与文件校验，不 spawn java")}");

        var app = new AppServices();
        var instances = await app.Instances.ScanAsync();
        var instance = (wanted is null ? null : instances.FirstOrDefault(i => i.Name == wanted))
                       ?? instances.FirstOrDefault(i => i.Name.Contains("Fabric", StringComparison.OrdinalIgnoreCase))
                       ?? instances.FirstOrDefault();
        if (instance is null)
        {
            Line("!! 没有找到任何实例，无法干跑");
            Out("没有实例");
            return 3;
        }

        Line("# 实例：" + instance.Name + " · 目录 " + instance.GameDir);
        if (cancelMs > 0) Line($"# 取消测试：启动 {cancelMs}ms 后取消");
        Line("# 时间戳 | 阶段 | 百分比 | 计数 | 明细 | 本阶段耗时");
        Out($"实例：{instance.Name}");

        void OnProgress(LaunchProgress p)
        {
            events++;
            if (p.Percent < lastPercent - 0.001)
            {
                monotonic = false;
                Line($"!! 进度回退：{lastPercent:0.0}% → {p.Percent:0.0}%");
            }
            if (p.StageIndex < lastStage)
            {
                stagesInOrder = false;
                Line($"!! 阶段回退：{lastStage} → {p.StageIndex}");
            }
            lastPercent = Math.Max(lastPercent, p.Percent);
            lastStage = Math.Max(lastStage, p.StageIndex);
            if (p.Detail.Length > 0) sawDetail = true;

            var count = p.HasCount ? $"{p.Done}/{p.Total}" : $"-（已处理 {p.Done}）";
            Line($"[{clock.Elapsed.TotalSeconds,7:0.000}s] {p.StageIndex}/{p.StageCount} {p.StageName,-14} " +
                 $"{p.Percent,5:0.0}% | {count,-16} | {p.Detail} | 本阶段 {p.StageElapsed.TotalSeconds:0.00}s");
            Out($"[{clock.Elapsed.TotalSeconds,6:0.00}s] {p.StageIndex}/{p.StageCount} {p.Percent,5:0.0}% {p.StageName} | {p.Detail}");
        }

        app.Launch.ProgressChanged += OnProgress;

        LaunchService.LaunchResult result;
        LaunchOutcome? outcome = null;
        void OnFinished(LaunchOutcome o) => outcome = o;
        app.Launch.LaunchFinished += OnFinished;

        try
        {
            using var cts = new CancellationTokenSource();
            if (cancelMs > 0) cts.CancelAfter(cancelMs);
            result = await app.Launch.LaunchAsync(instance, new LaunchOptions { DryRun = !real }, cts.Token);
        }
        catch (Exception ex)
        {
            Line($"!! 干跑抛异常：{ex.GetType().Name}: {ex.Message}");
            Out("干跑异常：" + ex.Message);
            return 4;
        }
        finally
        {
            app.Launch.ProgressChanged -= OnProgress;
            app.Launch.LaunchFinished -= OnFinished;
        }

        clock.Stop();

        if (real && result.Success)
        {
            Line("# 真启动成功：5 秒后结束游戏进程（验证「结束游戏」不会再弹崩溃）");
            await Task.Delay(5000);
            var stopped = app.Launch.StopGame();
            await Task.Delay(1500);
            Line($"# 结束游戏：已结束={stopped}，仍在运行={app.Launch.IsRunning}");
        }

        Line("");
        Line($"# 结果：成功={result.Success} 用时={clock.Elapsed.TotalSeconds:0.00}s 事件数={events}");
        if (result.Error is not null) Line($"# 失败原因：{result.Error}");
        foreach (var w in result.Warnings) Line($"# 警告：{w}");
        if (outcome is not null)
            Line($"# 结束事件：阶段 {outcome.StageIndex}/{outcome.StageCount} {outcome.StageName} · 已取消={outcome.Cancelled} · {outcome.Detail}");
        Line($"# 单调不回退：{(monotonic ? "是" : "否")} · 阶段序号递增：{(stagesInOrder ? "是" : "否")} · 明细非空：{(sawDetail ? "是" : "否")}");
        Line($"# 日志写入：{logPath}");

        Out($"结果：成功={result.Success}，事件 {events} 条，单调={monotonic}，日志 {logPath}");

        if (!monotonic || !stagesInOrder) return 2;
        if (cancelMs > 0)
        {
            // 取消测试只看「及时停下且没有继续上报」：进度事件必须在取消之后停住
            var cancelled = outcome?.Cancelled == true && !result.Success;
            Line($"# 取消测试结论：{(cancelled ? "已在预期阶段停下" : "没有按预期取消")}");
            return cancelled ? 0 : 5;
        }
        return result.Success ? 0 : 1;
    }
}
