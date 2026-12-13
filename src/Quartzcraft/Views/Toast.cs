using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Quartzcraft.Views;

public enum ToastKind { Info, Success, Error, Warning }

/// <summary>右下角浮出的轻提示，淡入后自动消失。</summary>
public static class Toast
{
    public static void Show(TopLevel? host, string message, ToastKind kind = ToastKind.Info, int durationMs = 3600)
    {
        if (host is not Window window) return;
        Dispatcher.UIThread.Post(() => ShowCore(window, message, kind, durationMs));
    }

    public static void Show(Control? anyChild, string message, ToastKind kind = ToastKind.Info, int durationMs = 3600)
    {
        var window = anyChild is null ? null : TopLevel.GetTopLevel(anyChild) as Window;
        Show(window, message, kind, durationMs);
    }

    private static void ShowCore(Window window, string message, ToastKind kind, int durationMs)
    {
        var (icon, brushKey) = kind switch
        {
            ToastKind.Success => (Ico.Check, "SuccessBrush"),
            ToastKind.Error => (Ico.Warn, "DangerBrush"),
            ToastKind.Warning => (Ico.Warn, "WarningBrush"),
            _ => (Ico.Info, "AccentBrush"),
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        panel.Children.Add(Ui.Icon(icon, 15, brushKey));
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19.4,   // 中文长句需要更宽松的行高
            MaxWidth = 380,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var toast = new Border
        {
            Background = Ui.Res("PanelBrush"),
            BorderBrush = Ui.Res("BorderBrushBase"),
            BorderThickness = new Thickness(1, 1, 1, 3),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 11),
            Margin = new Thickness(0, 0, 26, 26),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = panel,
            Opacity = 0,
            RenderTransform = new TranslateTransform(0, 12),
            ZIndex = 999,
        };

        if (window.Content is not Panel root)
        {
            root = new Panel();
            if (window.Content is Control existing) root.Children.Add(existing);
            window.Content = root;
        }
        root.Children.Add(toast);

        _ = RunAsync(toast, root, durationMs);
    }

    private static async Task RunAsync(Border toast, Panel root, int durationMs)
    {
        try
        {
            var trans = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) },
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(240) },
            };
            toast.Transitions = trans;
            await Task.Delay(20);
            toast.Opacity = 1;
            toast.RenderTransform = new TranslateTransform(0, 0);
            await Task.Delay(durationMs);
            toast.Opacity = 0;
            toast.RenderTransform = new TranslateTransform(0, 8);
            await Task.Delay(240);
        }
        finally
        {
            root.Children.Remove(toast);
        }
    }
}
