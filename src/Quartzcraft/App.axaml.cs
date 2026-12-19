using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Views;
using Quartzcraft.WebShell;

namespace Quartzcraft;

public partial class App : Application
{
    public static new App Current => (App)Application.Current!;

    public AppServices Services { get; private set; } = null!;
    public static Window? MainWindow { get; private set; }

    /// <summary>
    /// 正在关闭启动器。置位后不再拉起新的游戏进程：
    /// 以前关窗时后台还挂着启动流程，走到 spawn 就把 java 拉起来了，
    /// 用户看到的是「刚关启动器，又冒出一个游戏」。
    /// </summary>
    public static volatile bool ShuttingDown;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Fluent 主题必须排在自定义样式之前，否则 Fluent 的 Button.accent 会盖掉强调色。
        Styles.Insert(0, new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Light;   // 5.0 起默认浅色主题
        ThemeInit.Install(this);

        Log.SetupCrashHandler();
        Services = new AppServices();

        // 让静态的 UpdateChecker 能读到设置里的自定义更新源
        Quartzcraft.Services.UpdateChecker.CustomSource = () => Services.Settings.CustomUpdateSource;
        // 5.0 起默认浅色主题：老版本的默认值是 dark，这里做一次性迁移。
        // 之后用户在设置里选的浅色/深色/跟随系统都照常保存。
        if (!Services.Settings.ThemeDefaultLight)
        {
            Services.Settings.Theme = "light";
            Services.Settings.ThemeDefaultLight = true;
            try { Services.Settings.Save(); } catch { }
        }
        Services.Theme.Apply();
        Log.Info("App", $"Breeze Launcher 启动，数据目录：{Paths.DataDir}");

        // 任何输入框拿到焦点时都检查一次输入法状态，避免整个程序停留在英文上屏态。
        TextBox.GotFocusEvent.AddClassHandler<TextBox>((box, _) => Views.Chrome.ImeSupport.EnsureChineseOnFocus(box));

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 5.0：默认主窗口换成「Avalonia 壳 + WebView2」，界面由前端 HTML/CSS/JS 负责。
            // 旧的 MainWindow 原样保留：自检 / 截图工具（--shots / --selftest）以及
            // 设置 QC_LEGACY_UI=1 时仍然走旧界面，方便对照与回退。
            var cliArgs = Environment.GetCommandLineArgs();
            var legacy = Environment.GetEnvironmentVariable("QC_LEGACY_UI") == "1"
                         || cliArgs.Contains("--shots") || cliArgs.Contains("--selftest") || cliArgs.Contains("--legacy-ui");
            Window window;
            if (!legacy && OperatingSystem.IsWindows())
                window = new WebShellWindow(Services);
            else
                window = new MainWindow(Services);
            MainWindow = window;
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>程序化关闭整个应用（提权重启时用）。</summary>
    public void ShutdownApp()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            using var p = new System.Diagnostics.Process();
            p.StartInfo = OperatingSystem.IsWindows()
                ? new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c start \"\" \"{url}\"")
                : OperatingSystem.IsMacOS()
                    ? new System.Diagnostics.ProcessStartInfo("open", $"\"{url}\"")
                    : new System.Diagnostics.ProcessStartInfo("xdg-open", $"\"{url}\"");
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true;
            p.Start();
        }
        catch { }
    }
}
