using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Quartzcraft.Views.Dialogs;

/// <summary>
/// 对话框基类：统一的标题 / 滚动正文 / 底部按钮区，Esc 关闭、Enter 触发主按钮。
/// 所有对话框都用代码构建，避免 XAML 与后台代码分散。
/// </summary>
public abstract class DialogBase : Window
{
    protected StackPanel Body { get; } = new() { Spacing = 14 };

    private readonly StackPanel _footer;
    private readonly TextBlock _status;
    protected Button? PrimaryButton { get; private set; }

    protected DialogBase(string title, string? subtitle = null, double width = 500)
    {
        Title = title;
        Width = width;
        CanResize = false;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Ui.Res("AppBrush");

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeight.Bold });
        if (!string.IsNullOrEmpty(subtitle))
            header.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = Ui.Res("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

        _footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _status = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Ui.Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300,
        };

        var footerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        footerGrid.Children.Add(_status);
        Grid.SetColumn(_footer, 1);
        footerGrid.Children.Add(_footer);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22, 20, 22, 18) };
        root.Children.Add(header);
        var scroll = new ScrollViewer
        {
            Content = Body,
            Margin = new Thickness(0, 16, -6, 0),
            Padding = new Thickness(0, 0, 6, 0),
            MaxHeight = 560,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Grid.SetRow(footerGrid, 2);
        footerGrid.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(footerGrid);
        Content = root;

        // 弹窗也走圆角无边框：系统白框在深色主题下非常突兀
        Quartzcraft.Views.Chrome.WindowFx.MakeCard(this, 15, resizable: false, shadow: 16);

        // 没有系统标题栏了，标题区就是拖动区
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
        header.Cursor = new Cursor(StandardCursorType.SizeAll);

        Opened += (_, _) =>
        {
            if (!Anim.Enabled) return;
            Opacity = 0;
            Transitions = new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(120),
                    Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
                },
            };
            // 内容再轻微上浮 + 放大一点点：只有整窗淡入的话，弹窗像「凭空出现」，
            // 加这一下能明确告诉眼睛「它从下面长出来了」，也不至于晃眼。
            var surface = Content as Control;
            if (surface is not null)
            {
                surface.Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.TransformOperationsTransition
                    {
                        Property = RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(240),
                        Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
                    },
                };
                surface.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(14px) scale(0.96)");
            }
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Opacity = 1;
                if (surface is not null)
                    surface.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(0px) scale(1)");
            }, Avalonia.Threading.DispatcherPriority.Render);
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    protected void SetStatus(string? text)
    {
        _status.Text = text ?? "";
    }

    protected Button AddFooter(string text, Func<Task> action, bool primary = false, bool danger = false)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = primary ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = primary ? Brushes.White : danger ? Ui.Res("DangerBrush") : Ui.Res("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            },
            Classes = { primary ? "primary" : "ghost" },
            Padding = new Thickness(16, 8),
            MinWidth = 84,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex)
            {
                SetStatus(ex.Message);
                Toast.Show(this, ex.Message, ToastKind.Error, 5000);
            }
        };
        if (primary) PrimaryButton = button;
        _footer.Children.Add(button);
        return button;
    }

    protected void AddCancel(string text = "取消") => AddFooter(text, () =>
    {
        Close();
        return Task.CompletedTask;
    });

    // ------------------------------------------------------------ 常用表单控件

    protected static StackPanel Field(string label, Control input, string? hint = null)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Ui.Res("TextSecondaryBrush") });
        panel.Children.Add(input);
        if (!string.IsNullOrEmpty(hint))
            panel.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = Ui.Res("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
        return panel;
    }

    protected static TextBox Input(string? text = null, string? watermark = null) => new()
    {
        Text = text ?? "",
        Watermark = watermark,
        MinHeight = 34,
    };

    protected static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = FontWeight.SemiBold,
        Foreground = Ui.Res("TextMutedBrush"),
        Margin = new Thickness(0, 4, 0, 0),
    };

    protected static CheckBox Check(string text, bool value) => new()
    {
        Content = text,
        IsChecked = value,
        FontSize = 12.5,
    };

    protected static TextBox LogBox(double height = 120) => new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = height,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, 'Noto Sans Mono', monospace"),
        FontSize = 11,
    };
}
