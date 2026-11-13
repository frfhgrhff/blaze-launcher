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

    /// <summary>按主题变体写入整套中性色。</summary>
    public static void ApplyPalette(ThemeVariant? variant)
    {
        if (Application.Current is not { } app) return;
        var r = app.Resources;
        var light = variant == ThemeVariant.Light;

        void Set(string key, Color dark, Color pale) => r[key] = new ImmutableSolidColorBrush(light ? pale : dark);

        Set("AppBrush", Palettes.Ink, Palettes.Paper);
        Set("PanelBrush", Palettes.InkPanel, Palettes.PaperPanel);
        Set("Panel2Brush", Palettes.InkPanel2, Palettes.PaperPanel2);
        Set("ElevatedBrush", Palettes.InkElevated, Palettes.PaperElevated);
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

    private static Color ThemeService_Darken(Color c, double amount) =>
        Color.FromArgb(c.A, (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));

    public static void SetAccent(Color color)
    {
        var r = Application.Current!.Resources;
        r["AccentColor"] = color;
        r["AccentBrush"] = new ImmutableSolidColorBrush(color);
        r["AccentBrushSoft"] = new ImmutableSolidColorBrush(color, 0.18);
        r["AccentBrushSofter"] = new ImmutableSolidColorBrush(color, 0.09);
        r["AccentBrushStrong"] = new ImmutableSolidColorBrush(Services.ThemeService.Darken(color, 0.18));
    }
}
