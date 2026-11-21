using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;

namespace Quartzcraft.Views.Chrome;

/// <summary>
/// Windows 输入法兜底。两件事：
/// 1) 窗口不能带 WS_EX_NOREDIRECTIONBITMAP —— 带了这个扩展样式的窗口没有重定向表面，
///    输入法候选窗和组合串就挂不上去，表现就是「按字母直接上屏」。
/// 2) 中文键盘布局下，输入框获得焦点时把输入法从英文态掰回中文态。Windows 会按窗口记住
///    每个程序的输入法开关，某些窗口会一直是英文态，不主动开就一直上屏英文字母。
/// </summary>
internal static class ImeSupport
{
    private const int GwlExStyle = -20;
    private const long WsExNoRedirectionBitmap = 0x00200000L;
    private const uint IaceDefault = 0x0010;
    private const int KlidChinese = 0x0804;
    private const int KlidChineseTaiwan = 0x0404;
    private const int KlidChineseHongKong = 0x0C04;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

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

    /// <summary>窗口创建后调用：去掉无重定向表面，并把输入法上下文绑到窗口上。</summary>
    public static void AttachWindow(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = window.TryGetPlatformHandle()?.Handle;
        if (handle is null || handle.Value == IntPtr.Zero) return;

        try
        {
            var exStyle = (long)GetWindowLongPtr(handle.Value, GwlExStyle);
            if ((exStyle & WsExNoRedirectionBitmap) != 0)
                SetWindowLongPtr(handle.Value, GwlExStyle, (IntPtr)(exStyle & ~WsExNoRedirectionBitmap));

            ImmAssociateContextEx(handle.Value, IntPtr.Zero, IaceDefault);
        }
        catch { }
    }

    /// <summary>输入框获得焦点时调用：中文布局且输入法关着，就打开它。</summary>
    public static void EnsureChineseOnFocus(TextBox box)
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = (TopLevel.GetTopLevel(box))?.TryGetPlatformHandle()?.Handle;
        if (handle is null || handle.Value == IntPtr.Zero) return;

        try
        {
            _ = GetWindowThreadProcessId(handle.Value, out _);
            var layout = (int)(long)GetKeyboardLayout(0) & 0xFFFF;
            if (layout != KlidChinese && layout != KlidChineseTaiwan && layout != KlidChineseHongKong) return;

            var imc = ImmGetContext(handle.Value);
            if (imc == IntPtr.Zero) return;
            if (!ImmGetOpenStatus(imc)) ImmSetOpenStatus(imc, true);
            ImmReleaseContext(handle.Value, imc);
        }
        catch { }
    }
}

