using System;
using Avalonia;
using System.Linq;

namespace Quartzcraft;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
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
        BuildAvaloniaApp(headless).StartWithClassicDesktopLifetime(passthrough);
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
