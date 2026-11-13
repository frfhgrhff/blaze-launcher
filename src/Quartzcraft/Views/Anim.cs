using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace Quartzcraft.Views;

/// <summary>界面切换 / 元素出现的统一动画。设置里关掉「界面动画」后全部变成瞬时切换。</summary>
public static class Anim
{
    public static bool Enabled { get; set; } = true;

    /// <summary>页面切入：淡入 + 轻微上移。</summary>
    public static void Enter(Control control, double offsetY = 10, int durationMs = 230)
    {
        if (!Enabled) return;
        try
        {
            control.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(durationMs * 0.7) },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                    Easing = new CubicEaseOut(),
                },
            };
            control.Opacity = 0;
            control.RenderTransform = TransformOperations.Parse($"translateY({offsetY:0.#}px)");
            Dispatcher.UIThread.Post(() =>
            {
                control.Opacity = 1;
                control.RenderTransform = TransformOperations.Parse("translateY(0px)");
            }, DispatcherPriority.Render);
        }
        catch { }
    }

    /// <summary>一组卡片依次淡入（列表项错开出现）。</summary>
    public static void Stagger(Control parent, double offsetY = 12, int durationMs = 260, int staggerMs = 26)
    {
        if (!Enabled || parent is not Panel panel) return;
        var index = 0;
        foreach (var child in panel.Children)
        {
            if (child is not Control control) continue;
            var delay = index * staggerMs;
            index++;
            if (index > 14) break;   // 列表很长时后面的不再等，避免看起来像卡顿
            control.Opacity = 0;
            control.RenderTransform = TransformOperations.Parse($"translateY({offsetY:0.#}px)");
            var captured = control;
            var wait = delay;
            _ = AnimateAsync(captured, wait, durationMs);
        }
    }

    private static async System.Threading.Tasks.Task AnimateAsync(Control control, int delayMs, int durationMs)
    {
        try
        {
            control.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(durationMs) },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                    Easing = new CubicEaseOut(),
                },
            };
            if (delayMs > 0) await System.Threading.Tasks.Task.Delay(delayMs);
            control.Opacity = 1;
            control.RenderTransform = TransformOperations.Parse("translateY(0px)");
        }
        catch { }
    }

    /// <summary>强调一下某个控件（比如刚安装完跳到实例）。</summary>
    public static void Pulse(Control control)
    {
        if (!Enabled) return;
        try
        {
            control.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) },
            };
            control.Opacity = 0.35;
            Dispatcher.UIThread.Post(() => control.Opacity = 1, DispatcherPriority.Render);
        }
        catch { }
    }
}
