using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Quartzcraft;

/// <summary>界面用的内联图标（24×24 几何路径），直接作为 Shape 使用，尺寸与颜色可绑定。</summary>
public sealed class IconShape : Shape
{
    public static readonly StyledProperty<string?> IconPathProperty =
        AvaloniaProperty.Register<IconShape, string?>(nameof(IconPath));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<IconShape, double>(nameof(IconSize), 18.0);

    /// <summary>图标颜色。Shape 本身用 Fill，这里提供一个语义化别名，XAML 与代码都能用。</summary>
    public static readonly StyledProperty<IBrush?> IconBrushProperty =
        AvaloniaProperty.Register<IconShape, IBrush?>(nameof(IconBrush));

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

    public IconShape()
    {
        Stretch = Stretch.Uniform;
        Width = Height = 18;
        UpdateData();
    }

    static IconShape()
    {
        IconPathProperty.Changed.AddClassHandler<IconShape>((s, _) => s.UpdateData());
        IconBrushProperty.Changed.AddClassHandler<IconShape>((s, e) => s.Fill = e.NewValue as IBrush);
        IconSizeProperty.Changed.AddClassHandler<IconShape>((s, e) =>
        {
            var size = e.NewValue as double? ?? 18;
            s.Width = s.Height = size;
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

    protected override Geometry? CreateDefiningGeometry() => _geometry;
}
