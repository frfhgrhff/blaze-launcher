using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Quartzcraft;

/// <summary>配色与设计令牌。深色为默认，浅色作为变体；强调色可由设置覆盖。</summary>
public static class Palettes
{
    public static readonly Color Emerald = Color.Parse("#4C9A7C");
    /// <summary>默认主色调：淡蓝。比曜石蓝更浅，配深色面板不刺眼。</summary>
    public static readonly Color SkyBlue = Color.Parse("#6BA8F5");

    public static readonly Color Ink = Color.Parse("#0E1013");
    public static readonly Color InkPanel = Color.Parse("#13161A");
    public static readonly Color InkPanel2 = Color.Parse("#171B1F");
    public static readonly Color InkElevated = Color.Parse("#1D2227");
    public static readonly Color InkBorder = Color.Parse("#2A3037");
    public static readonly Color InkBorderSoft = Color.Parse("#1F242A");
    public static readonly Color TextPrimary = Color.Parse("#E8ECEF");
    public static readonly Color TextSecondary = Color.Parse("#97A1AA");
    public static readonly Color TextMuted = Color.Parse("#66707A");

    public static readonly Color Paper = Color.Parse("#F2F4F6");
    public static readonly Color PaperPanel = Color.Parse("#FFFFFF");
    public static readonly Color PaperPanel2 = Color.Parse("#FAFBFC");
    public static readonly Color PaperElevated = Color.Parse("#FFFFFF");
    public static readonly Color PaperBorder = Color.Parse("#DEE3E8");
    public static readonly Color PaperBorderSoft = Color.Parse("#EBEFF2");
    public static readonly Color PaperTextPrimary = Color.Parse("#14181C");
    public static readonly Color PaperTextSecondary = Color.Parse("#57616B");
    // 浅色主题的「次要文字」要比深色主题更暗：白底上的浅灰对比度不足，
    // #8A939C 在白底只有约 3.2:1，低于 WCAG AA 的 4.5:1。改成 #6B747D 后约 4.6:1。
    public static readonly Color PaperTextMuted = Color.Parse("#6B747D");

    public static readonly Color Danger = Color.Parse("#E5544B");
    public static readonly Color Warning = Color.Parse("#D99A2B");
    public static readonly Color Success = Color.Parse("#3E9E6E");
    public static readonly Color Info = Color.Parse("#4C8DF6");

    // ---- 便捷静态属性（供代码里直接使用）
    public static IBrush PanelBrush => Get("PanelBrush", InkPanel);
    public static IBrush Panel2Brush => Get("Panel2Brush", InkPanel2);
    public static IBrush ElevatedBrush => Get("ElevatedBrush", InkElevated);
    public static IBrush BorderBrushBase => Get("BorderBrushBase", InkBorder);
    public static IBrush BorderBrushSoft => Get("BorderBrushSoft", InkBorderSoft);
    public static IBrush TextPrimaryBrush => Get("TextPrimaryBrush", TextPrimary);
    public static IBrush TextSecondaryBrush => Get("TextSecondaryBrush", TextSecondary);
    public static IBrush TextMutedBrush => Get("TextMutedBrush", TextMuted);
    public static IBrush AccentBrush => Get("AccentBrush", SkyBlue);
    public static IBrush AccentSoft => Get("AccentBrushSoft", SkyBlue);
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
        r["RadiusSm"] = new CornerRadius(5);
        r["RadiusMd"] = new CornerRadius(9);
        r["RadiusLg"] = new CornerRadius(12);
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
        SetAccent(Palettes.SkyBlue);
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
        // 浅色主题下白色半透明的观感很差：壁纸透上来会让面板发灰、文字对比不足。
        // 所以浅色主题用更高的不透明度基线（最低 0.92），把面板做得更「实」。
        void Panel(string key, Color dark, Color pale, double extra)
        {
            var color = light ? pale : dark;
            // 浅色主题：面板必须是实心的。白底半透明会让壁纸的深浅透上来，
            // 卡片看着发灰、文字对比不稳定（深色主题用半透明没问题，因为黑压住壁纸）。
            // 保险起见再留 0.96 而不是 1.0：极端情况下仍有一点层次感。
            var baseAlpha = light ? Math.Max(0.96, alpha) : alpha;
            r[key] = new ImmutableSolidColorBrush(WithAlpha(color, Math.Min(1, baseAlpha + extra)));
        }

        Set("AppBrush", Palettes.Ink, Palettes.Paper);

        // 页面遮罩：深色主题 72% 不透明黑，浅色主题 78% 不透明白。
        // 壁纸透出一部分保持氛围，同时把文字对比度稳定住。
        r["PageVeilBrush"] = new ImmutableSolidColorBrush(
            light ? Color.Parse("#C7FAFBFC") : Color.Parse("#B80C0F12"));

        // 分隔线：比 BorderBrushSoft 更淡，用于「一行之间的细线」而不是区块边界。
        // 之前代码里引用了 HairlineBrush 但没定义，Ui.Res 会回退成 Transparent —— 线直接看不见。
        r["HairlineBrush"] = new ImmutableSolidColorBrush(
            light ? Color.Parse("#E8ECEF") : Color.Parse("#1A1F25"));

        // 危险色的极淡版本：用于「错误项」的底色（如缺失依赖的 chip）。
        // 之前同样引用了没定义，底色是透明的。
        r["DangerBrushSofter"] = new ImmutableSolidColorBrush(
            light ? WithAlpha(ThemeService_Darken(Palettes.Danger, 0.18), 0.12)
                  : WithAlpha(Palettes.Danger, 0.18));

        // 强调色的极淡版本（AccentBrushSofter 已存在，这里确认为同一含义）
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
        r["AccentBrushSoft"] = new ImmutableSolidColorBrush(color, 0.13);
        r["AccentBrushSofter"] = new ImmutableSolidColorBrush(color, 0.07);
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
