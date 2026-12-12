using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Avalonia.Platform;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>一个可选语言：代码、母语名、中文名。下拉框直接显示母语名。</summary>
public sealed class LauncherLanguage
{
    public LauncherLanguage(string code, string nativeName, string displayName)
    {
        Code = code;
        NativeName = nativeName;
        DisplayName = displayName;
    }

    public string Code { get; }
    public string NativeName { get; }
    public string DisplayName { get; }

    public override string ToString() => NativeName;
}

/// <summary>
/// 启动器界面多语言。
///
/// 词条放在 Assets/Lang/*.json（AvaloniaResource），第一次用到某种语言时读入并缓存；
/// 取值顺序固定为：当前语言 → en-US → key 本身。
/// 当前语言在静态构造时从 settings.json 的 language 字段读取，
/// 所以「上次切成什么语言，这次打开就是什么语言」。
/// </summary>
public static class L
{
    public const string DefaultCode = "zh-CN";
    public const string FallbackCode = "en-US";

    /// <summary>支持的语言（顺序就是下拉框顺序）。至少包含任务要求的 9 种。</summary>
    private static readonly (string Code, string Native, string Display)[] LanguageTable =
    {
        ("zh-CN", "简体中文", "Chinese (Simplified)"),
        ("en-US", "English", "English"),
        ("ja-JP", "日本語", "Japanese"),
        ("ru-RU", "Русский", "Russian"),
        ("fr-FR", "Français", "French"),
        ("de-DE", "Deutsch", "German"),
        ("es-ES", "Español", "Spanish"),
        ("pt-BR", "Português (Brasil)", "Portuguese (Brazil)"),
        ("ko-KR", "한국어", "Korean"),
    };

    public static IReadOnlyList<LauncherLanguage> Languages { get; } =
        LanguageTable.Select(t => new LauncherLanguage(t.Code, t.Native, t.Display)).ToArray();

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<string, string>> Packs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 直接读本程序集里的 AvaloniaResource。
    /// 不用静态的 AssetLoader：它依赖 Avalonia 平台已经初始化，
    /// 而自检（模块初始化器）跑在 AppBuilder 之前，那里还没有 IAssetLoader 服务。
    /// </summary>
    private static readonly Lazy<StandardAssetLoader> AssetReader =
        new(() => new StandardAssetLoader(typeof(L).Assembly));

    private static string _current = Normalize(ReadSavedLanguage());

    /// <summary>语言切换后触发，参数是新语言代码。订阅方负责重建界面。</summary>
    public static event Action<string>? LanguageChanged;

    /// <summary>当前语言代码（始终是受支持的写法，如 zh-CN）。</summary>
    public static string Current => _current;

    /// <summary>当前语言包里的全部 key（用于自检 / 诊断）。</summary>
    public static IReadOnlyCollection<string> Keys => GetPack(DefaultCode).Keys;

    /// <summary>切换语言；同一个语言重复设置不会重复触发事件。</summary>
    public static void SetLanguage(string code)
    {
        var next = Normalize(code);
        var changed = !string.Equals(next, _current, StringComparison.OrdinalIgnoreCase);
        _current = next;
        if (!changed) return;

        var handlers = LanguageChanged;
        if (handlers is null) return;

        // 逐个调用并吞掉单个订阅者的异常：某个页面重建失败不能拖垮整个切换流程。
        foreach (var target in handlers.GetInvocationList())
        {
            try { ((Action<string>)target)(next); }
            catch (Exception ex) { Log.Warn("I18n", "语言切换回调失败：" + ex.Message); }
        }
    }

    /// <summary>
    /// 取词条。缺词条时回退 en-US，最后回退 fallback（不传则回退 key 本身）。
    /// </summary>
    public static string T(string key, string? fallback = null)
    {
        if (string.IsNullOrEmpty(key)) return fallback ?? string.Empty;
        if (TryGet(_current, key, out var text)) return text;
        if (!string.Equals(_current, FallbackCode, StringComparison.OrdinalIgnoreCase)
            && TryGet(FallbackCode, key, out text))
            return text;
        return fallback ?? key;
    }

    /// <summary>某个语言包里是否有这条词条（不看回退链，供自检检查翻译完整度）。</summary>
    public static bool Has(string language, string key)
    {
        var pack = GetPack(Normalize(language));
        return pack.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text);
    }

    /// <summary>某个语言包有多少条词条。</summary>
    public static int WordCount(string language) => GetPack(Normalize(language)).Count;

    /// <summary>把任意写法的语言代码归一到受支持的 9 种之一；未知代码回退到默认语言。</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return DefaultCode;
        var value = code.Trim().Replace('_', '-').ToLowerInvariant();

        // 只看语言前缀：zh-Hans / zh-TW / zh 都当作简体中文（当前只提供简体词条）。
        var dash = value.IndexOf('-');
        var prefix = dash >= 0 ? value[..dash] : value;
        return prefix switch
        {
            "zh" => "zh-CN",
            "en" => "en-US",
            "ja" => "ja-JP",
            "ru" => "ru-RU",
            "fr" => "fr-FR",
            "de" => "de-DE",
            "es" => "es-ES",
            "pt" => "pt-BR",
            "ko" => "ko-KR",
            _ => DefaultCode,
        };
    }

    private static bool TryGet(string language, string key, out string value)
    {
        value = string.Empty;
        var pack = GetPack(language);
        if (!pack.TryGetValue(key, out var text)) return false;
        // 空串 / 直接写了 key（占位漏翻）都当没翻。
        if (string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)) return false;
        value = text;
        return true;
    }

    private static Dictionary<string, string> GetPack(string language)
    {
        lock (Gate)
        {
            if (Packs.TryGetValue(language, out var cached)) return cached;
            var loaded = LoadPack(language);
            Packs[language] = loaded;
            return loaded;
        }
    }

    private static Dictionary<string, string> LoadPack(string language)
    {
        try
        {
            var assembly = typeof(L).Assembly.GetName().Name ?? "BreezeLauncher";
            var uri = new Uri($"avares://{assembly}/Assets/Lang/{language}.json");
            using var stream = AssetReader.Value.Open(uri, null);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = reader.ReadToEnd();
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (map is null) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn("I18n", $"语言包加载失败（{language}）：{ex.Message}");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>只读 settings.json 里的 language 字段，不构造 Settings（避免触发目录扫描等副作用）。</summary>
    private static string ReadSavedLanguage()
    {
        try
        {
            var file = Paths.SettingsFile;
            if (!File.Exists(file)) return DefaultCode;
            using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return DefaultCode;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "language", StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                return Normalize(prop.Value.GetString());
            }
        }
        catch (Exception ex)
        {
            Log.Warn("I18n", "读取语言设置失败：" + ex.Message);
        }
        return DefaultCode;
    }
}