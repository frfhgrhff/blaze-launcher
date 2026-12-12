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
        RequestedThemeVariant = ThemeVariant.Dark;
        ThemeInit.Install(this);

        Log.SetupCrashHandler();
        Services = new AppServices();

        // 让静态的 UpdateChecker 能读到设置里的自定义更新源
        Quartzcraft.Services.UpdateChecker.CustomSource = () => Services.Settings.CustomUpdateSource;
        Services.Theme.Apply();
        Log.Info("App", $"Breeze Launcher 启动，数据目录：{Paths.DataDir}");

        // 任何输入框拿到焦点时都检查一次输入法状态，避免整个程序停留在英文上屏态。
        TextBox.GotFocusEvent.AddClassHandler<TextBox>((box, _) => Views.Chrome.ImeSupport.EnsureChineseOnFocus(box));

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(Services);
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
