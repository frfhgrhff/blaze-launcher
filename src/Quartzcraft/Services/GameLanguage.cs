using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 启动器语言 → Minecraft 语言代码（options.txt 里的 lang:）。
///
/// 写入时只动 lang 那一行：其它设置、换行风格、编码（含 BOM）原样保留；
/// options.txt 不存在就新建一个只带 lang 的文件，游戏启动后会自己补齐其它默认项。
/// </summary>
public static class GameLanguage
{
    public const string OptionsFileName = "options.txt";
    public const string LangPrefix = "lang:";

    /// <summary>
    /// 把启动器语言映射成 MC 1.11+ 的小写语言代码：zh-CN → zh_cn。
    /// 认语言前缀，所以 zh_CN / zh-Hans / zh 都能落到 zh_cn；未知语言回退 en_us。
    /// </summary>
    public static string Map(string? launcherLanguage)
    {
        var value = (launcherLanguage ?? string.Empty).Trim().Replace('_', '-').ToLowerInvariant();
        var dash = value.IndexOf('-');
        var prefix = dash >= 0 ? value[..dash] : value;
        return prefix switch
        {
            "zh" => "zh_cn",
            "en" => "en_us",
            "ja" => "ja_jp",
            "ru" => "ru_ru",
            "fr" => "fr_fr",
            "de" => "de_de",
            "es" => "es_es",
            "pt" => "pt_br",
            "ko" => "ko_kr",
            _ => "en_us",
        };
    }

    public static string OptionsPath(string gameDir) => Path.Combine(gameDir, OptionsFileName);

    /// <summary>把启动器语言同步到该实例游戏目录的 options.txt。返回是否成功（写不进去不抛异常）。</summary>
    public static bool ApplyToGameDir(string? gameDir, string? launcherLanguage) =>
        ApplyToGameDir(gameDir, launcherLanguage, out _);

    /// <summary>同上；changed 表示这次真的改了文件（值已经一样时为 false，且不重写文件）。</summary>
    public static bool ApplyToGameDir(string? gameDir, string? launcherLanguage, out bool changed)
    {
        changed = false;
        if (string.IsNullOrWhiteSpace(gameDir)) return false;
        if (!Directory.Exists(gameDir)) return false;
        return ApplyMcCode(gameDir!, Map(launcherLanguage), out changed);
    }

    /// <summary>直接写入 MC 语言代码（自检 / 调试用），返回是否成功。</summary>
    public static bool ApplyMcCode(string? gameDir, string? mcCode, out bool changed)
    {
        changed = false;
        if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(mcCode)) return false;
        if (!Directory.Exists(gameDir)) return false;

        var path = OptionsPath(gameDir!);
        try
        {
            if (!File.Exists(path))
            {
                // 首次启动：只写语言，其余默认值交给游戏自己生成。
                WriteAllBytes(path, new UTF8Encoding(false).GetBytes(LangPrefix + mcCode + "\n"));
                changed = true;
                Log.Info("I18n", $"新建 options.txt 并写入语言：{LangPrefix}{mcCode}（{path}）");
                return true;
            }

            var bytes = File.ReadAllBytes(path);
            var encoding = Decode(bytes, out var text, out var bom);
            var updated = ApplyLangInText(text, mcCode!, out changed);
            if (!changed) return true;

            WriteAllBytes(path, Encode(updated, encoding, bom));
            Log.Info("I18n", $"游戏语言已同步为 {LangPrefix}{mcCode}（{path}）");
            return true;
        }
        catch (Exception ex)
        {
            // 语言写不进去不该拦启动：游戏会用旧语言打开，其它一切正常。
            Log.Warn("I18n", $"同步 options.txt 语言失败（{path}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>纯文本变换：只改 lang: 行 / 没有就按原换行风格追加。便于自检直接断言。</summary>
    public static string ApplyLangInText(string? text, string mcCode, out bool changed)
    {
        changed = false;
        var source = text ?? string.Empty;
        var target = LangPrefix + mcCode;

        var lines = SplitLines(source);
        var found = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var body = lines[i].Body;
            var probe = i == 0 && body.Length > 0 && body[0] == '\uFEFF' ? body[1..] : body;
            if (!probe.StartsWith(LangPrefix, StringComparison.Ordinal)) continue;
            found = true;
            if (string.Equals(probe, target, StringComparison.Ordinal)) continue;
            lines[i] = (target, lines[i].Eol);
            changed = true;
        }
        if (found) return changed ? Join(lines) : source;

        // 没有 lang 行：沿用文件现有的换行风格追加。
        var eol = DetectEol(lines) ?? (source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
        var sb = new StringBuilder(source);
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append(eol);
        sb.Append(target).Append(eol);
        changed = true;
        return sb.ToString();
    }

    /// <summary>读出文本里的 lang 值（没有返回 null）。</summary>
    public static string? ReadLangInText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var (body, _) in SplitLines(text))
        {
            var probe = body.Length > 0 && body[0] == '\uFEFF' ? body[1..] : body;
            if (probe.StartsWith(LangPrefix, StringComparison.Ordinal)) return probe[LangPrefix.Length..].Trim();
        }
        return null;
    }

    // ---------------------------------------------------------------- 行处理

    private static List<(string Body, string Eol)> SplitLines(string text)
    {
        var lines = new List<(string, string)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n' && text[i] != '\r') continue;
            var eol = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? "\r\n" : text[i].ToString();
            lines.Add((text[start..i], eol));
            i += eol.Length - 1;
            start = i + 1;
        }
        if (start < text.Length) lines.Add((text[start..], string.Empty));
        return lines;
    }

    private static string Join(List<(string Body, string Eol)> lines)
    {
        var sb = new StringBuilder();
        foreach (var (body, eol) in lines) sb.Append(body).Append(eol);
        return sb.ToString();
    }

    private static string? DetectEol(List<(string Body, string Eol)> lines)
    {
        foreach (var (_, eol) in lines)
            if (eol.Length > 0) return eol;
        return null;
    }

    // ---------------------------------------------------------------- 编码

    /// <summary>
    /// 同步写入（带几次重试）。
    /// 这里刻意不用 IoEx.SafeWriteAllBytes：它内部是 async/await，
    /// 在 Avalonia UI 线程上同步等待会把自己的续延也堵死（启动时会卡住）。
    /// </summary>
    private static void WriteAllBytes(string path, byte[] bytes)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                fs.Write(bytes, 0, bytes.Length);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                System.Threading.Thread.Sleep(50 * (attempt + 1));
            }
        }
        throw last!;
    }

    /// <summary>解码；读不成 UTF-8 的老文件按 Latin1 逐字节保留，保证没改的行写回去一字不差。</summary>
    private static Encoding Decode(byte[] bytes, out string text, out bool bom)
    {
        bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var offset = bom ? 3 : 0;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
            return new UTF8Encoding(false);
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.Latin1.GetString(bytes);
            bom = false;
            return Encoding.Latin1;
        }
    }

    private static byte[] Encode(string text, Encoding encoding, bool bom)
    {
        var body = encoding.GetBytes(text);
        if (!bom) return body;
        var preamble = Encoding.UTF8.GetPreamble();
        var payload = new byte[preamble.Length + body.Length];
        preamble.CopyTo(payload, 0);
        body.CopyTo(payload, preamble.Length);
        return payload;
    }
}