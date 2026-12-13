using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;

namespace Quartzcraft.Views;

/// <summary>代码构建界面时用到的小部件工厂。</summary>
public static class Ui
{
    /// <summary>显示用版本号（取自程序集，免得每版都手工改一堆文案）。</summary>
    public static string AppVersion
    {
        get
        {
            var v = typeof(Ui).Assembly.GetName().Version;
            return v is null ? "1.1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static IBrush Res(string key)
    {
        if (Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b)
            return b;
        return Brushes.Transparent;
    }

    private static readonly System.Collections.Generic.Dictionary<string, Avalonia.Media.Imaging.Bitmap?> AssetCache = new();

    /// <summary>从打包资源里取图片（相对 Assets/ 的路径，例如 "icons/fabric.png"）。</summary>
    public static Avalonia.Media.Imaging.Bitmap? Img(string relative)
    {
        lock (AssetCache)
        {
            if (AssetCache.TryGetValue(relative, out var cached)) return cached;
            Avalonia.Media.Imaging.Bitmap? bmp = null;
            try
            {
                var uri = new Uri("avares://BreezeLauncher/Assets/" + relative);
                using var stream = Avalonia.Platform.AssetLoader.Open(uri);
                bmp = new Avalonia.Media.Imaging.Bitmap(stream);
            }
            catch { }
            AssetCache[relative] = bmp;
            return bmp;
        }
    }

    /// <summary>内置默认壁纸（编译进 exe 的 Assets/wallpaper/breeze-default.jpg，取不到返回 null）。</summary>
    public static Avalonia.Media.Imaging.Bitmap? DefaultWallpaper => Img("wallpaper/breeze-default.jpg");

    /// <summary>一个固定尺寸的图标图片，取不到就返回空（不会撑破布局）。</summary>
    public static Control AssetIcon(string relative, double size)
    {
        var bmp = Img(relative);
        if (bmp is null) return new Panel { Width = size, Height = size };
        var img = new Image
        {
            Source = bmp,
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapInterpolationMode(img, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
        return img;
    }

    public static IconShape Icon(string path, double size = 18, string brushKey = "TextSecondaryBrush") => new()
    {
        IconPath = path,
        IconSize = size,
        IconBrush = Res(brushKey),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    public static TextBlock Text(string text, double size = 13, string? brushKey = null, FontWeight? weight = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brushKey is null ? Res("TextPrimaryBrush") : Res(brushKey),
        FontWeight = weight ?? FontWeight.Normal,
        TextWrapping = TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Wrap(string text, double size = 13, string? brushKey = "TextSecondaryBrush") => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brushKey is null ? Res("TextPrimaryBrush") : Res(brushKey),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19.4,   // 中文长句需要更宽松的行高
    };

    public static Button Button(string text, Action<Button> onClick, bool accent = false, IconShape? icon = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (icon is not null) content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = content,
            Classes = { accent ? "primary" : "ghost" },
        };
        button.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        button.Click += (_, _) => onClick(button);
        return button;
    }

    public static Border Pill(string text, string? brushKey = "TextSecondaryBrush", string? bgKey = "Panel2Brush")
    {
        return new Border
        {
            Classes = { "pill" },
            Background = bgKey is null ? Brushes.Transparent : Res(bgKey),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                Foreground = brushKey is null ? Res("TextPrimaryBrush") : Res(brushKey),
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static Border Card(Control child, string? padding = null)
    {
        var border = new Border { Classes = { "card" } };
        if (padding is not null) border.Padding = Thickness.Parse(padding);
        border.Child = child;
        return border;
    }

    public static Border Card2(Control child)
    {
        var border = new Border { Classes = { "card2" } };
        border.Child = child;
        return border;
    }

    public static Control Spacer() => new Border { Height = 1, Background = Brushes.Transparent };

    public static Control HSpacer(double width = 8) => new Border { Width = width, Background = Brushes.Transparent };

    public static Control Hairline() => new Border { Classes = { "hairline" }, Margin = new Thickness(0, 10) };

    public static Border Round(Control child, double radius, IBrush brush) => new()
    {
        CornerRadius = new CornerRadius(radius),
        Background = brush,
        Child = child,
    };

    public static Control EmptyState(string icon, string title, string? subtitle = null, string? actionText = null, Action<Button>? action = null)
    {
        var panel = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 28),
            // 不假设容器一定很宽：窄栏（如 330px 的左列表）里文字要能自己收缩。
            MaxWidth = 380,
        };
        panel.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = Res("Panel2Brush"),
            Child = Icon(icon, 20, "TextSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21.7,   // 中文长句需要更宽松的行高
            TextAlignment = TextAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = Res("TextSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18.6,   // 中文长句需要更宽松的行高
                TextAlignment = TextAlignment.Center,
            });
        }
        if (actionText is not null && action is not null)
        {
            var b = Button(actionText, action, accent: true, icon: Icon(Ico.Plus, 14, "TextPrimaryBrush"));
            b.HorizontalAlignment = HorizontalAlignment.Center;
            b.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(b);
        }
        return panel;
    }

    public static ProgressBar Bar(double percent, double height = 6) => new()
    {
        Minimum = 0,
        Maximum = 100,
        Value = Math.Clamp(percent, 0, 100),
        Height = height,
        MinHeight = height,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    public static string Ellipsis(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..Math.Max(0, max - 1)] + "…";
    }

    // ---------------------------------------------------------------- 加载占位

    /// <summary>
    /// 骨架屏：一个带柔和脉动的占位块。
    ///
    /// 为什么需要它：
    /// 之前页面在异步加载时是**完全空白**的，用户不知道是卡住了还是在加载。
    /// 参考 Modrinth App 的做法 —— 用「即将出现的内容形状」占位，
    /// 既说明「正在加载」，也避免内容突然跳出造成的跳动感。
    ///
    /// 动画用透明度呼吸（0.5 ↔ 1.0），比横扫式 shimmer 省 CPU，
    /// 在虚拟机和低配机器上也不会掉帧。
    /// </summary>
    public static Control Skeleton(double width = 0, double height = 14, double radius = 6)
    {
        var block = new Border
        {
            Width = width > 0 ? width : double.NaN,
            Height = height,
            CornerRadius = new CornerRadius(radius),
            Background = Res("Panel2Brush"),
            Opacity = 0.55,
            HorizontalAlignment = width > 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
        };

        // 呼吸动画：无限循环，0.45 ↔ 0.85
        var anim = new Avalonia.Animation.Animation
        {
            Duration = TimeSpan.FromMilliseconds(900),
            IterationCount = Avalonia.Animation.IterationCount.Infinite,
            PlaybackDirection = Avalonia.Animation.PlaybackDirection.Alternate,
            Children =
            {
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(0),
                    Setters = { new Avalonia.Styling.Setter(Avalonia.Visual.OpacityProperty, 0.45) },
                },
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(1),
                    Setters = { new Avalonia.Styling.Setter(Avalonia.Visual.OpacityProperty, 0.85) },
                },
            },
        };
        _ = anim.RunAsync(block);
        return block;
    }

    /// <summary>
    /// 列表骨架屏：N 行「图标 + 两行文字」的占位，模拟真实列表项形状。
    /// 加载完成前先用它占位，内容出现时布局不会跳。
    /// </summary>
    public static Control SkeletonList(int rows = 5)
    {
        var stack = new StackPanel { Spacing = 10 };
        for (var i = 0; i < rows; i++)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

            row.Children.Add(Skeleton(34, 34, 8));

            var text = new StackPanel { Spacing = 6, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            // 每行宽度略有差异，看起来更像真实内容
            text.Children.Add(Skeleton(160 + (i % 3) * 40, 12, 4));
            text.Children.Add(Skeleton(100 + (i % 2) * 50, 10, 4));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            stack.Children.Add(row);
        }
        return stack;
    }

    /// <summary>加载中的一行提示（不占大块空间，用于局部刷新）。</summary>
    public static Control LoadingLine(string text = "加载中…")
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 8),
        };
        row.Children.Add(Skeleton(14, 14, 7));
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = Res("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }
}
