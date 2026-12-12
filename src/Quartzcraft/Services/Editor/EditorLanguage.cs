using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Editor;

/// <summary>按扩展名选择语言 / 语法高亮；内置定义来自 AvaloniaEdit，缺失的用自带 XSHD 补。</summary>
public static class EditorLanguage
{
    /// <summary>超过 2 MB 就关掉语法高亮（整篇文档逐行解析很吃 CPU，滚动会卡）；只影响着色，不影响编辑。</summary>
    public const long HighlightLimitBytes = 2L * 1024 * 1024;

    /// <summary>
    /// 一种语言的静态元信息：扩展名、XSHD、行/块注释符号、括号对、标签配色。
    /// 状态栏、注释切换、标签色和自检都从这里取，不用各处再维护一张表。
    /// </summary>
    public sealed record LanguageSpec(
        string Display,
        string Asset,
        string[] Extensions,
        string? LineComment,
        string? BlockCommentStart,
        string? BlockCommentEnd,
        string Brackets,
        string AccentKey,
        string Tag);

    /// <summary>全部自带 XSHD 的语言；加语言 = 这里加一行 + Assets/Editor 放一个 *.xshd。</summary>
    public static readonly IReadOnlyList<LanguageSpec> Languages = new LanguageSpec[]
    {
        new("Rust", "rust.xshd", new[] { ".rs" }, "//", "/*", "*/", "()[]{}", "WarningBrush", "RS"),
        new("Vue", "vue.xshd", new[] { ".vue" }, "//", "<!--", "-->", "()[]{}<>", "SuccessBrush", "VUE"),
        new("CSS", "css.xshd", new[] { ".css" }, null, "/*", "*/", "()[]{}", "InfoBrush", "CSS"),
        new("SCSS", "scss.xshd", new[] { ".scss" }, "//", "/*", "*/", "()[]{}", "DangerBrush", "SCSS"),
        new("TypeScript", "typescript.xshd", new[] { ".ts", ".tsx", ".mts", ".cts" }, "//", "/*", "*/", "()[]{}", "InfoBrush", "TS"),
        new("JavaScript", "javascript.xshd", new[] { ".js", ".jsx", ".mjs", ".cjs" }, "//", "/*", "*/", "()[]{}", "WarningBrush", "JS"),
        new("JSON", "json.xshd", new[] { ".json", ".jsonc", ".mcmeta" }, "//", "/*", "*/", "[]{}", "WarningBrush", "JSON"),
        new("HTML", "html.xshd", new[] { ".html", ".htm", ".xhtml" }, null, "<!--", "-->", "()[]{}<>", "WarningBrush", "HTML"),
        new("Markdown", "markdown.xshd", new[] { ".md", ".markdown" }, null, "<!--", "-->", "()[]{}", "InfoBrush", "MD"),
        new("Shell", "shell.xshd", new[] { ".sh", ".bash", ".zsh" }, "#", null, null, "()[]{}", "SuccessBrush", "SH"),
        new("PowerShell", "powershell.xshd", new[] { ".ps1", ".psm1", ".psd1" }, "#", "<#", "#>", "()[]{}", "InfoBrush", "PS"),
        new("Lua", "lua.xshd", new[] { ".lua" }, "--", "--[[", "]]", "()[]{}", "AccentBrush", "LUA"),
        new("YAML", "yaml.xshd", new[] { ".yaml", ".yml" }, "#", null, null, "[]{}", "SuccessBrush", "YAML"),
        new("TOML", "toml.xshd", new[] { ".toml" }, "#", null, null, "[]{}", "SuccessBrush", "TOML"),
        new("Properties", "properties.xshd", new[] { ".properties" }, "#", null, null, "[]{}", "TextSecondaryBrush", "PROP"),
    };

    /// <summary>走自带 XSHD 的扩展名 → 语言。</summary>
    private static readonly Dictionary<string, LanguageSpec> CustomByExt = BuildCustomByExt();

    /// <summary>剩下仍交给 AvaloniaEdit 内置定义的语言。</summary>
    private static readonly Dictionary<string, string> BuiltinLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#", [".csx"] = "C#",
        [".xml"] = "XML", [".xaml"] = "XML", [".axaml"] = "XML", [".csproj"] = "XML",
        [".props"] = "XML", [".targets"] = "XML", [".resx"] = "XML", [".svg"] = "XML",
        [".java"] = "Java",
        [".sql"] = "SQL",
        [".py"] = "Python",
        [".vb"] = "VB",
        [".c"] = "C++", [".h"] = "C++", [".cpp"] = "C++", [".hpp"] = "C++", [".cc"] = "C++",
    };

    private static readonly Dictionary<string, IHighlightingDefinition> CustomCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private static Dictionary<string, LanguageSpec> BuildCustomByExt()
    {
        var map = new Dictionary<string, LanguageSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in Languages)
            foreach (var ext in spec.Extensions)
                map[ext] = spec;
        return map;
    }

    public static string Extension(string path)
    {
        try { return Path.GetExtension(path).ToLowerInvariant(); }
        catch { return ""; }
    }

    /// <summary>扩展名 → 自带语言；不认识返回 null。</summary>
    public static LanguageSpec? Describe(string path)
    {
        var ext = Extension(path);
        return CustomByExt.TryGetValue(ext, out var spec) ? spec : null;
    }

    /// <summary>状态栏显示的语言名。</summary>
    public static string DisplayName(string path)
    {
        var ext = Extension(path);
        if (CustomByExt.TryGetValue(ext, out var spec)) return spec.Display;
        if (BuiltinLanguage.TryGetValue(ext, out var name)) return name;
        return ext switch
        {
            ".sln" => "纯文本",
            ".bat" or ".cmd" => "批处理",
            _ => "纯文本",
        };
    }

    /// <summary>
    /// 取注释符号：自带语言查表，常见内置语言（C#/SQL/XML 等）兜底。
    /// 供 Ctrl+/ 切换注释使用；纯文本返回全空。
    /// </summary>
    public static (string? Line, string? BlockStart, string? BlockEnd) Comments(string path)
    {
        if (Describe(path) is { } spec) return (spec.LineComment, spec.BlockCommentStart, spec.BlockCommentEnd);
        return Extension(path) switch
        {
            ".cs" or ".csx" or ".java" => ("//", "/*", "*/"),
            ".py" => ("#", null, null),
            ".vb" => ("'", null, null),
            ".sql" => ("--", "/*", "*/"),
            ".bat" or ".cmd" => ("REM", null, null),
            ".xml" or ".xaml" or ".axaml" or ".csproj" or ".props" or ".targets" or ".resx" or ".svg" => (null, "<!--", "-->"),
            _ => (null, null, null),
        };
    }

    /// <summary>文件太大时跳过语法高亮，避免打开 / 滚动卡死。</summary>
    public static bool ShouldHighlight(long size) => size <= HighlightLimitBytes;

    /// <summary>拿到当前主题下可直接赋给 TextEditor.SyntaxHighlighting 的定义；纯文本 / 超大文件返回 null。</summary>
    public static IHighlightingDefinition? Highlighting(string path)
        => Highlighting(path, 0);

    /// <summary>带文件大小的重载：超过 <see cref="HighlightLimitBytes"/> 直接按纯文本处理。</summary>
    public static IHighlightingDefinition? Highlighting(string path, long size)
    {
        var ext = Extension(path);
        try
        {
            if (!ShouldHighlight(size))
            {
                Log.Info("Editor", $"文件超过 {HighlightLimitBytes / 1024 / 1024} MB，跳过语法高亮：{Path.GetFileName(path)}");
                return null;
            }

            if (CustomByExt.TryGetValue(ext, out var spec))
            {
                var def = LoadCustom(spec.Asset);
                if (def is not null)
                {
                    EditorTheme.Apply(def);
                    return def;
                }
                // 自带 XSHD 坏了就退回内置定义；再没有就是纯文本，绝不让加载失败把编辑器带崩。
                Log.Warn("Editor", $"自带高亮 {spec.Asset} 不可用，尝试内置定义：{ext}");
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

    private static IHighlightingDefinition? LoadCustom(string asset)
    {
        lock (Gate)
        {
            if (CustomCache.TryGetValue(asset, out var cached)) return cached;
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://BreezeLauncher/Assets/Editor/" + asset));
                using var reader = XmlReader.Create(stream);
                var xshd = HighlightingLoader.LoadXshd(reader);
                var def = HighlightingLoader.Load(xshd, HighlightingManager.Instance);
                if (!Validate(def, out var reason))
                {
                    // 语法会「空匹配」的规则会让 AvaloniaEdit 在渲染时抛异常，这里直接当加载失败，退回纯文本。
                    Log.Warn("Editor", $"自定义高亮 {asset} 校验未通过：{reason}");
                    return null;
                }
                CustomCache[asset] = def;
                return def;
            }
            catch (Exception ex)
            {
                Log.Warn("Editor", $"自定义高亮 {asset} 加载失败：{ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// 检查 XSHD 里有没有「能匹配空串」的规则。AvaloniaEdit 的 HighlightingEngine 遇到这种规则会抛
    /// InvalidOperationException（matched 0 characters）把界面带崩，所以加载时就判失败、退回纯文本。
    /// </summary>
    private static bool Validate(IHighlightingDefinition def, out string reason)
    {
        foreach (var rule in EnumerateRules(def.MainRuleSet))
        {
            if (MatchesEmpty(rule.Regex))
            {
                reason = "规则会匹配空串：" + rule.Regex;
                return false;
            }
        }
        foreach (var span in EnumerateSpans(def.MainRuleSet))
        {
            if (MatchesEmpty(span.StartExpression))
            {
                reason = "Span 起始会匹配空串：" + span.StartExpression;
                return false;
            }
        }
        reason = "";
        return true;
    }

    private static bool MatchesEmpty(Regex regex)
    {
        var probe = regex.Match("");
        if (probe.Success && probe.Length == 0) return true;

        // 有些零宽规则只在特定字符处才出现（例如 (?=x)），再用一小段常见字符探一遍
        const string sample = "abcABC0123#{}()[]<>\"'`$@%&|:;,.=+-*/\\\r\n ";
        for (var i = 0; i < sample.Length; i++)
        {
            var m = regex.Match(sample, i);
            if (m.Success && m.Index == i && m.Length == 0) return true;
        }
        return false;
    }

    private static IEnumerable<HighlightingRule> EnumerateRules(HighlightingRuleSet ruleSet)
    {
        foreach (var rule in ruleSet.Rules) yield return rule;
        foreach (var span in ruleSet.Spans)
        {
            if (span.RuleSet is null) continue;
            foreach (var rule in EnumerateRules(span.RuleSet)) yield return rule;
        }
    }

    private static IEnumerable<HighlightingSpan> EnumerateSpans(HighlightingRuleSet ruleSet)
    {
        foreach (var span in ruleSet.Spans)
        {
            yield return span;
            if (span.RuleSet is null) continue;
            foreach (var nested in EnumerateSpans(span.RuleSet)) yield return nested;
        }
    }

    /// <summary>
    /// 开发自检（--editor-selftest）：把 Assets/Editor 里所有 XSHD 真加载一遍，
    /// 再断言扩展名映射、注释符号、括号对与大文件阈值。返回 (通过, 失败, 明细行)。
    /// </summary>
    public static (int Pass, int Fail, List<string> Lines) SelfTest()
    {
        var lines = new List<string>();
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok) pass++; else fail++;
            var line = (ok ? "[PASS] " : "[FAIL] ") + name;
            if (!string.IsNullOrWhiteSpace(detail)) line += "  ← " + detail;
            lines.Add(line);
        }

        // 1) 目录里的 xshd 全部加载（先枚举资源目录，再补上注册表，防止漏测新文件）
        var assets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var uri in AssetLoader.GetAssets(new Uri("avares://BreezeLauncher/Assets/Editor/"), null))
            {
                var file = Path.GetFileName(uri.AbsolutePath);
                if (file.EndsWith(".xshd", StringComparison.OrdinalIgnoreCase)) assets.Add(file);
            }
        }
        catch (Exception ex)
        {
            Check("枚举 Assets/Editor 资源目录", false, ex.Message);
        }
        foreach (var spec in Languages) assets.Add(spec.Asset);
        Check("发现 XSHD 文件", assets.Count >= Languages.Count, assets.Count + " 个");

        foreach (var asset in assets)
        {
            var def = LoadCustom(asset);
            Check($"XSHD 加载 {asset}", def is not null, def is null ? "加载失败（编辑器会回退纯文本）" : "name=" + def.Name);
            if (def is not null)
            {
                var colors = def.NamedHighlightingColors.Count();
                Check($"  {asset} 颜色定义", colors > 0, colors + " 个");
            }
        }

        // 2) 扩展名映射 + 每种语言的元数据
        foreach (var spec in Languages)
        {
            foreach (var ext in spec.Extensions)
            {
                var name = DisplayName("sample" + ext);
                Check($"扩展名 {ext} → {spec.Display}", name == spec.Display, "实际 " + name);
            }

            var hasLine = !string.IsNullOrEmpty(spec.LineComment);
            var hasBlock = !string.IsNullOrEmpty(spec.BlockCommentStart) && !string.IsNullOrEmpty(spec.BlockCommentEnd);
            Check($"{spec.Display} 注释符号", hasLine || hasBlock, hasLine ? "行注释 " + spec.LineComment : "块注释 " + spec.BlockCommentStart + " … " + spec.BlockCommentEnd);
            Check($"{spec.Display} 括号对", spec.Brackets.Length >= 2, spec.Brackets);
            Check($"{spec.Display} 标签标识", spec.Tag.Length > 0 && spec.AccentKey.Length > 0, spec.Tag + " / " + spec.AccentKey);
        }

        // 3) 每种语言都拿一段真实样例跑一遍高亮引擎（能抓出空匹配 / 非法正则这类渲染期崩溃）
        var samples = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Rust"] = """
                // 注释
                #[derive(Debug)]
                fn main() { let s = r#"raw"#; println!("{}", 42u32); }
                """,
            ["Vue"] = """
                <template>
                  <div :class="x">{{ msg }}</div>
                </template>
                <script setup>
                const msg = 'hi'; // c
                </script>
                <style scoped>
                .a { color: #fff; }
                </style>
                """,
            ["CSS"] = """
                /* c */
                .a, #b:hover { color: #ffcc00; margin: 1.5em; }
                """,
            ["SCSS"] = """
                $c: #fff;
                .a { color: $c; &:hover { color: darken($c, 10%); } }
                """,
            ["TypeScript"] = """
                interface A<T> { value: T }
                const f = (x: number): string => `v=${x}`; // c
                """,
            ["JavaScript"] = """
                const f = (x) => `v=${x}`;
                class A { p = 1; }
                """,
            ["JSON"] = """
                {
                  "a": [1, true, null],
                  "b": {"c": "d"}
                }
                """,
            ["HTML"] = """
                <!DOCTYPE html>
                <!-- c -->
                <div class="a" data-x='1'>a &amp; b</div>
                <script>const a = 1;</script>
                <style>.a{color:#fff}</style>
                """,
            ["Markdown"] = """
                # 标题

                **粗体** 和 `代码` 以及 [链接](https://example.com)

                > 引用
                """,
            ["Shell"] = """
                #!/bin/sh
                # 注释
                for f in *.txt; do echo "$f ${HOME}"; done
                """,
            ["PowerShell"] = """
                <# 块注释 #>
                # 行注释
                Get-ChildItem -Path . | Where-Object { $_.Name -eq 'x' }
                """,
            ["Lua"] = """
                -- 注释
                local t = {1, 2}
                print(#t)
                """,
            ["YAML"] = """
                # c
                a: 1
                b: [1, 2]
                c: "x"
                """,
            ["TOML"] = """
                # c
                [a]
                b = 1
                c = "x"
                """,
            ["Properties"] = """
                # c
                a=1
                [sec]
                b = two
                """,
        };

        foreach (var spec in Languages)
        {
            var def = LoadCustom(spec.Asset);
            if (def is null) continue;
            var sample = samples.TryGetValue(spec.Display, out var text) ? text : "sample";
            try
            {
                var doc = new TextDocument(sample);
                using var highlighter = new DocumentHighlighter(doc, def);
                for (var n = 1; n <= doc.LineCount; n++) highlighter.HighlightLine(n);
                Check($"高亮引擎逐行跑通 {spec.Display}", true, doc.LineCount + " 行");
            }
            catch (Exception ex)
            {
                Check($"高亮引擎逐行跑通 {spec.Display}", false, ex.Message);
            }
        }

        // 4) 大文件阈值
        Check("2 MB 以内保留语法高亮", ShouldHighlight(2L * 1024 * 1024));
        Check("超过 2 MB 跳过语法高亮", !ShouldHighlight(HighlightLimitBytes + 1));
        Check("超大文件返回 null 而不是抛异常", Highlighting("huge.rs", HighlightLimitBytes + 1) is null);
        Check("加载失败 / 纯文本不会崩", Highlighting("no-such.zzz") is null);

        return (pass, fail, lines);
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
