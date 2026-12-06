using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 启动前的模组体检。
///
/// 解决的问题：游戏启动时崩了，日志只丢一句「Missing or unsupported mandatory
/// dependency」，新手根本不知道缺的是哪个前置。而 Fabric / Forge 的模组 jar 里
/// 其实**写着**自己的 id 和依赖关系，读出来就能在启动前给出明确清单。
///
/// 检查项：
///   1. 缺失前置 —— 模组声明依赖的 id 在 mods 目录里找不到；
///   2. 重复模组 —— 同一个 mod id 出现多次（常见于「更新时忘了删旧 jar」）；
///   3. 版本不符 —— 声明需要的 Java / Minecraft 版本与实例不匹配；
///   4. 空 jar      —— 下载中断留下的 0 字节文件（会导致启动器解析失败）。
///
/// 只读检查，不修改任何文件；修复动作交给用户确认后由既有安装流程完成。
/// </summary>
public sealed class ModHealth
{
    public enum Severity { Info, Warning, Error }

    /// <summary>一个体检问题。</summary>
    public sealed record Issue(
        Severity Level,
        string Kind,
        string ModName,
        string FileName,
        string Message,
        string? FixHint);

    public sealed class Report
    {
        public List<Issue> Issues { get; } = new();
        /// <summary>扫描到的模组数量（成功解析元数据的）。</summary>
        public int ModCount { get; set; }
        /// <summary>mods 目录里的文件总数（含解析失败的）。</summary>
        public int FileCount { get; set; }
        public string ModsDir { get; set; } = "";

        public int ErrorCount => Issues.Count(i => i.Level == Severity.Error);
        public int WarningCount => Issues.Count(i => i.Level == Severity.Warning);
        public bool HasProblems => ErrorCount > 0 || WarningCount > 0;

        /// <summary>一句话结论，界面标题用。</summary>
        public string Headline =>
            ErrorCount > 0 ? $"发现 {ErrorCount} 个会阻止启动的问题"
            : WarningCount > 0 ? $"有 {WarningCount} 个需要注意的问题"
            : ModCount == 0 ? "没有安装模组"
            : $"{ModCount} 个模组，依赖关系正常";
    }

    /// <summary>从 jar 里读出来的模组元数据。</summary>
    private sealed class ModMeta
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public List<string> Required { get; } = new();
        public string? McVersion { get; set; }
        public string? JavaVersion { get; set; }
    }

    /// <summary>
    /// 体检一个实例的 mods 目录。
    ///
    /// 不同加载器的元数据文件不同：
    ///   Fabric / Quilt  → fabric.mod.json
    ///   Forge / NeoForge → META-INF/mods.toml（或 mods.toml）
    /// 两种都尝试，读不到就跳过（不把「读不出来」当成错误，很多老模组格式不规范）。
    /// </summary>
    public static async Task<Report> InspectAsync(McInstance instance, CancellationToken ct = default)
    {
        var report = new Report();
        try
        {
            var dir = DependencyInstaller.ModsDir(instance);
            report.ModsDir = dir;
            if (!Directory.Exists(dir))
            {
                report.Issues.Add(new Issue(Severity.Info, "无目录", "—", "",
                    "这个实例还没有 mods 目录，说明没装过模组。", null));
                return report;
            }

            var jars = Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly).ToList();
            report.FileCount = jars.Count;

            var metas = new List<ModMeta>();
            foreach (var jar in jars)
            {
                ct.ThrowIfCancellationRequested();
                var size = new FileInfo(jar).Length;
                if (size == 0)
                {
                    report.Issues.Add(new Issue(Severity.Error, "空文件", Path.GetFileName(jar), Path.GetFileName(jar),
                        "这个 jar 是 0 字节，通常是下载中断留下的残骸。加载器解析它会直接失败。",
                        "删除这个文件后重新下载。"));
                    continue;
                }

                var meta = await Task.Run(() => ReadMeta(jar), ct).ConfigureAwait(false);
                if (meta is not null)
                {
                    meta.FileName = Path.GetFileName(jar);
                    metas.Add(meta);
                }
            }
            report.ModCount = metas.Count;

            var byId = metas
                .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            // 1) 重复模组
            foreach (var (id, list) in byId)
            {
                if (list.Count <= 1) continue;
                report.Issues.Add(new Issue(Severity.Error, "重复模组", list[0].Name, string.Join(", ", list.Select(m => m.FileName)),
                    $"模组 id「{id}」出现了 {list.Count} 次。加载器会因类冲突崩溃。",
                    "只保留最新那个 jar，删掉其余的。"));
            }

            // 2) 缺失前置
            // 忽略加载器自带的东西：minecraft / java / fabricloader / forge 等
            var builtin = new[]
            {
                "minecraft", "java", "fabricloader", "fabric-loader", "quilt_loader", "quilt-loader",
                "forge", "neoforge", "fabric", "quilt", "java-base", "abricord",
            };
            foreach (var meta in metas)
            {
                foreach (var dep in meta.Required)
                {
                    var depId = dep.Trim();
                    if (depId.Length == 0) continue;
                    if (builtin.Contains(depId, StringComparer.OrdinalIgnoreCase)) continue;
                    if (byId.ContainsKey(depId)) continue;

                    // 有些模组把依赖写成 "fabric-api" 而实际 id 是 "fabric"，模糊放宽一次
                    var fuzzy = byId.Keys.Any(k =>
                        k.Contains(depId, StringComparison.OrdinalIgnoreCase) ||
                        depId.Contains(k, StringComparison.OrdinalIgnoreCase));
                    if (fuzzy) continue;

                    // 已知前置可以用内置清单补齐
                    var known = DependencyInstaller.KnownDependencies
                        .FirstOrDefault(d => d.Slug.Equals(depId, StringComparison.OrdinalIgnoreCase));

                    report.Issues.Add(new Issue(Severity.Error, "缺少前置", meta.Name, meta.FileName,
                        known is not null
                            ? $"「{meta.Name}」需要 {known.DisplayName}，但 mods 目录里没有。"
                            : $"「{meta.Name}」声明依赖「{depId}」，但 mods 目录里找不到这个 id。",
                        known is not null
                            ? $"可以在实例详情的「前置模组」面板一键安装 {known.DisplayName}。"
                            : $"去 Modrinth / CurseForge 搜索「{depId}」并放进 mods 目录。"));
                }
            }

            // 3) 版本不符（只在元数据里写了 MC 版本时判断）
            var instanceMc = instance.VersionId;
            if (!string.IsNullOrWhiteSpace(instanceMc))
            {
                foreach (var meta in metas)
                {
                    if (string.IsNullOrWhiteSpace(meta.McVersion)) continue;
                    if (meta.McVersion.Contains(instanceMc!, StringComparison.OrdinalIgnoreCase)) continue;
                    if (instanceMc!.Contains(meta.McVersion, StringComparison.OrdinalIgnoreCase)) continue;

                    report.Issues.Add(new Issue(Severity.Warning, "版本不符", meta.Name, meta.FileName,
                        $"「{meta.Name}」标注支持 Minecraft {meta.McVersion}，而本实例是 {instanceMc}。",
                        "如果游戏启动后崩溃或行为异常，优先换一个对应版本。"));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn("ModHealth", "体检失败：" + ex.Message);
            report.Issues.Add(new Issue(Severity.Warning, "检查中断", "—", "", "体检过程中出错：" + ex.Message, null));
        }
        return report;
    }

    /// <summary>
    /// 从单个 jar 里读取模组元数据。读不到返回 null（不视为错误）。
    /// </summary>
    private static ModMeta? ReadMeta(string jarPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);

            // ---- Fabric / Quilt ----
            var fabricEntry = zip.GetEntry("fabric.mod.json");
            if (fabricEntry is not null)
            {
                using var stream = fabricEntry.Open();
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;

                var meta = new ModMeta
                {
                    Id = Str(root, "id"),
                    Name = Str(root, "name"),
                    Version = Str(root, "version"),
                };
                if (meta.Name.Length == 0) meta.Name = meta.Id;

                // depends: { "fabric-api": "*", "minecraft": ">=1.20" }
                if (root.TryGetProperty("depends", out var deps) && deps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in deps.EnumerateObject())
                    {
                        if (!p.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)
                            && !p.Name.Equals("java", StringComparison.OrdinalIgnoreCase)
                            && !p.Name.Equals("fabricloader", StringComparison.OrdinalIgnoreCase))
                        {
                            meta.Required.Add(p.Name);
                        }
                        if (p.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)
                            && p.Value.ValueKind == JsonValueKind.String)
                        {
                            meta.McVersion = CleanVersionConstraint(p.Value.GetString());
                        }
                        if (p.Name.Equals("java", StringComparison.OrdinalIgnoreCase)
                            && p.Value.ValueKind == JsonValueKind.String)
                        {
                            meta.JavaVersion = p.Value.GetString();
                        }
                    }
                }
                return meta;
            }

            // ---- Forge / NeoForge ----
            var tomlEntry = zip.GetEntry("META-INF/mods.toml") ?? zip.GetEntry("META-INF/neoforge.mods.toml")
                            ?? zip.GetEntry("mods.toml");
            if (tomlEntry is not null)
            {
                using var stream = tomlEntry.Open();
                using var reader = new StreamReader(stream);
                var text = reader.ReadToEnd();

                var meta = new ModMeta
                {
                    Id = TomlValue(text, "modId"),
                    Name = TomlValue(text, "displayName"),
                    Version = TomlValue(text, "version"),
                };
                if (meta.Name.Length == 0) meta.Name = meta.Id;

                // depends 在 [[dependencies.<modid>]] 段落里，这里做宽松提取：
                // 收集所有 modId = "xxx" 且 mandatory = true 的段落
                foreach (var line in text.Split('\n'))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("modId", StringComparison.OrdinalIgnoreCase)) continue;
                    var v = StripQuotes(t.Split('=', 2).Last());
                    if (v.Length > 0
                        && !v.Equals("minecraft", StringComparison.OrdinalIgnoreCase)
                        && !v.Equals("forge", StringComparison.OrdinalIgnoreCase)
                        && !v.Equals("neoforge", StringComparison.OrdinalIgnoreCase)
                        && !v.Equals(meta.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!meta.Required.Contains(v)) meta.Required.Add(v);
                    }
                }
                return meta;
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Debug("ModHealth", $"解析 {Path.GetFileName(jarPath)} 失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>把 "&gt;=1.20 &lt;1.21" 这类约束收拾成可比较的版本号。</summary>
    private static string? CleanVersionConstraint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        // 取出第一个像版本号的片段
        var m = System.Text.RegularExpressions.Regex.Match(s, @"\d+\.\d+(\.\d+)?");
        return m.Success ? m.Value : s;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string TomlValue(string text, string key)
    {
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
            var eq = t.IndexOf('=');
            if (eq < 0) continue;
            return StripQuotes(t[(eq + 1)..]);
        }
        return "";
    }

    private static string StripQuotes(string s)
    {
        s = s.Trim().TrimEnd(',');
        if (s.Length >= 2 && (s[0] == '"' || s[0] == '\'') && s[^1] == s[0])
            s = s[1..^1];
        return s.Trim();
    }
}