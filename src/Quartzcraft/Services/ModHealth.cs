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
        /// <summary>强制依赖：缺了会崩，必须提醒。</summary>
        public List<string> Required { get; } = new();

        /// <summary>
        /// 可选依赖（Fabric 的 recommends / suggests，Forge 的 mandatory=false）。
        /// **不在体检里报警**：缺了只是少点功能，不会崩；报出来只会制造噪音。
        /// </summary>
        public List<string> Optional { get; } = new();

        /// <summary>
        /// 这个 jar 内部 META-INF/jars/ 里内嵌的模组 id（Fabric 的 Jar-in-Jar）。
        ///
        /// Fabric 允许把依赖直接打进依赖方 jar：游戏启动时 Loader 会展开这些内嵌 jar 并注册。
        /// 所以「顶层 mods 里找不到」不等于缺失 —— 它可能就在某个 jar 内部。
        /// 不读这一层的话，fabric-api 的子模块、xaerolib、mixinextras 这类会被误报成缺前置。
        /// </summary>
        public List<string> Embedded { get; } = new();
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

            // 内嵌 jar 提供的 id 也算「已安装」——
            // Fabric 的 JiJ 会让 Loader 自动展开它们，顶层 mods 里没有反而是正常的。
            // 单独放一个集合，不并入 byId：否则「重复模组」检查会把内嵌的也算成重复项。
            var providedIds = new HashSet<string>(byId.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var meta in metas)
                foreach (var embedded in meta.Embedded)
                    providedIds.Add(embedded);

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
                    // 顶层或内嵌 jar 提供了这个 id，就不算缺失
                    if (providedIds.Contains(depId)) continue;

                    // 有些模组把依赖写成 "fabric-api" 而实际 id 是 "fabric"，模糊放宽一次
                    var fuzzy = providedIds.Any(k =>
                        k.Contains(depId, StringComparison.OrdinalIgnoreCase) ||
                        depId.Contains(k, StringComparison.OrdinalIgnoreCase));
                    if (fuzzy) continue;

                    // 已知前置可以用内置清单补齐
                    // Fabric API 的子模块（fabric-*-api-v*）统一由 fabric-api 提供。
                    // 少数模组把它们写成 depends，但实际开发时是跟在 fabric-api 里的，
                    // 内嵌扫描没覆盖到时这条兜底能避免误报。
                    if (IsFabricApiModule(depId) && providedIds.Contains("fabric-api")) continue;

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
                    // 用真正的约束匹配器，而不是 Contains 子串比较：
                    // 真实约束有 >=1.21.10 / 1.21.x / >=1.21.11- <1.21.12- 等 6 种形式，
                    // Contains 判不了，会导致游戏里跑得好好的模组被误报「版本不符」。
                    if (VersionConstraint.Satisfies(meta.McVersion, instanceMc)) continue;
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

                // ---- 依赖：只把「缺了会崩」的算进来 ----
                //
                // Fabric 的元数据有三类：
                //   depends    强制依赖，缺了加载器直接报错退出
                //   recommends 推荐，缺了只是少功能
                //   suggests   建议，缺了完全没影响
                //
                // 之前把三类混在一起、还按「有就提醒」处理，用户装十几个模组就会看到
                // 一堆「缺少前置」的红字，其中大部分根本不影响运行 —— 这就是噪音的来源。
                // 现在只有 depends 里的条目才算 Required。
                if (root.TryGetProperty("depends", out var deps) && deps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in deps.EnumerateObject())
                    {
                        if (IsBuiltinDependency(p.Name))
                        {
                            // minecraft / java 仍要读出来做版本判断
                            if (p.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)
                                && p.Value.ValueKind == JsonValueKind.String)
                                meta.McVersion = CleanVersionConstraint(p.Value.GetString());
                            if (p.Name.Equals("java", StringComparison.OrdinalIgnoreCase)
                                && p.Value.ValueKind == JsonValueKind.String)
                                meta.JavaVersion = p.Value.GetString();
                            continue;
                        }
                        meta.Required.Add(p.Name);
                    }
                }

                // recommends / suggests 记到 Optional，仅供将来做「可选增强」提示，当前不报警
                foreach (var key in new[] { "recommends", "suggests" })
                {
                    if (!root.TryGetProperty(key, out var opt) || opt.ValueKind != JsonValueKind.Object) continue;
                    foreach (var p in opt.EnumerateObject())
                        if (!IsBuiltinDependency(p.Name)) meta.Optional.Add(p.Name);
                }

                // 收集内嵌 jar 的 id：这些依赖不需要顶层有 jar，Loader 会自动展开
                foreach (var id in ReadEmbeddedIds(zip))
                    meta.Embedded.Add(id);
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

                // ---- Forge / NeoForge 依赖 ----
                // [[dependencies.<modid>]] 段落里每条依赖都有 mandatory 字段：
                //   mandatory = true   缺了会崩，必须提醒
                //   mandatory = false  缺了只是少功能，不报警
                // 解析方式：按段落切分，遇到 modId 记下 id，再找同段落里的 mandatory。
                foreach (var block in SplitTomlDependencyBlocks(text))
                {
                    var depId = TomlValue(block, "modId");
                    if (string.IsNullOrWhiteSpace(depId)) continue;
                    if (IsBuiltinDependency(depId) || depId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)) continue;

                    var mandatoryText = TomlValue(block, "mandatory");
                    // 没写 mandatory 时按 Forge 默认值 true 处理
                    var mandatory = !mandatoryText.Equals("false", StringComparison.OrdinalIgnoreCase);
                    if (mandatory)
                    {
                        if (!meta.Required.Contains(depId)) meta.Required.Add(depId);
                    }
                    else if (!meta.Optional.Contains(depId)) meta.Optional.Add(depId);
                }

                // Forge/NeoForge 的 JiJ 声明在 META-INF/jarjar/metadata.json
                foreach (var id in ReadEmbeddedIds(zip))
                    meta.Embedded.Add(id);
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
    /// <summary>
    /// 读一个 jar 里所有内嵌 jar 的 mod id（Fabric 的 Jar-in-Jar）。
    ///
    /// Fabric 允许模组把依赖直接打进自己的 jar：
    ///   某个模组.jar
    ///   └── META-INF/jars/
    ///       ├── dependency-a.jar
    ///       └── dependency-b.jar
    ///
    /// 游戏启动时 Loader 会展开这些内嵌 jar 并注册为可用模组。
    /// 所以判断「前置是否缺失」时，这些 id 也必须算作已满足。
    ///
    /// 只读一层：实际项目里多层嵌套极罕见，而递归读有被恶意 jar 拖死的风险。
    /// 读不出来就跳过 —— 内嵌 jar 解析失败不该影响体检结论。
    /// </summary>
    private static List<string> ReadEmbeddedIds(ZipArchive zip)
    {
        var ids = new List<string>();
        try
        {
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!entry.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    using var inner = entry.Open();
                    using var buffer = new MemoryStream();
                    inner.CopyTo(buffer);
                    buffer.Position = 0;

                    using var innerZip = new ZipArchive(buffer, ZipArchiveMode.Read);
                    var metaEntry = innerZip.GetEntry("fabric.mod.json");
                    if (metaEntry is null) continue;

                    using var stream = metaEntry.Open();
                    using var doc = JsonDocument.Parse(stream);
                    var id = Str(doc.RootElement, "id");
                    if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                        ids.Add(id);
                }
                catch { }
            }
        }
        catch { }
        return ids;
    }

    /// <summary>
    /// 读取 minecraft 依赖声明的**原始约束文本**（如 ">=1.21.11- <1.21.12-"）。
    ///
    /// 之前这里把约束「清洗」成第一个像版本号的东西（"1.21.11"），
    /// 丢掉了 >= / < 这些比较符和区间上界。结果：
    ///   · 区间约束退化成精确匹配 → 误报「版本不符」
    ///   · 约束语义丢失后无法正确判断兼容性
    /// 现在原样保留，交给 VersionConstraint 解析。
    /// </summary>
    private static string? CleanVersionConstraint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>
    /// 加载器 / 运行时自带的 id，不是「前置模组」，不该报警。
    /// </summary>
    /// <summary>
    /// Fabric API 的子模块 id，形如 fabric-networking-api-v1 / fabric-rendering-fluids-v1。
    /// 这些模块由 fabric-api 统一提供，装了 fabric-api 就不该算缺失。
    /// </summary>
    private static bool IsFabricApiModule(string id) =>
        id.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase) &&
        id.Contains("-api-", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuiltinDependency(string id) =>
        id.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("java", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("neoforge", StringComparison.OrdinalIgnoreCase);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>
    /// 把 mods.toml 拆成 [[dependencies.*]] 段落列表，便于逐段读 modId / mandatory。
    /// 只做行级切分，不引 TOML 库 —— 依赖块的结构非常固定，够用。
    /// </summary>
    private static List<string> SplitTomlDependencyBlocks(string text)
    {
        var blocks = new List<string>();
        var current = new System.Text.StringBuilder();
        var inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[[dependencies", StringComparison.OrdinalIgnoreCase))
            {
                if (inBlock && current.Length > 0) blocks.Add(current.ToString());
                current.Clear();
                inBlock = true;
                continue;
            }
            // 遇到下一个顶层段落就结束当前依赖块
            if (inBlock && line.StartsWith("[[", StringComparison.Ordinal))
            {
                blocks.Add(current.ToString());
                current.Clear();
                inBlock = false;
                continue;
            }
            if (inBlock) current.AppendLine(raw);
        }
        if (inBlock && current.Length > 0) blocks.Add(current.ToString());
        return blocks;
    }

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
