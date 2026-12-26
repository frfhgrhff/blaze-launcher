using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>
/// 新的主窗口：一个无边框 Avalonia Window，客户区里只放一个填满窗口的 WebView2。
/// 所有界面（侧栏、页面、弹窗、动画）都由前端 HTML/CSS/JS 负责；
/// C# 只通过 <see cref="WebBridge"/> 提供数据与操作。
///
/// 与旧界面的关系：旧的 MainWindow 原样保留（自检 / 截图 / 回退用），
/// 默认启动走这个 Web 壳。设置环境变量 QC_LEGACY_UI=1 可回到旧界面。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "WebBridge 在窗口 Closing 事件里统一 Dispose；Avalonia Window 本身不是 IDisposable。")]
public sealed class WebShellWindow : Window
{
    private readonly AppServices _app;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private WebBridge? _bridge;
    private DispatcherTimer? _boundsTimer;
    private string? _webRoot;
    private int _navAttempts;
    // 首帧门控：窗口初始透明，等前端挂载完并画出第一帧后发 ui.ready 再显示（兜底定时器 + 幂等标志）
    private DispatcherTimer? _readyTimer;
    private bool _frontendShown;
    private readonly System.Diagnostics.Stopwatch _bootWatch = new();

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    public WebShellWindow(AppServices app)
    {
        _app = app;

        Title = "Breeze Launcher";
        Width = 1240;
        Height = 780;
        MinWidth = 980;
        MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SystemDecorations = SystemDecorations.None;
        CanResize = true;
        Background = new SolidColorBrush(Color.Parse("#F5F6F8"));
        // 首帧就绪前不显示窗口内容：避免 WebView2 初始化时先闪一下纯白窗口。NavigationCompleted 成功后立刻恢复为 1。
        Opacity = 0;
        // 没设 Wallpaper：新界面不使用任何壁纸（纯色分层背景，浅色默认）。
        try { Icon = new WindowIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "breeze.ico")); } catch { }

        Opened += (_, _) => _ = InitAsync();
        Closing += (_, _) => DisposeWebView();
    }

    private async Task InitAsync()
    {
        _bootWatch.Start();
        try
        {
            _webRoot = ResolveWebRoot();
            if (_webRoot is null)
            {
                ShowFatal("找不到前端资源目录（WebUI）。请确认发布包里带了 WebUI 文件夹。");
                return;
            }

            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero)
            {
                ShowFatal("无法取得窗口句柄，WebView 无法挂载。");
                return;
            }

            var userData = System.IO.Path.Combine(Paths.DataDir, "WebView2");
            Directory.CreateDirectory(userData);
            Log.Info("WebShell", $"初始化 WebView2：前端目录 {_webRoot}，用户数据 {userData}");

            Log.Info("WebShell", "hwnd=" + hwnd + " userData=" + userData);
            // 开发钩子：数据目录下放一个 devtools.args 文件（例如 --remote-debugging-port=9222）就会附加给 WebView2 浏览器进程。
            // 只接受白名单里的调试参数，避免被塞入 --disable-web-security 之类的危险开关。
            string? extraArgs = null;
            try
            {
                var argsFile = Path.Combine(Paths.DataDir, "devtools.args");
                if (File.Exists(argsFile))
                {
                    var tokens = File.ReadAllText(argsFile).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(t => t.StartsWith("--remote-debugging-port=", StringComparison.Ordinal) || t.StartsWith("--remote-allow-origins=", StringComparison.Ordinal) || t == "--enable-logging" || t.StartsWith("--log-file=", StringComparison.Ordinal))
                        .ToArray();
                    if (tokens.Length > 0) extraArgs = string.Join(" ", tokens);
                    else Log.Warn("WebShell", "devtools.args 里没有受支持的调试参数，已忽略");
                }
            }
            catch { }
            // GPU 渲染：WebView2 默认启用硬件加速；这里再显式放行 GPU 光栅化 / 忽略黑名单，减少软件合成导致的卡顿与滚动不跟手。
            // （Axolotl 使用 Tauri 的 WebView2，本质同样是 Chromium GPU 渲染；我们给 Chromium 显式打开这些开关。）
            var gpuArgs = "--enable-gpu-rasterization --ignore-gpu-blocklist --enable-zero-copy";
            var allArgs = string.IsNullOrEmpty(extraArgs) ? gpuArgs : gpuArgs + " " + extraArgs;
            var options = new CoreWebView2EnvironmentOptions(allArgs);
            var env = await CoreWebView2Environment.CreateAsync(null, userData, options);
            Log.Info("WebShell", "WebView2 环境已创建，browser=" + env.BrowserVersionString);
            try
            {
                _controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
            }
            catch (Exception cex) when (IsProcessElevated())
            {
                // WebView2 的浏览器进程会按沙箱策略降权运行，无法把窗口挂到提权进程的 HWND 下
                // （表现为 E_ACCESSDENIED）。普通用户启动时不会走这里；
                // 如果启动器本身是「以管理员身份运行」的，就用 SAFER 降权重启自己。
                Log.Warn("WebShell", "提权进程无法挂载 WebView2（" + cex.Message + "），改用普通权限重新启动界面");
                if (Environment.GetEnvironmentVariable("QC_NO_RELAUNCH") != "1" && RelaunchDeElevated())
                {
                    Dispatcher.UIThread.Post(() => Close());
                    return;
                }
                throw;
            }
            _core = _controller.CoreWebView2;
            // 允许把文件拖进窗口，由前端 drop 处理器接管（投影文件直接载入 3D 预览）
            try { _controller.AllowExternalDrop = true; } catch { }
            // 只允许留在虚拟主机里：拖入文件 / 外部链接绝不能触发 file:// 导航或默认下载，
            // 否则会掉到系统文件关联（例如指向 Axolotl 的 .litematic 处理器）去打开。
            _core.NavigationStarting += (_, e) =>
            {
                try
                {
                    if (string.IsNullOrEmpty(e.Uri) || e.Uri == "about:blank" ||
                        e.Uri.StartsWith("https://breeze.local/", StringComparison.OrdinalIgnoreCase)) return;
                    Log.Info("WebShell", "已阻止 WebView 离开虚拟主机：" + e.Uri);
                    e.Cancel = true;
                }
                catch { }
            };

            // 右键菜单与快捷键：前端自己实现上下文菜单，关掉 WebView 默认菜单
            _core.Settings.AreDefaultContextMenusEnabled = false;
            _core.Settings.IsStatusBarEnabled = false;
            _core.Settings.IsWebMessageEnabled = true;
            _core.Settings.AreDevToolsEnabled = true;
            _core.Settings.IsZoomControlEnabled = false;
            _core.Settings.IsSwipeNavigationEnabled = false;
            _core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            _core.Settings.IsBuiltInErrorPageEnabled = true;

            _core.SetVirtualHostNameToFolderMapping("breeze.local", _webRoot,
                CoreWebView2HostResourceAccessKind.Allow);

            _bridge = new WebBridge(_app, this);
            _core.WebMessageReceived += OnWebMessageReceived;
            _core.ProcessFailed += (_, e) =>
            {
                Log.Error("WebShell", "WebView 进程失败：" + e.ProcessFailedKind);
            };
            _core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess)
                {
                    _navAttempts = 0;
                    // 首帧门控（参照 Axolotl 的 frontend_ready）：导航完成只代表文档加载完，
                    // 这时 WebView 里可能还是空白。等前端挂载、拿到首页数据并画出第一帧后发 ui.ready，
                    // 由 NotifyFrontendReady 显示窗口，避免空白 / 白屏闪一下。
                    // 兜底：1.5 秒内没收到 ui.ready（脚本报错 / 旧版前端）也直接显示，绝不卡在透明窗口。
                    try { _readyTimer?.Stop(); } catch { }
                    _readyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                    _readyTimer.Tick += (_, _) => NotifyFrontendReady("fallback");
                    _readyTimer.Start();
                    return;
                }
                // WebView2 首次 Navigate 偶发 ConnectionAborted（虚拟主机映射 / 浏览器进程还没就绪），
                // 之前会直接停在 about:blank 白屏。这里退避重试最多 5 次，全部失败才显示兜底错误。
                _navAttempts++;
                Log.Warn("WebShell", $"前端加载失败：{e.WebErrorStatus}（第 {_navAttempts} 次尝试）");
                if (_navAttempts > 5)
                {
                    Dispatcher.UIThread.Post(() => { Opacity = 1; ShowFatal("前端页面加载失败：" + e.WebErrorStatus + "\n\n请重启启动器；如果仍然失败，请确认 WebUI 文件夹完整、WebView2 Runtime 正常。"); });
                    return;
                }
                var delayMs = 250 * _navAttempts;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delayMs);
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            if (_core is not null && _navAttempts > 0) { Log.Info("WebShell", "重试导航前端页面…"); _core.Navigate("https://breeze.local/index.html"); }
                        }
                        catch (Exception ex) { Log.Warn("WebShell", "重试导航失败：" + ex.Message); }
                    });
                });
            };

            SyncBounds();
            _controller.IsVisible = true;

            // 最大化/还原/DPI 变化都靠这个轻量轮询兜底：WebView 是原生子窗口，
            // 必须显式同步它的像素矩形，不然窗口变大后右下角会留白。
            _boundsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _boundsTimer.Tick += (_, _) => SyncBounds();
            _boundsTimer.Start();

            _core.Navigate("https://breeze.local/index.html");
            Log.Info("WebShell", "前端已导航");
        }
        catch (Exception ex)
        {
            Log.Error("WebShell", "WebView2 初始化失败：" + ex);
            Opacity = 1;
            ShowFatal("WebView2 初始化失败：" + ex.Message + "\n\n请确认已安装 Microsoft Edge WebView2 Runtime。");
        }
    }

    private static string? ResolveWebRoot()
    {
        var candidates = new[]
        {
            System.IO.Path.Combine(AppContext.BaseDirectory, "WebUI"),
            System.IO.Path.Combine(AppContext.BaseDirectory, "..", "WebUI"),
        };
        foreach (var c in candidates)
        {
            var full = System.IO.Path.GetFullPath(c);
            if (File.Exists(System.IO.Path.Combine(full, "index.html"))) return full;
        }
        return null;
    }

    /// <summary>
    /// 前端首帧就绪（桥接动作 ui.ready）或兜底定时器到点后显示窗口；幂等，可重复调用。
    /// 只在 UI 线程改 Opacity，非 UI 线程调用会转投过去。
    /// </summary>
    public void NotifyFrontendReady(string source)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => NotifyFrontendReady(source));
            return;
        }
        if (_frontendShown) return;
        _frontendShown = true;
        try { _readyTimer?.Stop(); _readyTimer = null; } catch { }
        try { if (Opacity < 1) Opacity = 1; } catch { }
        Log.Info("WebShell", $"首帧已就绪，显示窗口（{source}，启动耗时 {_bootWatch.ElapsedMilliseconds} ms）");
        SyncBounds();
        DispatcherTimer.RunOnce(SyncBounds, TimeSpan.FromMilliseconds(120));
    }

    private void SyncBounds()
    {
        if (_controller is null) return;
        try
        {
            var scale = RenderScaling <= 0 ? 1 : RenderScaling;
            var w = Math.Max(1, (int)Math.Round(ClientSize.Width * scale));
            var h = Math.Max(1, (int)Math.Round(ClientSize.Height * scale));
            var r = new System.Drawing.Rectangle(0, 0, w, h);
            if (_controller.Bounds != r) _controller.Bounds = r;
        }
        catch { }
    }

    private void ShowFatal(string message)
    {
        // 兜底：前端加载不出来时至少让人看到原因（这是唯一一处非 Web 的内容）
        _frontendShown = true;
        try { _readyTimer?.Stop(); _readyTimer = null; } catch { }
        try { Opacity = 1; } catch { }
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.Parse("#1F2937")),
            Margin = new Thickness(32),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 620,
        };
        Content = text;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json;
        try { json = e.TryGetWebMessageAsString(); }
        catch { try { json = e.WebMessageAsJson; } catch { return; } }

        if (string.IsNullOrWhiteSpace(json)) return;
        // 所有来自前端的东西都走 invokeCSharpAction(JSON字符串) → 这里解析并分发。
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                if (_bridge is null) return;
                var response = await _bridge.HandleAsync(json);
                if (response is null) return;
                // C# → JS：InvokeScript（ExecuteScriptAsync），把结果回传给前端的 Promise。
                await InvokeScriptAsync(response);
            }
            catch (Exception ex)
            {
                Log.Error("WebShell", "处理前端消息失败：" + ex.Message);
            }
        });
    }

    /// <summary>C# → JS 的 InvokeScript：执行一段脚本（ExecuteScriptAsync）。</summary>
    public async Task InvokeScriptAsync(string script)
    {
        if (_core is null) return;
        try { await _core.ExecuteScriptAsync(script); }
        catch (Exception ex) { Log.Debug("WebShell", "InvokeScript 失败：" + ex.Message); }
    }

    /// <summary>把一条事件推给前端（C# → JS）。</summary>
    public void PushEvent(string action, object? payload)
    {
        if (_core is null) return;
        var payloadJson = System.Text.Json.JsonSerializer.Serialize(payload,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        var script = "window.__breezeEvent && window.__breezeEvent(" +
                     System.Text.Json.JsonSerializer.Serialize(action) + "," +
                     System.Text.Json.JsonSerializer.Serialize(payloadJson) + ")";
        _ = Dispatcher.UIThread.InvokeAsync(() => InvokeScriptAsync(script));
    }

    // ------------------------------------------------------------ 窗口操作（前端标题栏用）

    public void DragWindow()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    public void ResizeWindow(string edge)
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        var ht = edge switch
        {
            "n" => 12, "s" => 15, "w" => 10, "e" => 11,
            "nw" => 13, "ne" => 14, "sw" => 16, "se" => 17,
            _ => 0,
        };
        if (ht == 0) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)ht, IntPtr.Zero);
    }

    public void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        DispatcherTimer.RunOnce(SyncBounds, TimeSpan.FromMilliseconds(120));
        DispatcherTimer.RunOnce(SyncBounds, TimeSpan.FromMilliseconds(420));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416", Justification = "WebView2 壳仅 Windows 使用；非 Windows 走旧界面。")]
    private static bool IsProcessElevated()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>用 Windows 自带的 SAFER 降权（runas /trustlevel:0x20000）重新启动自己。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416", Justification = "仅 Windows 使用。")]
    private static bool RelaunchDeElevated()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return false;
            var args = Environment.GetCommandLineArgs().Skip(1).Select(QuoteArg);
            var psi = new System.Diagnostics.ProcessStartInfo("runas.exe",
                "/trustlevel:0x20000 \"" + exe + "\"" + (args.Any() ? " " + string.Join(" ", args) : ""))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("WebShell", "降权重启失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>按 Windows 命令行规则给一个参数加引号（反斜杠 + 引号成对转义）。</summary>
    private static string QuoteArg(string a)
    {
        if (a.Length == 0) return "\"\"";
        if (a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
        var sb = new StringBuilder();
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in a)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
            sb.Append(ch);
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
    private void DisposeWebView()
    {
        try { _bridge?.Dispose(); } catch { }
        try { _boundsTimer?.Stop(); } catch { }
        try { _readyTimer?.Stop(); _readyTimer = null; } catch { }
        try { _core?.Stop(); } catch { }
        try { _controller?.Close(); } catch { }
        _controller = null;
        _core = null;
    }
}
