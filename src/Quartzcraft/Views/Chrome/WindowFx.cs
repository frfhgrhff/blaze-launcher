using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Quartzcraft.Views.Chrome;

/// <summary>
/// 无边框圆角窗体外壳。
///
/// 为什么要自己画：Windows 10 的 DWM 不会给普通窗口做圆角，只有 Win11 才有；
/// 而只要保留系统标题栏，深浅主题下都会出现一条和界面不搭的白/黑边。
/// 所以这里统一走「窗口透明 + 内层圆角卡片」的路子：
///   · 系统装饰全部关掉，不再有那条白框；
///   · 圆角由内层 Border 画，任何系统版本都一致；
///   · 拖动、双击最大化、八向缩放由这里补上（系统装饰关掉后原生就没这些了）。
/// </summary>
public static class WindowFx
{
    public const double CardRadius = 14;

    private sealed class Shell
    {
        public Border Card = null!;
        public double Radius;
        public double Shadow;
        public bool Resizable;
        public Rect RestoreBounds;
        public bool Maximized;
    }

    private static readonly ConditionalWeakTable<Window, Shell> Shells = new();

    // ------------------------------------------------------------------ Win32 圆角

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr obj);

    /// <summary>
    /// 是否使用「不透明窗口 + Win32 圆角区域」的外壳。
    ///
    /// 为什么默认是不透明：Avalonia 在 Windows 上实现真透明窗口时会给窗口加
    /// <c>WS_EX_NOREDIRECTIONBITMAP</c>，这种窗口没有重定向表面，输入法的候选窗与
    /// 组合字符串无法附着 —— 表现就是「只有在这个程序里打不出中文」。
    /// 改成不透明窗口后用 SetWindowRgn 裁出圆角，外观一致但输入法完全正常。
    /// 想要「透过启动器看桌面」的用户可以在设置里显式打开透明模式。
    /// </summary>
    public static bool UseOpaqueShell { get; set; } = true;

    private static void ApplyRegion(Window window, double radius)
    {
        if (!OperatingSystem.IsWindows()) return;
        IntPtr handle;
        try { handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; }
        catch { return; }
        if (handle == IntPtr.Zero) return;

        var bounds = window.Bounds;
        var scale = window.RenderScaling <= 0 ? 1 : window.RenderScaling;
        var w = (int)Math.Round(bounds.Width * scale);
        var h = (int)Math.Round(bounds.Height * scale);
        if (w <= 2 || h <= 2) return;

        var r = (int)Math.Round(Math.Max(0, radius) * scale);
        // 右/下是开区间，所以 +1；椭圆直径 = 2r
        var hRgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r * 2, r * 2);
        if (hRgn == IntPtr.Zero) return;
        if (SetWindowRgn(handle, hRgn, true) == 0)
        {
            DeleteObject(hRgn);   // 设置失败时 region 归我们释放
        }
    }

    /// <summary>把窗口内容包进圆角卡片，并去掉系统标题栏。</summary>
    public static void MakeCard(Window window, double radius = CardRadius, bool resizable = false, double shadow = 0)
    {
        if (Shells.TryGetValue(window, out _)) return;

        var content = window.Content as Control;
        window.Content = null;   // 先摘下来，否则 Border 里塞不进去（控件已有父级）
        window.SystemDecorations = SystemDecorations.None;
        window.ExtendClientAreaToDecorationsHint = false;

        // 不透明模式下窗口没有外部阴影空间，卡片直接铺满，圆角交给 SetWindowRgn
        if (UseOpaqueShell) shadow = 0;

        if (UseOpaqueShell)
        {
            window.TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
            window.Background = Ui.Res("AppBrush");
        }
        else
        {
            window.TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            window.Background = Brushes.Transparent;
        }

        var inner = new Panel();
        if (content is not null) inner.Children.Add(content);

        var card = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = Ui.Res("AppBrush"),
            BorderBrush = Ui.Res("BorderBrushBase"),
            BorderThickness = new Thickness(UseOpaqueShell ? 0 : 1),
            ClipToBounds = true,
            Margin = new Thickness(shadow),
            Child = inner,
        };
        if (shadow > 0)
        {
            card.BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = shadow * 2.2,
                OffsetY = shadow * 0.55,
                Color = Color.FromArgb(120, 0, 0, 0),
            });
            if (!double.IsNaN(window.Width) && !double.IsInfinity(window.Width))
                window.Width += shadow * 2;
        }

        var root = new Panel { Background = Brushes.Transparent };
        root.Children.Add(card);
        if (resizable) AddGrips(root, window);

        window.Content = root;
        var shell = new Shell { Card = card, Radius = radius, Shadow = shadow, Resizable = resizable };
        Shells.Add(window, shell);

        // 主题切换后卡片底色要跟着变（DynamicResource 在代码里得手动续）
        window.ActualThemeVariantChanged += (_, _) =>
        {
            card.Background = Ui.Res("AppBrush");
            card.BorderBrush = Ui.Res("BorderBrushBase");
            if (UseOpaqueShell) window.Background = Ui.Res("AppBrush");
        };

        if (UseOpaqueShell)
        {
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() => ApplyRegion(window, shell.Maximized ? 0 : radius), DispatcherPriority.Loaded);
            window.SizeChanged += (_, _) => ApplyRegion(window, shell.Maximized ? 0 : radius);
        }

        window.Opened += (_, _) => ImeSupport.AttachWindow(window);
    }

    public static bool IsMaximized(Window window) =>
        Shells.TryGetValue(window, out var shell) && shell.Maximized;

    /// <summary>换掉卡片底色（壁纸模式下需要半透明）。</summary>
    public static void SetSurface(Window window, IBrush brush)
    {
        if (Shells.TryGetValue(window, out var shell)) shell.Card.Background = brush;
    }

    /// <summary>
    /// 开启系统亚克力模糊。Win11 有效，Win10/其它平台会静默退化成普通透明，
    /// 所以调用方仍需自己画模糊壁纸作为兜底。
    /// </summary>
    public static void EnableAcrylic(Window window, bool on)
    {
        try
        {
            // 不透明外壳下绝不能退回 Transparent：窗口一旦走透明路径就没有重定向表面，
            // 输入法候选窗会挂不上，中文会打不出来。壁纸的模糊在 UI 层自己画。
            if (UseOpaqueShell)
            {
                window.TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
                window.Background = Ui.Res("AppBrush");
                return;
            }

            window.TransparencyLevelHint = on
                ? new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Transparent }
                : new[] { WindowTransparencyLevel.Transparent };
        }
        catch { }
    }

    /// <summary>最大化前记录的窗口位置尺寸；没最大化过就返回 null。</summary>
    public static Rect? RestoreBoundsOf(Window window) =>
        Shells.TryGetValue(window, out var shell) && shell.Maximized ? shell.RestoreBounds : null;

    /// <summary>最大化 / 还原。不用 WindowState，避免透明窗口盖住任务栏。</summary>
    public static void ToggleMaximize(Window window)
    {
        if (!Shells.TryGetValue(window, out var shell))
        {
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        if (shell.Maximized)
        {
            shell.Maximized = false;
            shell.Card.CornerRadius = new CornerRadius(shell.Radius);
            shell.Card.Margin = new Thickness(shell.Shadow);
            var b = shell.RestoreBounds;
            if (b.Width > 100 && b.Height > 100)
            {
                window.Width = b.Width;
                window.Height = b.Height;
                window.Position = new PixelPoint((int)b.X, (int)b.Y);
            }
            if (UseOpaqueShell) Dispatcher.UIThread.Post(() => ApplyRegion(window, shell.Radius), DispatcherPriority.Loaded);
            return;
        }

        shell.RestoreBounds = new Rect(window.Position.X, window.Position.Y, window.Width, window.Height);
        shell.Maximized = true;
        shell.Card.CornerRadius = new CornerRadius(0);
        shell.Card.Margin = new Thickness(0);
        if (UseOpaqueShell) ApplyRegion(window, 0);

        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        window.Width = area.Width / scale;
        window.Height = area.Height / scale;
        window.Position = area.Position;
    }

    /// <summary>当前窗口内容根节点（Toast 之类要往里塞浮层的用它）。</summary>
    public static Panel? ContentRoot(Window window) => window.Content as Panel;

    // ------------------------------------------------------------ 八向缩放

    private const double GripThickness = 5;
    private const double CornerSize = 12;

    private static void AddGrips(Panel root, Window window)
    {
        void Grip(HorizontalAlignment h, VerticalAlignment v, int dir, StandardCursorType cursor)
        {
            var border = new Border
            {
                Background = Brushes.Transparent,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Cursor = new Cursor(cursor),
                ZIndex = 50,
            };

            var horizontalEdge = v == VerticalAlignment.Top || v == VerticalAlignment.Bottom;
            if (h == HorizontalAlignment.Stretch) border.Height = GripThickness;
            else if (v == VerticalAlignment.Stretch) border.Width = GripThickness;
            else { border.Width = CornerSize; border.Height = CornerSize; }
            if (h == HorizontalAlignment.Stretch && v != VerticalAlignment.Stretch)
                border.Margin = new Thickness(CornerSize, 0, CornerSize, 0);
            if (v == VerticalAlignment.Stretch && h != HorizontalAlignment.Stretch)
                border.Margin = new Thickness(0, CornerSize, 0, CornerSize);

            border.PointerPressed += (_, e) => BeginResize(window, dir, e);
            root.Children.Add(border);
        }

        Grip(HorizontalAlignment.Stretch, VerticalAlignment.Top, 1, StandardCursorType.SizeNorthSouth);
        Grip(HorizontalAlignment.Stretch, VerticalAlignment.Bottom, 2, StandardCursorType.SizeNorthSouth);
        Grip(HorizontalAlignment.Left, VerticalAlignment.Stretch, 4, StandardCursorType.SizeWestEast);
        Grip(HorizontalAlignment.Right, VerticalAlignment.Stretch, 8, StandardCursorType.SizeWestEast);
        Grip(HorizontalAlignment.Left, VerticalAlignment.Top, 5, StandardCursorType.TopLeftCorner);
        Grip(HorizontalAlignment.Right, VerticalAlignment.Top, 9, StandardCursorType.TopRightCorner);
        Grip(HorizontalAlignment.Left, VerticalAlignment.Bottom, 6, StandardCursorType.BottomLeftCorner);
        Grip(HorizontalAlignment.Right, VerticalAlignment.Bottom, 10, StandardCursorType.BottomRightCorner);
    }

    private static void BeginResize(Window window, int dir, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) return;
        if (Shells.TryGetValue(window, out var shell) && shell.Maximized) return;
        if (window.Content is not Control root) return;

        var startScreen = window.PointToScreen(e.GetPosition(window));
        var startWidth = window.Width;
        var startHeight = window.Height;
        var startPos = window.Position;
        var scale = window.RenderScaling <= 0 ? 1 : window.RenderScaling;
        var minWidth = window.MinWidth > 0 ? window.MinWidth : 720;
        var minHeight = window.MinHeight > 0 ? window.MinHeight : 480;

        var pointer = e.Pointer;
        var moved = false;

        void OnMoved(object? sender, PointerEventArgs args)
        {
            var now = window.PointToScreen(args.GetPosition(window));
            var dx = (now.X - startScreen.X) / scale;
            var dy = (now.Y - startScreen.Y) / scale;
            if (!moved && Math.Abs(dx) < 1 && Math.Abs(dy) < 1) return;
            moved = true;

            var left = dir is 4 or 5 or 6;
            var right = dir is 8 or 9 or 10;
            var top = dir is 1 or 5 or 9;
            var bottom = dir is 2 or 6 or 10;

            var width = startWidth;
            var height = startHeight;
            var x = startPos.X;
            var y = startPos.Y;

            if (right) width = Math.Max(minWidth, startWidth + dx);
            if (left)
            {
                width = Math.Max(minWidth, startWidth - dx);
                x = startPos.X + (int)((startWidth - width) * scale);
            }
            if (bottom) height = Math.Max(minHeight, startHeight + dy);
            if (top)
            {
                height = Math.Max(minHeight, startHeight - dy);
                y = startPos.Y + (int)((startHeight - height) * scale);
            }

            window.Width = width;
            window.Height = height;
            window.Position = new PixelPoint(x, y);
        }

        void OnReleased(object? sender, PointerReleasedEventArgs args)
        {
            pointer.Capture(null);
            root.PointerMoved -= OnMoved;
            root.PointerReleased -= OnReleased;
        }

        pointer.Capture(root);
        root.PointerMoved += OnMoved;
        root.PointerReleased += OnReleased;
    }
}
