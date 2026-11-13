using System;
using Avalonia;
using System.Linq;

namespace Quartzcraft;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var headless = args.Contains("--headless") || Environment.GetEnvironmentVariable("QC_SMOKE") == "1";
        var passthrough = args.Where(a => a != "--headless").ToArray();
        BuildAvaloniaApp(headless).StartWithClassicDesktopLifetime(passthrough);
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
            // 表现就是「只有这个程序里打不出中文」。
            // 换成 RedirectionSurface 后窗口有 GDI 重定向表面，输入法恢复正常。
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
