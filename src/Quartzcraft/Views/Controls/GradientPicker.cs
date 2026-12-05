using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 渐变取色器：上排色相（0~360°），下排明度（暗→纯色→白）。
/// 拖动任意一条都会实时更新 <see cref="Color"/> 并触发 <see cref="ColorChanged"/>。
///
/// 用 HSL 而不是 HSV：预设色板里的「淡蓝」需要较低饱和度 + 较高明度，
/// HSL 的两个滑块更直观，也更容易取到不发灰的浅色。
/// </summary>
public sealed class GradientPicker : Control
{
    private const double BarHeight = 22;
    private const double Gap = 10;

    private double _hue = 210;
    private double _lightness = 0.62;
    private double _saturation = 0.72;
    private bool _dragHue;
    private bool _dragLight;

    public event Action<Color>? ColorChanged;

    public Color Color => ColorFromHsl(_hue, _saturation, _lightness);

    public string Hex => $"#{Color.R:X2}{Color.G:X2}{Color.B:X2}";

    public GradientPicker()
    {
        Height = BarHeight * 2 + Gap + 12;
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = false;
    }

    /// <summary>用外部颜色初始化（例如当前强调色）。</summary>
    public void SetColor(Color c)
    {
        RgbToHsl(c, out _hue, out _saturation, out _lightness);
        if (_saturation < 0.18) _saturation = 0.18;   // 灰阶时色相无意义，给个下限免得拖动没反应
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var w = Math.Max(40, Bounds.Width);
        var top = new Rect(0, 0, w, BarHeight);
        var bottom = new Rect(0, BarHeight + Gap, w, BarHeight);

        var hueBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(ColorFromHsl(0, _saturation, _lightness), 0),
                new GradientStop(ColorFromHsl(60, _saturation, _lightness), 1.0 / 6),
                new GradientStop(ColorFromHsl(120, _saturation, _lightness), 2.0 / 6),
                new GradientStop(ColorFromHsl(180, _saturation, _lightness), 3.0 / 6),
                new GradientStop(ColorFromHsl(240, _saturation, _lightness), 4.0 / 6),
                new GradientStop(ColorFromHsl(300, _saturation, _lightness), 5.0 / 6),
                new GradientStop(ColorFromHsl(360, _saturation, _lightness), 1),
            },
        };
        context.DrawRectangle(hueBrush, null, top, 6, 6);

        var pure = ColorFromHsl(_hue, _saturation, 0.5);
        var shadeBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Colors.Black, 0),
                new GradientStop(pure, 0.5),
                new GradientStop(Colors.White, 1),
            },
        };
        context.DrawRectangle(shadeBrush, null, bottom, 6, 6);

        // 滑块：色相位置 + 明度位置，白圈 + 阴影保证任何底色上都看得见。
        var hx = Math.Clamp(_hue / 360.0, 0, 1) * w;
        var lx = Math.Clamp(_lightness / 0.9, 0, 1) * w;
        DrawKnob(context, hx, BarHeight / 2);
        DrawKnob(context, lx, BarHeight + Gap + BarHeight / 2);

        // 底部小色块 + 十六进制，方便确认取到什么颜色。
        var swatch = new Rect(0, BarHeight * 2 + Gap + 10, 26, 14);
        context.DrawRectangle(new SolidColorBrush(Color), new Pen(new SolidColorBrush(Color.Parse("#33000000")), 1), swatch, 3, 3);
    }

    private static void DrawKnob(DrawingContext ctx, double x, double y)
    {
        ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#66000000")), null, new Point(x, y + 1), 8, 8);
        ctx.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(Color.Parse("#55000000")), 1), new Point(x, y), 7, 7);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var p = e.GetPosition(this);
        _dragHue = p.Y <= BarHeight + 4;
        _dragLight = p.Y >= BarHeight + Gap - 4;
        if (_dragHue || _dragLight)
        {
            e.Pointer.Capture(this);
            Apply(p);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragHue && !_dragLight) return;
        Apply(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragHue && !_dragLight) return;
        _dragHue = _dragLight = false;
        e.Pointer.Capture(null);
    }

    private void Apply(Point p)
    {
        var w = Math.Max(1, Bounds.Width);
        var t = Math.Clamp(p.X / w, 0, 1);
        if (_dragHue) _hue = t * 360;
        else _lightness = 0.05 + t * 0.85;

        InvalidateVisual();
        ColorChanged?.Invoke(Color);
    }

    private static Color ColorFromHsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360;
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        var m = l - c / 2;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        var r = c.R / 255.0;
        var g = c.G / 255.0;
        var b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;

        l = (max + min) / 2;
        if (d < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }
        s = d / (1 - Math.Abs(2 * l - 1));
        h = max switch
        {
            _ when Math.Abs(max - r) < 1e-9 => 60 * (((g - b) / d) % 6),
            _ when Math.Abs(max - g) < 1e-9 => 60 * ((b - r) / d + 2),
            _ => 60 * ((r - g) / d + 4),
        };
        if (h < 0) h += 360;
    }
}