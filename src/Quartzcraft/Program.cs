using System;
using Avalonia;
using System.Linq;

namespace Quartzcraft;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 无界面自检 / 实测入口：不初始化 Avalonia，跑完直接退出（结果同时落盘到 %TEMP%\qc-bench.txt）。
        if (RunHeadlessTool(args)) return;

        RemoveDownloadMark();

        // 开发自检入口：--launch-probe <日志文件> [实例名]
        // 干跑一遍启动流程（解析 + 文件校验，不 spawn java），把真实进度写成日志。见 Services/LaunchProbe.cs。
        if (args.Contains("--launch-probe"))
        {
            Environment.ExitCode = Services.LaunchProbe.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        var headless = args.Contains("--headless") || Environment.GetEnvironmentVariable("QC_SMOKE") == "1";
        var passthrough = args.Where(a => a != "--headless").ToArray();

        var builder = BuildAvaloniaApp(headless);

        // 文件编辑器的独立入口：--editor-selftest <out> / --editor-shot <png>。
        // 它们不需要接线侧栏导航，自己开一个窗口装 FileEditorPage，跑完就关掉程序。
        if (Views.Pages.FileEditorPage.ParseDevArgs(args) is { } devRequest)
        {
            builder = builder.AfterSetup(appBuilder => Avalonia.Threading.Dispatcher.UIThread.Post(
                () => _ = Views.Pages.FileEditorPage.RunDevAsync(devRequest),
                Avalonia.Threading.DispatcherPriority.Background));
        }

        builder.StartWithClassicDesktopLifetime(passthrough);
    }

    /// <summary>处理 --filter-selftest / --dlbench / --install-bench，返回 true 表示已经处理完。</summary>
    private static bool RunHeadlessTool(string[] args)
    {
        if (args.Contains("--filter-selftest"))
        {
            Environment.Exit(Services.DownloadBench.FilterSelfTest());
            return true;
        }

        if (args.Contains("--filter-live"))
        {
            var idx = Array.IndexOf(args, "--filter-live");
            var version = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : "1.21.11";
            var loader = idx >= 0 && idx + 2 < args.Length ? args[idx + 2] : "fabric";
            Environment.Exit(Services.DownloadBench.RunFilterLiveAsync(version, loader).GetAwaiter().GetResult());
            return true;
        }

        if (args.Contains("--dlbench"))
        {
            var runs = 3;
            var idx = Array.IndexOf(args, "--dlbench");
            if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var n) && n > 0) runs = n;
            Environment.Exit(Services.DownloadBench.RunDownloadBenchAsync(runs).GetAwaiter().GetResult());
            return true;
        }

        if (args.Contains("--pause-bench"))
        {
            Environment.Exit(Services.DownloadBench.RunPauseBenchAsync().GetAwaiter().GetResult());
            return true;
        }

        if (args.Contains("--install-bench"))
        {
            var idx = Array.IndexOf(args, "--install-bench");
            if (idx < 0 || idx + 2 >= args.Length)
            {
                Console.WriteLine("用法：--install-bench <MC 版本> <游戏目录>");
                Environment.Exit(2);
                return true;
            }
            var version = args[idx + 1];
            var gameDir = args[idx + 2];
            Environment.Exit(Services.DownloadBench.RunInstallBenchAsync(version, gameDir).GetAwaiter().GetResult());
            return true;
        }

        if (args.Contains("--world-selftest"))
        {
            var idx = Array.IndexOf(args, "--world-selftest");
            var dir = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
            Environment.Exit(Services.WorldSelfTest.Run(dir));
            return true;
        }

        if (args.Contains("--chunk-selftest"))
        {
            Environment.Exit(Services.World.ChunkEditSelfTest.Run());
            return true;
        }

        if (args.Contains("--args-selftest"))
        {
            Environment.Exit(Services.ArgsNativeSelfTest.Run());
            return true;
        }

        if (args.Contains("--crash-selftest"))
        {
            var idx = Array.IndexOf(args, "--crash-selftest");
            var path = idx >= 0 && idx + 1 < args.Length
                ? args[idx + 1]
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "breeze-crash-selftest.txt");
            var (pass, fail, report) = Services.CrashAnalyzer.RunSelfTestReport(path);
            Console.WriteLine($"崩溃分析自检：{pass} 通过 / {fail} 失败 → {report}");
            Environment.Exit(fail == 0 ? 0 : 1);
            return true;
        }

        return false;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string lpFileName);

    /// <summary>
    /// 清掉 exe 自身的「网络来源标记」（Zone.Identifier）。Windows 只对有这个标记的
    /// 未签名程序弹「未知发布者」；首次运行弹一次后由这里清掉，之后不再弹。
    /// 实测本机有安全软件会让删除「返回成功但流还在」，所以删完再检查，
    /// 删不掉就把来源改写成 ZoneId=0（本机），效果等同解锁。
    /// </summary>
    private static void RemoveDownloadMark()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var mark = exe + ":Zone.Identifier";
            if (!System.IO.File.Exists(mark)) return;
            DeleteFileW(mark);
            if (System.IO.File.Exists(mark))
                System.IO.File.WriteAllText(mark, "[ZoneTransfer]\r\nZoneId=0\r\n");
        }
        catch { }
    }

    public static AppBuilder BuildAvaloniaApp(bool headless = false)
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

        if (OperatingSystem.IsWindows())
        {
            // 输入法（中文候选框）能不能用，取决于窗口有没有「重定向表面」。
            // Avalonia 默认走 WinUI/DirectComposition，会给窗口加 WS_EX_NOREDIRECTIONBITMAP，
            // 这种窗口没有重定向表面，IME 的候选窗与组合字符串挂不上去 ——
            // 表现就是「只有这个程序里打不出中文」。RedirectionSurface 下窗口有 GDI 重定向表面。
            builder = builder.With(new Avalonia.Win32PlatformOptions
            {
                CompositionMode = new[] { Avalonia.Win32CompositionMode.RedirectionSurface },
                RenderingMode = new[]
                {
                    Avalonia.Win32RenderingMode.AngleEgl,   // 优先 GPU，模糊与动画更顺
                    Avalonia.Win32RenderingMode.Software,   // 无显卡/驱动异常时兜底
                },
            });
        }

        if (!headless)
        {
            builder = builder.WithInterFont();
        }

        return builder;
    }
}
