using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Quartzcraft.Services;

/// <summary>
/// 多语言自检（headless，不开主窗口）：
///   BreezeLauncher.exe --i18n-selftest [报告路径]
///   或设置环境变量 QC_I18N_SELFTEST=1（值为路径时写到该文件）
///
/// 用模块初始化器在 Main 之前跑，因此不需要改 Program.cs；
/// 也不初始化 Avalonia 平台（真正 headless），跑完直接退出，不会闪一下启动器窗口。
/// 验证内容：9 种语言都能从 AvaloniaResource 读出非空词条、语言映射、
/// 以及 options.txt 只改 lang 行且保留其它行。
/// </summary>
public static class LocalizationSelfTest
{
    public const string Switch = "--i18n-selftest";
    public const string EnvName = "QC_I18N_SELFTEST";

    /// <summary>
    /// 在 Main 之前执行：命令行或环境变量要求自检时，跑完直接退出。
    /// 自检只碰程序集里的 JSON 资源与临时文件，不需要初始化 Avalonia 平台（真正 headless）。
    /// </summary>
    [ModuleInitializer]
    internal static void TryRunBeforeMain() => RunIfRequested();

    /// <summary>命令行或环境变量要求自检时，同步跑完并退出进程；否则立刻返回。</summary>
    public static void RunIfRequested()
    {
        if (!TryParseRequest(out var output)) return;
        try
        {
            Environment.Exit(Run(output));
        }
        catch (Exception ex)
        {
            // 自检自己挂了不能拦住启动器正常启动
            try { Console.Error.WriteLine("i18n 自检异常：" + ex); } catch { }
            Environment.Exit(3);
        }
    }

    private static bool TryParseRequest(out string output)
    {
        output = Path.Combine(Path.GetTempPath(), "breeze-i18n-selftest.txt");
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, Switch);
        var env = Environment.GetEnvironmentVariable(EnvName);
        if (index < 0 && string.IsNullOrWhiteSpace(env)) return false;

        if (index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("-", StringComparison.Ordinal))
            output = args[index + 1];
        else if (!string.IsNullOrWhiteSpace(env) && !string.Equals(env, "1", StringComparison.Ordinal))
            output = env!;
        return true;
    }

    /// <summary>跑一遍自检，返回进程退出码（0 = 全过，2 = 有失败）。</summary>
    public static int Run(string? outputPath = null)
    {
        var report = new StringBuilder();
        var total = 0;
        var failed = 0;

        void Check(bool ok, string name, string? detail = null)
        {
            total++;
            if (!ok) failed++;
            report.AppendLine((ok ? "[PASS] " : "[FAIL] ") + name);
            if (string.IsNullOrWhiteSpace(detail)) return;
            foreach (var line in detail.Replace("\r\n", "\n").Split('\n'))
                report.AppendLine("       " + line);
        }

        var originalLanguage = L.Current;
        report.AppendLine("Breeze Launcher 多语言自检");
        report.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine("启动时语言：" + originalLanguage);
        report.AppendLine();

        try
        {
            // ------------------------------------------------ 1. 语言目录
            var expected = new[]
            {
                "zh-CN", "en-US", "ja-JP", "ru-RU", "fr-FR", "de-DE", "es-ES", "pt-BR", "ko-KR",
            };
            var actual = L.Languages.Select(l => l.Code).ToArray();
            var missingLanguages = expected.Where(c => !actual.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            Check(missingLanguages.Count == 0 && actual.Length >= 9,
                $"语言目录包含 9 种语言（实际 {actual.Length} 种）",
                "语言：" + string.Join(" / ", actual.Select(c => c + "（" + L.Languages.First(l => l.Code == c).NativeName + "）")));

            // ------------------------------------------------ 2. 每种语言词条完整、取值非空
            var baseKeys = L.Keys.ToList();
            Check(baseKeys.Count > 0, $"基准语言包有词条（{baseKeys.Count} 条）");

            var groups = new (string Name, Func<string, bool> Match, int AtLeast)[]
            {
                ("左侧导航", k => k.StartsWith("nav.", StringComparison.Ordinal), 13),
                ("首页标题/按钮", k => k.StartsWith("home.", StringComparison.Ordinal), 8),
                ("设置分组", k => k.StartsWith("settings.", StringComparison.Ordinal), 8),
                ("通用按钮", k => k.StartsWith("common.", StringComparison.Ordinal), 9),
                ("语言设置", k => k.StartsWith("language.", StringComparison.Ordinal), 4),
            };
            foreach (var (name, match, atLeast) in groups)
            {
                var count = baseKeys.Count(match);
                Check(count >= atLeast, $"{name}词条齐全（{count} 条，至少 {atLeast} 条）");
            }

            foreach (var code in expected)
            {
                L.SetLanguage(code);
                Check(string.Equals(L.Current, code, StringComparison.OrdinalIgnoreCase),
                    $"[{code}] L.SetLanguage 后 L.Current 正确", $"实际：{L.Current}");

                var missingKeys = baseKeys.Where(k => !L.Has(code, k)).Take(8).ToList();
                Check(missingKeys.Count == 0,
                    $"[{code}] 语言包词条完整（{L.WordCount(code)} 条）",
                    missingKeys.Count == 0 ? null : "缺失：" + string.Join(", ", missingKeys));

                var emptyKeys = baseKeys
                    .Where(k =>
                    {
                        var text = L.T(k);
                        return string.IsNullOrWhiteSpace(text) || string.Equals(text, k, StringComparison.Ordinal);
                    })
                    .Take(8)
                    .ToList();
                Check(emptyKeys.Count == 0,
                    $"[{code}] 所有词条都能取到非空翻译",
                    emptyKeys.Count == 0 ? null : "空词条：" + string.Join(", ", emptyKeys));
            }

            // ------------------------------------------------ 3. 回退链
            L.SetLanguage("ja-JP");
            const string ghostKey = "qa.key.that.does.not.exist";
            Check(string.Equals(L.T(ghostKey), ghostKey, StringComparison.Ordinal),
                "缺词条最终回退 key 本身", $"T(\"{ghostKey}\") = \"{L.T(ghostKey)}\"");

            // ------------------------------------------------ 4. 语言 → MC 语言代码
            var mapping = new (string Ui, string Mc)[]
            {
                ("zh-CN", "zh_cn"), ("en-US", "en_us"), ("ja-JP", "ja_jp"), ("ru-RU", "ru_ru"),
                ("fr-FR", "fr_fr"), ("de-DE", "de_de"), ("es-ES", "es_es"), ("pt-BR", "pt_br"),
                ("ko-KR", "ko_kr"),
            };
            foreach (var (ui, mc) in mapping)
            {
                var got = GameLanguage.Map(ui);
                Check(string.Equals(got, mc, StringComparison.Ordinal), $"语言映射 {ui} → {mc}", $"实际：{got}");
            }
            Check(GameLanguage.Map("zh-CN") == "zh_cn", "任务指定断言：Map(\"zh-CN\") == \"zh_cn\"");
            Check(GameLanguage.Map("zh_CN") == "zh_cn" && GameLanguage.Map("ZH-cn") == "zh_cn",
                "语言代码大小写 / 下划线写法都能识别");
            Check(GameLanguage.Map(null) == "en_us", "未知语言回退 en_us");

            // ------------------------------------------------ 5. options.txt 写入
            var tempRoot = Path.Combine(Path.GetTempPath(), "qc-i18n-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                // 5.1 已有其它设置：只改 lang 行，其它行与 CRLF 原样保留
                var replaceDir = Path.Combine(tempRoot, "replace");
                Directory.CreateDirectory(replaceDir);
                var replaceFile = GameLanguage.OptionsPath(replaceDir);
                const string original = "version:3465\r\nautoJump:true\r\nlang:en_us\r\nfov:0.0\r\n";
                File.WriteAllText(replaceFile, original, new UTF8Encoding(false));

                var wrote = GameLanguage.ApplyToGameDir(replaceDir, "ja-JP", out var changed);
                var after = File.ReadAllText(replaceFile);
                const string expectedText = "version:3465\r\nautoJump:true\r\nlang:ja_jp\r\nfov:0.0\r\n";
                var otherLinesKept = OtherLines(original).SequenceEqual(OtherLines(after));
                var crlfKept = after.Count(c => c == '\r') == 4 && after.Count(c => c == '\n') == 4;

                Check(wrote && changed && after == expectedText,
                    "已有 options.txt：lang:en_us → lang:ja_jp", "写入结果：" + Escape(after));
                Check(otherLinesKept,
                    "其它行（version / autoJump / fov）原样保留",
                    string.Join(" | ", OtherLines(after)));
                Check(crlfKept, "原有 CRLF 换行风格保持不变");

                // 5.2 幂等：值相同时不重写文件（字节不变）
                var beforeBytes = File.ReadAllBytes(replaceFile);
                var wroteAgain = GameLanguage.ApplyToGameDir(replaceDir, "ja-JP", out var changedAgain);
                var afterBytes = File.ReadAllBytes(replaceFile);
                Check(wroteAgain && !changedAgain && beforeBytes.SequenceEqual(afterBytes),
                    "幂等：语言没变时完全不写文件", $"changed={changedAgain}，字节一致={beforeBytes.SequenceEqual(afterBytes)}");

                // 5.3 没有 lang 行：按原换行风格追加，其它行保留
                var appendDir = Path.Combine(tempRoot, "append");
                Directory.CreateDirectory(appendDir);
                var appendFile = GameLanguage.OptionsPath(appendDir);
                const string noLang = "fov:0.0\nrenderDistance:12\n";
                File.WriteAllText(appendFile, noLang, new UTF8Encoding(false));

                var appended = GameLanguage.ApplyToGameDir(appendDir, "ko-KR", out var appendChanged);
                var appendedText = File.ReadAllText(appendFile);
                Check(appended && appendChanged && appendedText == noLang + "lang:ko_kr\n",
                    "没有 lang 行时追加 lang:ko_kr（保留 LF 与其它行）", "写入结果：" + Escape(appendedText));

                // 5.4 options.txt 不存在：新建并只写 lang
                var createDir = Path.Combine(tempRoot, "create");
                Directory.CreateDirectory(createDir);
                var created = GameLanguage.ApplyToGameDir(createDir, "pt-BR", out var createChanged);
                var createFile = GameLanguage.OptionsPath(createDir);
                var createText = File.Exists(createFile) ? File.ReadAllText(createFile) : "（文件不存在）";
                Check(created && createChanged && createText == "lang:pt_br\n",
                    "options.txt 不存在时自动创建并写入 lang:pt_br", "写入结果：" + Escape(createText));

                // 5.5 读回
                Check(GameLanguage.ReadLangInText(after) == "ja_jp", "读回 lang 值 = ja_jp",
                    "实际：" + (GameLanguage.ReadLangInText(after) ?? "(null)"));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            failed++;
            total++;
            report.AppendLine("[FAIL] 自检过程异常：" + ex);
        }
        finally
        {
            L.SetLanguage(originalLanguage);
        }

        report.AppendLine();
        report.AppendLine($"结论：PASS {total - failed} / FAIL {failed}（共 {total} 项）");
        report.AppendLine(failed == 0 ? "结果：全部 PASS" : "结果：存在 FAIL，请检查上面的 [FAIL] 行");

        var text = report.ToString();
        var path = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(Path.GetTempPath(), "breeze-i18n-selftest.txt")
            : outputPath!;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, text, new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine("写入自检报告失败：" + ex.Message); } catch { }
        }

        var summary = $"i18n 自检：PASS {total - failed} / FAIL {failed}（{total} 项）；报告：{Path.GetFullPath(path)}";
        try
        {
            if (OperatingSystem.IsWindows()) AttachConsole(-1);
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine(text);
            Console.WriteLine(summary);
        }
        catch { }

        return failed == 0 ? 0 : 2;
    }

    private static string[] OtherLines(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Where(l => !l.StartsWith(GameLanguage.LangPrefix, StringComparison.Ordinal))
            .ToArray();

    private static string Escape(string text) =>
        "\"" + text.Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);
}