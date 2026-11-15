using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Quartzcraft;

/// <summary>配色与设计令牌。深色为默认，浅色作为变体；强调色可由设置覆盖。</summary>
public static class Palettes
{
    public static readonly Color Emerald = Color.Parse("#3CC98C");

    public static readonly Color Ink = Color.Parse("#0B0F0D");
    public static readonly Color InkPanel = Color.Parse("#111613");
    public static readonly Color InkPanel2 = Color.Parse("#161C19");
    public static readonly Color InkElevated = Color.Parse("#1C2420");
    public static readonly Color InkBorder = Color.Parse("#24302B");
    public static readonly Color InkBorderSoft = Color.Parse("#1B2622");
    public static readonly Color TextPrimary = Color.Parse("#EDF5F1");
    public static readonly Color TextSecondary = Color.Parse("#9BAEA5");
    public static readonly Color TextMuted = Color.Parse("#65756E");

    public static readonly Color Paper = Color.Parse("#F4F7F5");
    public static readonly Color PaperPanel = Color.Parse("#FFFFFF");
    public static readonly Color PaperPanel2 = Color.Parse("#F7FAF8");
    public static readonly Color PaperElevated = Color.Parse("#FFFFFF");
    public static readonly Color PaperBorder = Color.Parse("#E2EAE6");
    public static readonly Color PaperBorderSoft = Color.Parse("#EEF4F1");
    public static readonly Color PaperTextPrimary = Color.Parse("#12201A");
    public static readonly Color PaperTextSecondary = Color.Parse("#5A6E65");
    public static readonly Color PaperTextMuted = Color.Parse("#8C9E96");

    public static readonly Color Danger = Color.Parse("#FF6B6B");
    public static readonly Color Warning = Color.Parse("#F2B34B");
    public static readonly Color Success = Color.Parse("#3CC98C");
    public static readonly Color Info = Color.Parse("#4A9DFF");

    // ---- 便捷静态属性（供代码里直接使用）
    public static IBrush PanelBrush => Get("PanelBrush", InkPanel);
    public static IBrush Panel2Brush => Get("Panel2Brush", InkPanel2);
    public static IBrush ElevatedBrush => Get("ElevatedBrush", InkElevated);
    public static IBrush BorderBrushBase => Get("BorderBrushBase", InkBorder);
    public static IBrush BorderBrushSoft => Get("BorderBrushSoft", InkBorderSoft);
    public static IBrush TextPrimaryBrush => Get("TextPrimaryBrush", TextPrimary);
    public static IBrush TextSecondaryBrush => Get("TextSecondaryBrush", TextSecondary);
    public static IBrush TextMutedBrush => Get("TextMutedBrush", TextMuted);
    public static IBrush AccentBrush => Get("AccentBrush", Emerald);
    public static IBrush AccentSoft => Get("AccentBrushSoft", Emerald);
    public static IBrush DangerBrush => Get("DangerBrush", Danger);
    public static IBrush WarningBrush => Get("WarningBrush", Warning);
    public static IBrush SuccessBrush => Get("SuccessBrush", Success);
    public static IBrush InfoBrush => Get("InfoBrush", Info);

    private static IBrush Get(string key, Color fallback)
    {
        if (Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b)
            return b;
        return new ImmutableSolidColorBrush(fallback);
    }
}

public static class ThemeInit
{
    private static bool _hooked;

    /// <summary>面板不透明度。设置壁纸后降到 0.15~1，让内容区能透出壁纸；没有壁纸时为 1。</summary>
    public static double SurfaceAlpha { get; private set; } = 1;

    public static void Install(Application app)
    {
        var r = app.Resources;

        // 圆角等与主题无关的令牌
        r["RadiusSm"] = new CornerRadius(8);
        r["RadiusMd"] = new CornerRadius(14);
        r["RadiusLg"] = new CornerRadius(20);
        r["RadiusPill"] = new CornerRadius(999);

        // 关键：Avalonia 的默认（无变体）资源键查找优先级高于 ThemeDictionaries，
        // 只写 ThemeDictionaries 会被遮蔽，浅色永远不生效。
        // 因此这里在变体变化时直接把配色写进默认键，让 DynamicResource 重新求值。
        if (!_hooked)
        {
            _hooked = true;
            app.ActualThemeVariantChanged += (_, _) => ApplyPalette(app.ActualThemeVariant);
        }

        ApplyPalette(app.ActualThemeVariant);
        SetAccent(Palettes.Emerald);
    }

    /// <summary>壁纸模式下调整面板透明度；这不会让窗口真的透明（输入法仍然正常），只是让内部面板半透明。</summary>
    public static void SetSurface(double alpha)
    {
        var next = Math.Clamp(alpha, 0.15, 1.0);
        if (Math.Abs(next - SurfaceAlpha) < 0.001) return;
        SurfaceAlpha = next;
        ApplyPalette(Application.Current?.ActualThemeVariant);
        if (Application.Current is { } app && app.TryGetResource("AccentColor", app.ActualThemeVariant, out var raw) && raw is Color c)
            SetAccent(c);
    }

    /// <summary>按主题变体写入整套中性色。</summary>
    public static void ApplyPalette(ThemeVariant? variant)
    {
        if (Application.Current is not { } app) return;
        var r = app.Resources;
        var light = variant == ThemeVariant.Light;
        var alpha = SurfaceAlpha;

        // 背景（AppBrush）始终保持不透明：窗口外壳和页面之间不能透出桌面，
        // 否则 Windows 会用透明窗口合成，输入法候选框会附不上去。
        // 只把面板调成半透明，壁纸就能从面板下面透出来，观感一样但输入法不受影响。
        void Set(string key, Color dark, Color pale) =>
            r[key] = new ImmutableSolidColorBrush(light ? pale : dark);
        void Panel(string key, Color dark, Color pale, double extra)
        {
            var color = light ? pale : dark;
            r[key] = new ImmutableSolidColorBrush(WithAlpha(color, Math.Min(1, alpha + extra)));
        }

        Set("AppBrush", Palettes.Ink, Palettes.Paper);
        Panel("PanelBrush", Palettes.InkPanel, Palettes.PaperPanel, 0.0);
        Panel("Panel2Brush", Palettes.InkPanel2, Palettes.PaperPanel2, 0.04);
        Panel("ElevatedBrush", Palettes.InkElevated, Palettes.PaperElevated, 0.08);
        Set("BorderBrushBase", Palettes.InkBorder, Palettes.PaperBorder);
        Set("BorderBrushSoft", Palettes.InkBorderSoft, Palettes.PaperBorderSoft);
        Set("DividerBrush", Palettes.InkBorderSoft, Palettes.PaperBorderSoft);

        Set("TextPrimaryBrush", Palettes.TextPrimary, Palettes.PaperTextPrimary);
        Set("TextSecondaryBrush", Palettes.TextSecondary, Palettes.PaperTextSecondary);
        Set("TextMutedBrush", Palettes.TextMuted, Palettes.PaperTextMuted);

        // 悬停 / 按下蒙层：深色主题用白蒙层，浅色主题用黑蒙层
        r["HoverBrush"] = new ImmutableSolidColorBrush(light ? Color.Parse("#0F000000") : Color.Parse("#14FFFFFF"));
        r["PressedBrush"] = new ImmutableSolidColorBrush(light ? Color.Parse("#1A000000") : Color.Parse("#22FFFFFF"));

        // 语义色在浅色下需要压暗，否则荧光色系在白底上对比不足
        r["DangerBrush"] = new ImmutableSolidColorBrush(light ? ThemeService_Darken(Palettes.Danger, 0.18) : Palettes.Danger);
        r["WarningBrush"] = new ImmutableSolidColorBrush(light ? ThemeService_Darken(Palettes.Warning, 0.26) : Palettes.Warning);
        r["SuccessBrush"] = new ImmutableSolidColorBrush(light ? ThemeService_Darken(Palettes.Success, 0.14) : Palettes.Success);
        r["InfoBrush"] = new ImmutableSolidColorBrush(light ? ThemeService_Darken(Palettes.Info, 0.12) : Palettes.Info);
    }

    private static Color WithAlpha(Color c, double alpha) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), c.R, c.G, c.B);

    private static Color ThemeService_Darken(Color c, double amount) =>
        Color.FromArgb(c.A, (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));

    /// <summary>写强调色，并顺带算出按钮上应该用黑字还是白字（浅色强调色用白字会看不清）。</summary>
    public static void SetAccent(Color color)
    {
        if (Application.Current is not { } app) return;
        var r = app.Resources;
        r["AccentColor"] = color;
        r["AccentBrush"] = new ImmutableSolidColorBrush(color);
        r["AccentBrushSoft"] = new ImmutableSolidColorBrush(color, 0.18);
        r["AccentBrushSofter"] = new ImmutableSolidColorBrush(color, 0.09);
        r["AccentBrushStrong"] = new ImmutableSolidColorBrush(Services.ThemeService.Darken(color, 0.18));

        // 相对亮度：> 0.55 的强调色配深色文字，否则配白字
        var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        r["AccentTextBrush"] = new ImmutableSolidColorBrush(luminance > 0.55 ? Color.Parse("#08130E") : Colors.White);

        // Fluent 控件（复选框、开关、进度条、选中态）读的是 SystemAccentColor 系列
        r["SystemAccentColor"] = color;
        r["SystemAccentColorLight1"] = Services.ThemeService.Lighten(color, 0.15);
        r["SystemAccentColorLight2"] = Services.ThemeService.Lighten(color, 0.32);
        r["SystemAccentColorLight3"] = Services.ThemeService.Lighten(color, 0.5);
        r["SystemAccentColorDark1"] = Services.ThemeService.Darken(color, 0.08);
        r["SystemAccentColorDark2"] = Services.ThemeService.Darken(color, 0.18);
        r["SystemAccentColorDark3"] = Services.ThemeService.Darken(color, 0.28);
    }
}
