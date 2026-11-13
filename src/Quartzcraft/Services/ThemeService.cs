using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>主题：深色 / 浅色 / 跟随系统，强调色可自定义（写入设置）。</summary>
public sealed class ThemeService
{
    private readonly AppServices _app;

    public ThemeService(AppServices app) => _app = app;

    public static readonly (string Key, string Name, string Hex)[] Presets =
    {
        ("emerald", "翡翠绿", "#3CC98C"),
        ("azure", "曜石蓝", "#4A9DFF"),
        ("violet", "紫水晶", "#9B7BFF"),
        ("amber", "琥珀金", "#F2B34B"),
        ("rose", "蔷薇粉", "#FF7A9C"),
        ("cyan", "青碧", "#35C7D6"),
    };

    public void Apply()
    {
        if (Application.Current is not App app) return;
        var variant = _app.Settings.Theme switch
        {
            "light" => ThemeVariant.Light,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
        app.RequestedThemeVariant = variant;

        // 变体变化事件会触发一次，这里再补一次，确保配色与强调色同一拍生效
        ThemeInit.ApplyPalette(app.ActualThemeVariant);

        var accent = Color.TryParse(_app.Settings.AccentColor, out var c) ? c : Color.Parse("#3CC98C");
        app.Resources["AccentColor"] = accent;
        app.Resources["AccentBrush"] = new SolidColorBrush(accent);
        app.Resources["AccentBrushSoft"] = new SolidColorBrush(accent, 0.16);
        app.Resources["AccentBrushSofter"] = new SolidColorBrush(accent, 0.08);
        app.Resources["AccentBrushStrong"] = new SolidColorBrush(Darken(accent, 0.15));

        // Fluent 控件（复选框、开关、进度条、选中态）读的是 SystemAccentColor 系列
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = Lighten(accent, 0.15);
        app.Resources["SystemAccentColorLight2"] = Lighten(accent, 0.32);
        app.Resources["SystemAccentColorLight3"] = Lighten(accent, 0.5);
        app.Resources["SystemAccentColorDark1"] = Darken(accent, 0.08);
        app.Resources["SystemAccentColorDark2"] = Darken(accent, 0.18);
        app.Resources["SystemAccentColorDark3"] = Darken(accent, 0.28);

        Log.Info("Theme", $"应用主题 {_app.Settings.Theme} / {_app.Settings.AccentColor}");
    }

    public static Color Darken(Color c, double amount) =>
        Color.FromArgb(c.A, (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));

    public static Color Lighten(Color c, double amount) =>
        Color.FromArgb(c.A,
            (byte)Math.Min(255, c.R + (255 - c.R) * amount),
            (byte)Math.Min(255, c.G + (255 - c.G) * amount),
            (byte)Math.Min(255, c.B + (255 - c.B) * amount));

    public static double Contrast(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
}
