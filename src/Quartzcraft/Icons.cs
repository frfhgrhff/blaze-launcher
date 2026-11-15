using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Quartzcraft;

/// <summary>
/// 界面用的内联图标（24×24 几何路径）。
///
/// 默认按「线性图标」渲染：只描边、不填充，圆头圆角，视觉重量更轻，和现代启动器的侧栏更搭。
/// 少数本身就是实心几何的图标（窗口按钮、更多/暂停这类小方点）走 <see cref="Ico.IsSolid"/> 的白名单，
/// 仍然填充，否则描边会把一根 1.6 单位的细条画成两根线，反而糊成一团。
/// </summary>
public sealed class IconShape : Shape
{
    public static readonly StyledProperty<string?> IconPathProperty =
        AvaloniaProperty.Register<IconShape, string?>(nameof(IconPath));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<IconShape, double>(nameof(IconSize), 18.0);

    /// <summary>图标颜色。Shape 本身用 Fill / Stroke，这里提供一个语义化别名，XAML 与代码都能用。</summary>
    public static readonly StyledProperty<IBrush?> IconBrushProperty =
        AvaloniaProperty.Register<IconShape, IBrush?>(nameof(IconBrush));

    /// <summary>强制实心渲染（默认按路径自动判断）。</summary>
    public static readonly StyledProperty<bool?> FilledProperty =
        AvaloniaProperty.Register<IconShape, bool?>(nameof(Filled));

    private Geometry? _geometry;

    public string? IconPath
    {
        get => GetValue(IconPathProperty);
        set => SetValue(IconPathProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public IBrush? IconBrush
    {
        get => GetValue(IconBrushProperty);
        set => SetValue(IconBrushProperty, value);
    }

    public bool? Filled
    {
        get => GetValue(FilledProperty);
        set => SetValue(FilledProperty, value);
    }

    public IconShape()
    {
        Stretch = Stretch.Uniform;
        StrokeLineCap = PenLineCap.Round;
        StrokeJoin = PenLineJoin.Round;
        Width = Height = 18;
        IsHitTestVisible = false;
        UpdateData();
        UpdatePaint();
    }

    static IconShape()
    {
        IconPathProperty.Changed.AddClassHandler<IconShape>((s, _) => { s.UpdateData(); s.UpdatePaint(); });
        IconBrushProperty.Changed.AddClassHandler<IconShape>((s, _) => s.UpdatePaint());
        FilledProperty.Changed.AddClassHandler<IconShape>((s, _) => s.UpdatePaint());
        IconSizeProperty.Changed.AddClassHandler<IconShape>((s, e) =>
        {
            var size = e.NewValue as double? ?? 18;
            s.Width = s.Height = size;
            s.UpdatePaint();
            s.InvalidateMeasure();
        });
    }

    private void UpdateData()
    {
        _geometry = null;
        if (!string.IsNullOrWhiteSpace(IconPath))
        {
            try { _geometry = Geometry.Parse(IconPath); } catch { _geometry = null; }
        }
        InvalidateVisual();
    }

    private void UpdatePaint()
    {
        var brush = IconBrush;
        var solid = Filled ?? Ico.IsSolid(IconPath);
        if (solid)
        {
            Fill = brush;
            Stroke = null;
        }
        else
        {
            Fill = null;
            Stroke = brush;
            // Shape 的笔宽会跟着 Stretch 一起缩放：按 24 单位坐标系反算，
            // 保证任何尺寸下屏幕上的线宽都稳定在 1.5px 左右，小图标不会细到看不见。
            var size = Math.Max(8, IconSize);
            StrokeThickness = Math.Clamp(1.55 * 24.0 / size, 1.15, 3.2);
        }
        InvalidateVisual();
    }

    protected override Geometry? CreateDefiningGeometry() => _geometry;
}
