using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Quartzcraft.Core;

namespace Quartzcraft.Views.Chrome;

/// <summary>
/// Windows 输入法（中文上屏）兜底。这里只解决两件真实会坏事的事：
///
/// 1) 窗口扩展样式。带 <c>WS_EX_NOREDIRECTIONBITMAP</c> 的窗口没有 GDI 重定向表面，
///    输入法的候选窗和组合串没有可附着的 HWND，表现就是「按字母直接上屏」；
///    带 <c>WS_EX_NOACTIVATE</c> 的窗口拿不到键盘焦点，输入法根本不会启动。
///    这里在窗口打开 / 重新激活 / 切主题 / 改透明级别时重新检查并自愈。
///
/// 2) 输入法开关状态。输入法上下文（HIMC）是按窗口 / 线程记状态的，某些窗口会一直停在
///    「英文（关闭）」态。输入框拿到焦点时，如果当前是中文键盘布局且上下文是关闭的，
///    就把它打开。注意 Avalonia 会在 TextBox 聚焦过程中自己创建并关联 HIMC，
///    所以这里除了立即尝试，还会在几十毫秒后再补两次（见 RetryOpenChinese）。
///
/// 所有 P/Invoke 都包在 try/catch 里：输入法修不好也不能让启动器崩。
/// QC_DEV=1 或自检模式下会子类化窗口，把 WM_IME_* 消息写进日志（正式运行零开销）。
/// </summary>
internal static class ImeSupport
{
    // ------------------------------------------------------------ Win32 常量

    private const int GwlExStyle = -20;

    private const long WsExLayered = 0x00080000L;
    private const long WsExNoRedirectionBitmap = 0x00200000L;
    private const long WsExNoActivate = 0x08000000L;

    private const uint IaceDefault = 0x0010;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const int KlidChinese = 0x0804;      // 简体中文
    private const int KlidChineseTaiwan = 0x0404; // 繁体中文（台湾）
    private const int KlidChineseHongKong = 0x0C04; // 繁体中文（香港）

    private const uint VkZ = 0x5A;
    private const uint VkEscape = 0x1B;
    private const uint KeyEventKeyUp = 0x0002;

    /// <summary>同一个窗口在这一段时间内的重复自愈直接跳过（毫秒）。</summary>
    private const long HealThrottleMs = 800;

    /// <summary>QC_DEV=1 才打出输入法诊断日志。</summary>
    internal static readonly bool Diag = Environment.GetEnvironmentVariable("QC_DEV") == "1";

    /// <summary>自检模式：即使没开 QC_DEV 也装诊断子类化，并统计 IME 消息。</summary>
    private static volatile bool _selfTestMode;

    internal static void Trace(string message)
    {
        if (!Diag && !_selfTestMode) return;
        try { Log.Debug("IME", message); } catch { }
    }

    // ------------------------------------------------------------ P/Invoke

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetKeyboardLayoutNameW(StringBuilder name);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int count);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("imm32.dll")]
    private static extern bool ImmAssociateContextEx(IntPtr hWnd, IntPtr hImc, uint flags);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hImc);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetOpenStatus(IntPtr hImc);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetOpenStatus(IntPtr hImc, bool open);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(IntPtr hImc, out int conversion, out int sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmIsIME(IntPtr hkl);

    /// <summary>ImmSetActiveContext：让指定 HIMC 成为该窗口/线程的「活动」上下文。
    /// 微软拼音（TSF）下只调 ImmSetOpenStatus 而不激活上下文时，开关不会作用到真实按键。</summary>
    [DllImport("imm32.dll")]
    private static extern IntPtr ImmSetActiveContext(IntPtr hWnd, IntPtr hImc, bool flag);

    // ------------------------------------------------------------ 诊断：子类化取证

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private static readonly List<SubclassProc> SubclassKeepAlive = new();
    private static readonly HashSet<IntPtr> Subclassed = new();

    /// <summary>每个窗口收到的 IME / 键盘消息计数（自检里用来说明输入法到底有没有接管按键）。</summary>
    private static readonly Dictionary<IntPtr, int> ImeMessageCount = new();

    /// <summary>组字相关消息数（WM_IME_STARTCOMPOSITION / WM_IME_COMPOSITION）。</summary>
    private static readonly Dictionary<IntPtr, int> CompositionCount = new();

    private const uint WmInputLangChange = 0x0051;
    private const uint WmImeSetContext = 0x0281;
    private const uint WmImeNotify = 0x0282;
    private const uint WmImeControl = 0x0283;
    private const uint WmImeCompositionFull = 0x0284;
    private const uint WmImeSelect = 0x0285;
    private const uint WmImeChar = 0x0286;
    private const uint WmImeRequest = 0x0288;
    private const uint WmImeKeyDown = 0x0290;
    private const uint WmImeKeyUp = 0x0291;
    private const uint WmImeStartComposition = 0x010D;
    private const uint WmImeEndComposition = 0x010E;
    private const uint WmImeComposition = 0x010F;
    private const uint WmKeyDown = 0x0100;
    private const uint WmChar = 0x0102;

    private static string MsgName(uint msg) => msg switch
    {
        WmImeSetContext => "WM_IME_SETCONTEXT",
        WmImeNotify => "WM_IME_NOTIFY",
        WmImeControl => "WM_IME_CONTROL",
        WmImeCompositionFull => "WM_IME_COMPOSITIONFULL",
        WmImeSelect => "WM_IME_SELECT",
        WmImeChar => "WM_IME_CHAR",
        WmImeRequest => "WM_IME_REQUEST",
        WmImeKeyDown => "WM_IME_KEYDOWN",
        WmImeKeyUp => "WM_IME_KEYUP",
        WmImeStartComposition => "WM_IME_STARTCOMPOSITION",
        WmImeEndComposition => "WM_IME_ENDCOMPOSITION",
        WmImeComposition => "WM_IME_COMPOSITION",
        WmInputLangChange => "WM_INPUTLANGCHANGE",
        WmKeyDown => "WM_KEYDOWN",
        WmChar => "WM_CHAR",
        _ => "0x" + msg.ToString("X4"),
    };

    private static bool IsImeMessage(uint msg) => msg is
        WmImeSetContext or WmImeNotify or WmImeControl or WmImeCompositionFull or WmImeSelect or
        WmImeChar or WmImeRequest or WmImeKeyDown or WmImeKeyUp or WmImeStartComposition or
        WmImeEndComposition or WmImeComposition or WmInputLangChange;

    private static bool Interesting(uint msg) => IsImeMessage(msg) || msg is WmKeyDown or WmChar;

    private static IntPtr SubclassHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data)
    {
        // 这是反向 P/Invoke 回调：异常一旦逃出去会直接杀掉进程，所以整段包住。
        try
        {
            if (Interesting(msg))
            {
                if (IsImeMessage(msg))
                {
                    lock (ImeMessageCount)
                        ImeMessageCount[hWnd] = ImeMessageCount.TryGetValue(hWnd, out var n) ? n + 1 : 1;
                }
                if (msg is WmImeStartComposition or WmImeComposition)
                {
                    lock (CompositionCount)
                        CompositionCount[hWnd] = CompositionCount.TryGetValue(hWnd, out var c) ? c + 1 : 1;
                }

                if (Diag)
                {
                    var extra = "";
                    if (msg == WmImeSetContext)
                        extra = $" lparam=0x{lParam.ToInt64():X}";
                    else if (msg == WmImeComposition)
                        extra = $" flags=0x{lParam.ToInt64():X}";
                    else if (msg == WmKeyDown || msg == WmChar)
                        extra = $" vk=0x{wParam.ToInt64():X}";
                    Trace($"msg {MsgName(msg)} hwnd=0x{hWnd.ToInt64():X}{extra}");
                }
            }
        }
        catch { }
        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private static string ClassOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static void InstallDiag(IntPtr hWnd)
    {
        if (!Diag && !_selfTestMode) return;
        if (hWnd == IntPtr.Zero) return;
        lock (Subclassed)
        {
            if (!Subclassed.Add(hWnd)) return;
            SubclassProc proc = SubclassHook;
            SubclassKeepAlive.Add(proc);
            if (SetWindowSubclass(hWnd, proc, (IntPtr)(0x1CE0 + SubclassKeepAlive.Count), IntPtr.Zero))
                Trace($"子类化成功 hwnd=0x{hWnd.ToInt64():X}");
            else
                Trace($"子类化失败 hwnd=0x{hWnd.ToInt64():X} err={Marshal.GetLastWin32Error()}");
        }
    }

    // ------------------------------------------------------------ 窗口状态记录 / 事件挂接

    /// <summary>改扩展样式之前记录原值，万一需要回看是哪一步改坏的。</summary>
    private static readonly Dictionary<IntPtr, long> OriginalExStyle = new();

    /// <summary>上次自愈的时间戳（Environment.TickCount64），用于节流。</summary>
    private static readonly Dictionary<IntPtr, long> LastHeal = new();

    /// <summary>已经挂过事件的窗口，避免重复订阅。</summary>
    private static readonly ConditionalWeakTable<Window, object> Hooked = new();

    private static IntPtr HandleOf(TopLevel topLevel)
    {
        try { return topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; }
        catch { return IntPtr.Zero; }
    }

    private static bool IsChineseLayout(IntPtr hkl) => IsChineseKlid((int)(hkl.ToInt64() & 0xFFFF));

    private static bool IsChineseKlid(int klid) =>
        klid is KlidChinese or KlidChineseTaiwan or KlidChineseHongKong;

    private static string KlidName(IntPtr hkl)
    {
        var sb = new StringBuilder(16);
        try
        {
            if (!GetKeyboardLayoutNameW(sb)) return "";
            var text = sb.ToString();
            var sb2 = new StringBuilder("0x");
            foreach (var c in text)
            {
                if (c is >= '0' and <= '9') sb2.Append(c);
                else if (c is >= 'a' and <= 'f') sb2.Append(c);
                else if (c is >= 'A' and <= 'F') sb2.Append(char.ToLowerInvariant(c));
            }
            return sb2.ToString();
        }
        catch { return ""; }
    }

    /// <summary>窗口创建后调用：修扩展样式并把输入法上下文绑到窗口上，同时挂好后续自愈。</summary>
    public static void AttachWindow(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            HookWindow(window);
            HealWindow(window, forceAssociate: true);
            // 某些窗口在构造阶段还没有 HWND，这里补一次「打开后」自愈。
            window.Opened += (_, _) => HealWindow(window, forceAssociate: true);
        }
        catch (Exception ex)
        {
            Log.Warn("IME", $"AttachWindow 失败（已忽略）：{ex.Message}");
        }
    }

    private static void HookWindow(Window window)
    {
        if (!Hooked.TryGetValue(window, out _))
        {
            Hooked.Add(window, new object());

            // 重新激活、切主题、切透明级别（开/关壁纸、开/关亚克力）后都可能被系统重设样式
            window.Activated += (_, _) =>
            {
                HealWindow(window, forceAssociate: false);
                ReopenChineseIfTextBoxFocused(window);
            };
            window.ActualThemeVariantChanged += (_, _) => HealWindow(window, forceAssociate: false);
            window.PropertyChanged += (_, e) =>
            {
                if (e.Property == Window.TransparencyLevelHintProperty)
                    HealWindow(window, forceAssociate: false);
            };
            window.Closed += (_, _) => ForgetWindow(window);
        }
    }

    private static void ForgetWindow(Window window)
    {
        try
        {
            var hWnd = HandleOf(window);
            if (hWnd == IntPtr.Zero) return;
            lock (OriginalExStyle) OriginalExStyle.Remove(hWnd);
            lock (LastHeal) LastHeal.Remove(hWnd);
            lock (ImeMessageCount) ImeMessageCount.Remove(hWnd);
            lock (CompositionCount) CompositionCount.Remove(hWnd);
            lock (Subclassed) Subclassed.Remove(hWnd);
        }
        catch { }
    }

    /// <summary>窗口被重新激活后，如果焦点还在输入框里就再确认一次输入法状态。</summary>
    private static void ReopenChineseIfTextBoxFocused(TopLevel topLevel)
    {
        try
        {
            if (topLevel.FocusManager?.GetFocusedElement() is TextBox box)
                EnsureChineseOnFocus(box);
        }
        catch { }
    }

    // ------------------------------------------------------------ 自愈

    /// <summary>
    /// 幂等自愈：清掉会阻断 IME 的扩展样式；上下文丢了就重新关联。800ms 内重复调用直接跳过。
    /// </summary>
    public static void EnsureImeAlive(TopLevel topLevel) => HealWindow(topLevel, forceAssociate: false);

    private static void HealWindow(TopLevel topLevel, bool forceAssociate)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var hWnd = HandleOf(topLevel);
            if (hWnd == IntPtr.Zero) return;

            var now = Environment.TickCount64;
            lock (LastHeal)
            {
                if (!forceAssociate && LastHeal.TryGetValue(hWnd, out var last) && now - last < HealThrottleMs)
                    return;
                LastHeal[hWnd] = now;
            }

            StripBlockingStyles(hWnd);
            InstallDiag(hWnd);

            var imc = ImmGetContext(hWnd);
            if (forceAssociate)
            {
                ImmAssociateContextEx(hWnd, IntPtr.Zero, IaceDefault);
                imc = ImmGetContext(hWnd);
            }
            else if (imc == IntPtr.Zero)
            {
                Log.Warn("IME", $"窗口 hwnd=0x{hWnd.ToInt64():X} 的输入法上下文丢失，重新关联默认上下文");
                ImmAssociateContextEx(hWnd, IntPtr.Zero, IaceDefault);
                imc = ImmGetContext(hWnd);
            }

            if (imc != IntPtr.Zero)
            {
                ImmSetActiveContext(hWnd, imc, true);
                ImmReleaseContext(hWnd, imc);
            }
            else
            {
                Log.Warn("IME", $"窗口 hwnd=0x{hWnd.ToInt64():X} 重新关联后仍拿不到输入法上下文");
            }

            if (Diag) TraceState("自愈后 " + topLevel.GetType().Name, hWnd);
        }
        catch (Exception ex)
        {
            Log.Warn("IME", $"EnsureImeAlive 失败（已忽略）：{ex.Message}");
        }
    }

    private static void StripBlockingStyles(IntPtr hWnd)
    {
        try
        {
            var ex = (long)GetWindowLongPtr(hWnd, GwlExStyle);
            lock (OriginalExStyle)
            {
                if (!OriginalExStyle.ContainsKey(hWnd)) OriginalExStyle[hWnd] = ex;
            }

            long remove = 0;
            if ((ex & WsExNoRedirectionBitmap) != 0) remove |= WsExNoRedirectionBitmap;
            // WS_EX_NOACTIVATE 的窗口拿不到键盘焦点，输入法不会启动
            if ((ex & WsExNoActivate) != 0) remove |= WsExNoActivate;
            // 透明合成窗口常见的组合是 LAYERED + NOREDIRECTIONBITMAP；只在这对组合下才摘 LAYERED，
            // 避免误伤真正需要分层（阴影 / 每像素透明）的普通窗口。
            if ((ex & WsExNoRedirectionBitmap) != 0 && (ex & WsExLayered) != 0) remove |= WsExLayered;

            if (remove == 0) return;

            var next = ex & ~remove;
            var before = Marshal.GetLastWin32Error();
            SetWindowLongPtr(hWnd, GwlExStyle, (IntPtr)next);
            var err = Marshal.GetLastWin32Error();
            // 让新的扩展样式立即生效（NOREDIRECTIONBITMAP 涉及窗口表面创建）
            SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

            var after = (long)GetWindowLongPtr(hWnd, GwlExStyle);
            Log.Warn("IME", $"已去掉阻断输入法的扩展样式 hwnd=0x{hWnd.ToInt64():X} " +
                           $"0x{ex:X8} -> 0x{after:X8}（去掉 0x{remove:X8}，err={err}/{before}）");
        }
        catch (Exception ex)
        {
            Log.Warn("IME", $"清理窗口扩展样式失败（已忽略）：{ex.Message}");
        }
    }

    /// <summary>把某个 HWND 的输入法相关状态打一行日志。</summary>
    internal static void TraceState(string where, IntPtr hWnd)
    {
        if (!Diag && !_selfTestMode) return;
        if (hWnd == IntPtr.Zero) return;
        try
        {
            var ex = (long)GetWindowLongPtr(hWnd, GwlExStyle);
            var tid = GetWindowThreadProcessId(hWnd, out var pid);
            var hkl = GetKeyboardLayout(tid);
            var imc = ImmGetContext(hWnd);
            var open = imc != IntPtr.Zero && ImmGetOpenStatus(imc);
            var conv = 0;
            var sentence = 0;
            if (imc != IntPtr.Zero) ImmGetConversionStatus(imc, out conv, out sentence);
            var def = ImmGetDefaultIMEWnd(hWnd);
            if (imc != IntPtr.Zero) ImmReleaseContext(hWnd, imc);

            Trace($"{where}: class={ClassOf(hWnd)} hwnd=0x{hWnd.ToInt64():X} exstyle=0x{ex:X8} " +
                  $"noredirection={(ex & WsExNoRedirectionBitmap) != 0} klid=0x{(int)(hkl.ToInt64() & 0xFFFF):X4} " +
                  $"imc=0x{imc.ToInt64():X} open={(imc != IntPtr.Zero ? open.ToString() : "-")} conv=0x{conv:X} " +
                  $"defImeWnd=0x{def.ToInt64():X} tid={tid} pid={pid}");
        }
        catch (Exception ex2)
        {
            Trace($"{where}: state 读取失败 {ex2.Message}");
        }
    }

    // ------------------------------------------------------------ 输入框获得焦点

    /// <summary>输入框获得焦点时调用：中文键盘布局 + 输入法关着，就把它打开。</summary>
    public static void EnsureChineseOnFocus(TextBox box)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var topLevel = TopLevel.GetTopLevel(box);
            if (topLevel is null) return;

            // 窗口样式 / 上下文先兜一次（节流，重复调用很快返回）
            EnsureImeAlive(topLevel);

            var opened = TryOpenChinese(topLevel, out var layoutKlid);
            Trace($"输入框获得焦点 klid=0x{layoutKlid:X4} 已打开={opened}");

            // 中文布局下再补几次：Avalonia 可能在 GotFocus 之后才关联自己的 HIMC，
            // 第一次尝试时上下文还是旧的甚至不存在。
            if (IsChineseKlid(layoutKlid)) RetryOpenChinese(topLevel);
        }
        catch (Exception ex)
        {
            Log.Warn("IME", $"EnsureChineseOnFocus 失败（已忽略）：{ex.Message}");
        }
    }

    /// <summary>
    /// Avalonia 在 TextBox 聚焦时才创建/关联自己的 HIMC，可能晚于 GotFocus 事件。
    /// 所以这里在之后 80 / 200 / 320ms 各补一次，打开就停。
    /// </summary>
    private static void RetryOpenChinese(TopLevel topLevel)
    {
        var left = 3;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (TryOpenChinese(topLevel, out _) || --left <= 0)
                {
                    timer.Stop();
                    return;
                }
                timer.Interval = TimeSpan.FromMilliseconds(120);
            }
            catch
            {
                try { timer.Stop(); } catch { }
            }
        };
        timer.Start();
        // 计时器只活 1 秒多，引用由 DispatcherTimer 自己持有；窗口关闭时 tick 里读不到 HWND 会自然停。
    }

    /// <summary>真正干活的部分。返回 true 表示「已是中文布局且输入法处于打开状态」。</summary>
    private static bool TryOpenChinese(TopLevel topLevel, out int layoutKlid)
    {
        layoutKlid = 0;
        var hWnd = HandleOf(topLevel);
        if (hWnd == IntPtr.Zero) return false;

        // 必须取「窗口所属线程」的键盘布局；传 0 是调用线程，焦点在别的线程时会判断错。
        var tid = GetWindowThreadProcessId(hWnd, out _);
        var hkl = GetKeyboardLayout(tid);
        layoutKlid = (int)(hkl.ToInt64() & 0xFFFF);

        if (!IsChineseKlid(layoutKlid))
        {
            Trace($"当前键盘布局 0x{layoutKlid:X4} 不是中文，跳过切换（klidName={KlidName(hkl)}）");
            return false;
        }

        var imc = ImmGetContext(hWnd);
        if (imc == IntPtr.Zero)
        {
            Log.Warn("IME", $"hwnd=0x{hWnd.ToInt64():X} 没有输入法上下文，重新关联后再试一次");
            ImmAssociateContextEx(hWnd, IntPtr.Zero, IaceDefault);
            imc = ImmGetContext(hWnd);
        }
        if (imc == IntPtr.Zero)
        {
            Log.Warn("IME", $"hwnd=0x{hWnd.ToInt64():X} 重新关联后仍无输入法上下文，放弃本次切换");
            return false;
        }

        try
        {
            // 让这个 HIMC 成为窗口的活动上下文（微软拼音是 TSF，仅改 open 状态可能不生效）
            ImmSetActiveContext(hWnd, imc, true);

            if (ImmGetOpenStatus(imc)) return true;

            var ok = ImmSetOpenStatus(imc, true);
            var opened = ImmGetOpenStatus(imc);
            if (opened)
                Log.Info("IME", $"输入框聚焦：已把输入法切到中文打开态 hwnd=0x{hWnd.ToInt64():X} klid=0x{layoutKlid:X4}");
            else
                Log.Warn("IME", $"输入框聚焦：ImmSetOpenStatus(true) 返回 {ok}，但读取仍是关闭 " +
                               $"hwnd=0x{hWnd.ToInt64():X} klid=0x{layoutKlid:X4}");
            return opened;
        }
        finally
        {
            ImmReleaseContext(hWnd, imc);
        }
    }

    // ------------------------------------------------------------ 自检入口

    /// <summary>
    /// 可自动验证的自检：新建窗口 + TextBox，聚焦后读 IMM 真实状态，按 KEY=VALUE 写文件。
    /// 只由 MainWindow 的 QC_DEV 分支调用一行。
    /// </summary>
    public static async Task RunSelfTestAsync(string outputPath)
    {
        var report = new List<string>();
        Window? probe = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                WriteReport(outputPath, new List<string>
                {
                    "SELFTEST=ime",
                    "RESULT=FAIL",
                    "ERROR=非 Windows 平台没有 IMM，自检不适用",
                });
            }
            catch { }
            return;
        }
        try
        {
            _selfTestMode = true;
            if (Diag) Trace("自检开始");

            var input = new TextBox
            {
                Watermark = "自检输入框（不要手动输入）",
                MinHeight = 34,
                Text = "",
            };
            var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = "Breeze 输入法自检", FontSize = 14 });
            panel.Children.Add(input);
            var initialText = input.Text ?? "";

            probe = new Window
            {
                Title = "Breeze IME 自检",
                Width = 460,
                Height = 170,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = panel,
            };

            // 走和主界面完全相同的窗口外壳链路（这里会调用 AttachWindow）
            WindowFx.MakeCard(probe, 12);

            probe.Show();
            probe.Activate();

            var hWnd = probe.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            report.Add("SELFTEST=ime");
            report.Add("TIME=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            report.Add("OS=" + Environment.OSVersion.VersionString);
            report.Add("WINDOW_CLASS=" + ClassOf(hWnd));
            report.Add("WINDOW_HANDLE=0x" + hWnd.ToInt64().ToString("X"));
            report.Add("WINDOW_VISIBLE=" + (probe.IsVisible ? 1 : 0));
            var foreground = GetForegroundWindow();
            report.Add("WINDOW_FOREGROUND=" + (foreground == hWnd ? 1 : 0));

            var exNow = hWnd == IntPtr.Zero ? 0 : (long)GetWindowLongPtr(hWnd, GwlExStyle);
            var exOrig = 0L;
            lock (OriginalExStyle)
                OriginalExStyle.TryGetValue(hWnd, out exOrig);

            report.Add("WINDOW_EXSTYLE=0x" + exNow.ToString("X8"));
            report.Add("WINDOW_EXSTYLE_AT_ATTACH=0x" + exOrig.ToString("X8"));
            report.Add("EXSTYLE_NOREDIRECTIONBITMAP=" + ((exNow & WsExNoRedirectionBitmap) != 0 ? 1 : 0));
            report.Add("EXSTYLE_LAYERED=" + ((exNow & WsExLayered) != 0 ? 1 : 0));
            report.Add("EXSTYLE_NOACTIVATE=" + ((exNow & WsExNoActivate) != 0 ? 1 : 0));

            // 受控实验：先把输入法显式关成「英文态」（复现用户遇到的初始状态），
            // 再让输入框拿焦点，看生产链路（GotFocus 处理器）能不能自己把它掰回中文。
            // 同时记录聚焦前后的 HIMC 句柄：Avalonia 会在 TextBox 聚焦时创建/关联自己的上下文，
            // 句柄变化正好解释「旧代码在聚焦瞬间改的那个上下文其实不是真正在用的那个」。
            var startImc = hWnd == IntPtr.Zero ? IntPtr.Zero : ImmGetContext(hWnd);
            report.Add("IMC_HANDLE_BEFORE_FOCUS=0x" + startImc.ToInt64().ToString("X"));
            var closeOk = false;
            var openBeforeFocus = false;
            if (startImc != IntPtr.Zero)
            {
                ImmSetActiveContext(hWnd, startImc, true);
                closeOk = ImmSetOpenStatus(startImc, false);
                openBeforeFocus = ImmGetOpenStatus(startImc);
                ImmReleaseContext(hWnd, startImc);
            }
            report.Add("IME_FORCE_CLOSE_OK=" + (closeOk ? 1 : 0));
            report.Add("IME_OPEN_BEFORE_FOCUS=" + (openBeforeFocus ? 1 : 0));

            input.Focus();
            report.Add("WINDOW_FOREGROUND_AFTER_ACTIVATE=" + (GetForegroundWindow() == hWnd ? 1 : 0));

            // 给 Avalonia 关联 HIMC、以及 ImeSupport 的补开计时器留出时间
            await Task.Delay(400);

            var tid = hWnd == IntPtr.Zero ? 0u : GetWindowThreadProcessId(hWnd, out _);
            var hkl = GetKeyboardLayout(tid);
            var klid = (int)(hkl.ToInt64() & 0xFFFF);
            report.Add("WINDOW_THREAD_ID=" + tid);
            report.Add("KEYBOARD_LAYOUT_HKL=0x" + hkl.ToInt64().ToString("X"));
            report.Add("KEYBOARD_LAYOUT_KLID=0x" + klid.ToString("X4"));
            report.Add("KEYBOARD_LAYOUT_NAME=" + KlidName(hkl));
            report.Add("KEYBOARD_LAYOUT_IS_CHINESE=" + (IsChineseKlid(klid) ? 1 : 0));
            report.Add("KEYBOARD_LAYOUT_OF_THREAD_0=0x" + ((int)(GetKeyboardLayout(0).ToInt64() & 0xFFFF)).ToString("X4"));
            report.Add("IME_ENABLED=" + (hWnd != IntPtr.Zero && ImmIsIME(hkl) ? 1 : 0));

            var imc = hWnd == IntPtr.Zero ? IntPtr.Zero : ImmGetContext(hWnd);
            report.Add("IMC_HANDLE=0x" + imc.ToInt64().ToString("X"));
            report.Add("IMC_HANDLE_CHANGED_ON_FOCUS=" + (imc != startImc ? 1 : 0));
            report.Add("IMC_OK=" + (imc != IntPtr.Zero ? 1 : 0));
            var open = imc != IntPtr.Zero && ImmGetOpenStatus(imc);
            var conv = 0;
            var sentence = 0;
            if (imc != IntPtr.Zero) ImmGetConversionStatus(imc, out conv, out sentence);
            report.Add("IME_OPEN_STATUS=" + (imc != IntPtr.Zero ? (open ? "1" : "0") : "FAIL"));
            report.Add("IME_CONVERSION=0x" + conv.ToString("X"));
            report.Add("IME_SENTENCE=0x" + sentence.ToString("X"));
            report.Add("IME_DEFAULT_WND=0x" + (hWnd == IntPtr.Zero ? 0 : ImmGetDefaultIMEWnd(hWnd).ToInt64()).ToString("X"));
            report.Add("TEXTBOX_FOCUSED=" + (input.IsFocused ? 1 : 0));
            report.Add("TEXTBOX_TEXT_INITIAL=" + Escape(initialText));
            report.Add("TEXTBOX_TEXT=" + Escape(input.Text));
            report.Add("TEXTBOX_TEXT_LEN=" + (input.Text?.Length ?? 0));

            // 再显式强制一次，记录「强制打开是否可行」——用来区分「没调用」和「调用无效」
            var forceSet = false;
            var forceOpen = false;
            if (imc != IntPtr.Zero)
            {
                forceSet = ImmSetOpenStatus(imc, true);
                forceOpen = ImmGetOpenStatus(imc);
            }
            report.Add("FORCE_SET_OPEN_RESULT=" + (forceSet ? 1 : 0));
            report.Add("IME_OPEN_STATUS_AFTER_FORCE=" + (forceOpen ? 1 : 0));

            // 取证：AttachWindow 在窗口 Opened 时执行的正是 ImmAssociateContextEx(IACE_DEFAULT)。
            // 如果这一步会把刚打开的中文态重新关掉，就能解释「弹窗里的输入框聚焦后又变成英文」。
            var reassocOk = ImmAssociateContextEx(hWnd, IntPtr.Zero, IaceDefault);
            var imcAfterReassoc = hWnd == IntPtr.Zero ? IntPtr.Zero : ImmGetContext(hWnd);
            var openAfterReassoc = imcAfterReassoc != IntPtr.Zero && ImmGetOpenStatus(imcAfterReassoc);
            report.Add("REASSOC_RESULT=" + (reassocOk ? 1 : 0));
            report.Add("IME_OPEN_STATUS_AFTER_REASSOC=" + (openAfterReassoc ? 1 : 0));
            if (imcAfterReassoc != IntPtr.Zero)
            {
                if (!openAfterReassoc) ImmSetOpenStatus(imcAfterReassoc, true);
                ImmReleaseContext(hWnd, imcAfterReassoc);
            }

            // 真实按键探针：只有自检窗口已经在前台时才注入 z，绝不抢焦点
            // （本机前台可能正开着游戏，抢焦点会把按键打进游戏里）。
            // 输入法生效时 z 会被组字吃掉（TextBox.Text 不变），否则会直接上屏 "z"。
            if (hWnd != IntPtr.Zero && GetForegroundWindow() == hWnd)
            {
                input.Focus();
                var textBefore = input.Text ?? "";
                int compBefore;
                lock (CompositionCount) CompositionCount.TryGetValue(hWnd, out compBefore);

                KeyPress((byte)VkZ);
                await Task.Delay(250);
                var textAfterZ = input.Text ?? "";
                KeyPress((byte)VkEscape);
                await Task.Delay(120);
                report.Add("SYNTH_KEY_SENT=1");
                report.Add("TEXTBOX_TEXT_BEFORE_Z=" + Escape(textBefore));
                report.Add("TEXTBOX_TEXT_AFTER_Z=" + Escape(textAfterZ));
                report.Add("SYNTH_Z_WENT_STRAIGHT_THROUGH=" + (textAfterZ.Length > textBefore.Length ? 1 : 0));

                // 再敲一遍完整拼音 zhongwen：输入法接管时文本仍是空的（只在组字区里）
                foreach (var key in "zhongwen")
                {
                    KeyPress((byte)char.ToUpperInvariant(key));
                    await Task.Delay(40);
                }
                await Task.Delay(300);
                report.Add("TEXTBOX_TEXT_AFTER_PINYIN=" + Escape(input.Text));
                int compAfter;
                lock (CompositionCount) CompositionCount.TryGetValue(hWnd, out compAfter);
                report.Add("SYNTH_COMPOSITION_MSG_DELTA=" + (compAfter - compBefore));
                report.Add("SYNTH_KEY_TAKEN_BY_IME=" + (compAfter > compBefore ? 1 : 0));
                KeyPress((byte)VkEscape);
                await Task.Delay(120);
            }
            else
            {
                report.Add("SYNTH_KEY_SENT=0");
                report.Add("SYNTH_KEY_SKIPPED_REASON=自检窗口不在前台（前台被别的程序占用，不抢焦点）");
            }

            int imeMsgs;
            lock (ImeMessageCount) ImeMessageCount.TryGetValue(hWnd, out imeMsgs);
            report.Add("IME_MESSAGE_COUNT=" + imeMsgs);

            if (imc != IntPtr.Zero) ImmReleaseContext(hWnd, imc);

            var pass = hWnd != IntPtr.Zero
                       && imc != IntPtr.Zero
                       && (exNow & WsExNoRedirectionBitmap) == 0
                       && IsChineseKlid(klid)
                       && !openBeforeFocus   // 受控实验确实从「英文态」开始
                       && open;              // 生产链路自己打开了中文输入法
            report.Add("RESULT=" + (pass ? "PASS" : "FAIL"));

            WriteReport(outputPath, report);
            Log.Info("IME", $"自检完成：{(pass ? "PASS" : "FAIL")}，输出 {outputPath}");
        }
        catch (Exception ex)
        {
            Log.Error("IME", "自检异常", ex);
            report.Add("RESULT=FAIL");
            report.Add("ERROR=" + ex.GetType().Name + ": " + ex.Message);
            try { WriteReport(outputPath, report); } catch { }
        }
        finally
        {
            try { probe?.Close(); } catch { }
            // 自检跑完就让启动器退出，脚本不必再去杀进程
            Dispatcher.UIThread.Post(() =>
            {
                try { global::Quartzcraft.App.MainWindow?.Close(); } catch { }
            }, DispatcherPriority.Background);
        }
    }

    private static void KeyPress(byte vk)
    {
        try
        {
            // 扫描码必须由 MapVirtualKey 换算。传 0 时系统会把按键当成空格（VK 0x20），
            // 之前就因此把「输入法没接管」误判成真。
            var scan = (byte)MapVirtualKeyW(vk, 0);
            keybd_event(vk, scan, 0, UIntPtr.Zero);
            keybd_event(vk, scan, KeyEventKeyUp, UIntPtr.Zero);
        }
        catch { }
    }

    private static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("=", "&#61;");
    }

    private static void WriteReport(string path, List<string> lines)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }
}
