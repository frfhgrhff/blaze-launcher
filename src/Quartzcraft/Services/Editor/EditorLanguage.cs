using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Editor;

/// <summary>按扩展名选择语言 / 语法高亮；内置定义来自 AvaloniaEdit，缺失的用自带 XSHD 补。</summary>
public static class EditorLanguage
{
    private sealed record CustomDef(string Display, string Asset);

    private static readonly Dictionary<string, CustomDef> CustomByExt = new(StringComparer.OrdinalIgnoreCase)
    {
        [".yaml"] = new("YAML", "yaml.xshd"),
        [".yml"] = new("YAML", "yaml.xshd"),
        [".toml"] = new("TOML", "toml.xshd"),
        [".properties"] = new("Properties", "properties.xshd"),
        [".ts"] = new("TypeScript", "typescript.xshd"),
        [".tsx"] = new("TypeScript", "typescript.xshd"),
    };

    private static readonly Dictionary<string, string> BuiltinLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#", [".csx"] = "C#",
        [".json"] = "JSON", [".mcmeta"] = "JSON",
        [".xml"] = "XML", [".xaml"] = "XML", [".axaml"] = "XML", [".csproj"] = "XML",
        [".props"] = "XML", [".targets"] = "XML", [".resx"] = "XML", [".svg"] = "XML",
        [".js"] = "JavaScript", [".mjs"] = "JavaScript", [".cjs"] = "JavaScript", [".jsx"] = "JavaScript",
        [".java"] = "Java",
        [".md"] = "Markdown", [".markdown"] = "Markdown",
        [".sql"] = "SQL",
        [".py"] = "Python",
        [".html"] = "HTML", [".htm"] = "HTML",
        [".css"] = "CSS",
        [".ps1"] = "PowerShell",
        [".vb"] = "VB",
        [".c"] = "C++", [".h"] = "C++", [".cpp"] = "C++", [".hpp"] = "C++", [".cc"] = "C++",
    };

    private static readonly Dictionary<string, IHighlightingDefinition> CustomCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static string Extension(string path)
    {
        try { return Path.GetExtension(path).ToLowerInvariant(); }
        catch { return ""; }
    }

    /// <summary>状态栏显示的语言名。</summary>
    public static string DisplayName(string path)
    {
        var ext = Extension(path);
        if (CustomByExt.TryGetValue(ext, out var custom)) return custom.Display;
        if (BuiltinLanguage.TryGetValue(ext, out var name)) return name;
        return ext switch
        {
            ".sln" => "纯文本",
            ".bat" or ".cmd" => "批处理",
            ".sh" => "Shell",
            _ => "纯文本",
        };
    }

    /// <summary>拿到当前主题下可直接赋给 TextEditor.SyntaxHighlighting 的定义；纯文本返回 null。</summary>
    public static IHighlightingDefinition? Highlighting(string path)
    {
        var ext = Extension(path);
        try
        {
            if (CustomByExt.TryGetValue(ext, out var custom))
            {
                var def = LoadCustom(custom);
                if (def is not null) EditorTheme.Apply(def);
                return def;
            }

            var lookupExt = ext switch
            {
                ".mcmeta" => ".json",
                ".xaml" or ".axaml" or ".csproj" or ".props" or ".targets" or ".resx" or ".svg" => ".xml",
                ".csx" => ".cs",
                ".markdown" => ".md",
                _ => ext,
            };
            if (lookupExt.Length == 0) return null;

            var builtin = HighlightingManager.Instance.GetDefinitionByExtension(lookupExt);
            if (builtin is null) return null;
            EditorTheme.Apply(builtin);
            return builtin;
        }
        catch (Exception ex)
        {
            Log.Warn("Editor", $"加载高亮失败 {Path.GetFileName(path)}：{ex.Message}");
            return null;
        }
    }

    private static IHighlightingDefinition? LoadCustom(CustomDef custom)
    {
        lock (Gate)
        {
            if (CustomCache.TryGetValue(custom.Asset, out var cached)) return cached;
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://BlazeLauncher/Assets/Editor/" + custom.Asset));
                using var reader = XmlReader.Create(stream);
                var xshd = HighlightingLoader.LoadXshd(reader);
                var def = HighlightingLoader.Load(xshd, HighlightingManager.Instance);
                CustomCache[custom.Asset] = def;
                return def;
            }
            catch (Exception ex)
            {
                Log.Warn("Editor", $"自定义高亮 {custom.Asset} 加载失败：{ex.Message}");
                return null;
            }
        }
    }
}

/// <summary>
/// AvaloniaEdit 自带高亮用的是浅色主题的命名颜色（Green/Blue/Black…），
/// 直接放到深色底上根本看不清。这里按当前主题把命名颜色重映射成
/// 适合深浅两套背景的色板（保留色相，统一亮度/饱和度）。
/// </summary>
public static class EditorTheme
{
    private static readonly Dictionary<HighlightingColor, Color> Originals = new(ReferenceEqualityComparer.Instance);
    private static readonly object Gate = new();

    public static bool IsDark => Application.Current is not { } app || app.ActualThemeVariant != ThemeVariant.Light;

    /// <summary>从主题令牌里取实色；令牌取不到时退回 Palettes 的对应色（不写死十六进制）。</summary>
    private static Color Pick(string key, Color fallback)
    {
        return Views.Ui.Res(key) is Avalonia.Media.ISolidColorBrush solid ? solid.Color : fallback;
    }

    /// <summary>编辑器正文背景（实色，保证高亮对比度）。</summary>
    public static IBrush Surface => new SolidColorBrush(Pick("AppBrush", Palettes.Ink));

    public static IBrush Gutter => new SolidColorBrush(Pick("PanelBrush", Palettes.InkPanel));

    public static Color CaretColor => Pick("AccentBrush", Palettes.Emerald);

    public static Color SelectionColor => Pick("AccentBrush", Palettes.Emerald);

    public static Color BracketColor => Pick("WarningBrush", Palettes.Warning);

    public static Color CurrentLineColor => Pick("Panel2Brush", Palettes.InkPanel2);

    public static void Apply(IHighlightingDefinition def)
    {
        var dark = IsDark;
        lock (Gate)
        {
            foreach (var color in def.NamedHighlightingColors)
            {
                if (color.Foreground is null) continue;
                if (!Originals.TryGetValue(color, out var baseColor))
                {
                    var got = color.Foreground.GetColor(null);
                    if (got is null) continue;
                    baseColor = got.Value;
                    Originals[color] = baseColor;
                }

                try { color.Foreground = new SimpleHighlightingBrush(Adjust(baseColor, dark, color.Name ?? "")); }
                catch { }
            }
        }
    }

    private static Color Adjust(Color c, bool dark, string name)
    {
        var (h, s, l) = ToHsl(c);
        if (name.Contains("Comment", StringComparison.OrdinalIgnoreCase))
        {
            s = Math.Min(s, 0.30);
            l = dark ? 0.54 : 0.42;
        }
        else if (s < 0.12)
        {
            s = 0;
            l = dark ? 0.60 : 0.32;
        }
        else
        {
            s = Math.Clamp(s, 0.42, 0.92);
            l = dark ? 0.72 : 0.36;
        }
        return FromHsl(h, s, l);
    }

    private static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, h = 0, s = 0;
        if (max - min > 0.00001)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }
        return (h, s, l);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        if (s <= 0) return Color.FromRgb((byte)Math.Round(l * 255), (byte)Math.Round(l * 255), (byte)Math.Round(l * 255));
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        double r = Hue(p, q, h + 1.0 / 3), g = Hue(p, q, h), b = Hue(p, q, h - 1.0 / 3);
        return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    private static double Hue(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }
}
