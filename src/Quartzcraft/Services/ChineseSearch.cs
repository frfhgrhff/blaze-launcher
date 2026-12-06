using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services;

namespace Quartzcraft.Services;

/// <summary>
/// 中文关键字搜索。
///
/// 问题：Modrinth / CurseForge 的搜索只认英文，用「钠」「铱」「小地图」搜不到任何东西，
/// 用户只能先知道英文名才行——这对中文用户是硬门槛。
///
/// 做法分三层，逐层兜底、且**绝不伪造结果**：
///   1. 内置词典：把高频模组的中文名 / 常见译名直接映射到英文 slug 与关键字，
///      命中就并用英文原名 + slug 去查，速度快且零网络开销；
///   2. 中文分词剥离：把「的」「模组」「那个」这类噪声词去掉，剩下的中英混排再处理；
///   3. AI 翻译：前两层都没命中时，用用户自己配置的大模型把中文译成英文再查
///      （没配 Key / 开关关掉就跳过，不阻塞）。
///
/// 返回的每一条都是**接口真实返回的**，只是查询词被翻译过；
/// 结果里会附带 QueryNote 告诉用户「实际用了什么关键字查」，避免用户困惑。
/// </summary>
public static class ChineseSearch
{
    /// <summary>一次中文搜索的结果。</summary>
    public sealed class Outcome
    {
        public List<ModrinthService.Hit> Hits { get; } = new();
        /// <summary>实际用于查询的关键字（可能最终是英文）。</summary>
        public string EffectiveQuery { get; set; } = "";
        /// <summary>给用户看的说明，例如「已译为 sodium」。为空表示直接命中原文。</summary>
        public string? QueryNote { get; set; }
        /// <summary>是否经过翻译/词典改写。</summary>
        public bool Rewritten { get; set; }
        public string? Error { get; set; }
    }

    // ---------------------------------------------------------------- 内置词典

    /// <summary>
    /// 高频模组 / 资源的中文名 → 英文查询词。
    ///
    /// 只收「译名稳定、用户常用中文叫法」的条目；漏了不影响功能（会走 AI 翻译兜底），
    /// 但不要往这里塞未经确认的对应关系——查错东西比查不到更糟。
    /// </summary>
    private static readonly (string[] Chinese, string English, string? Slug)[] Known =
    {
        // 性能优化（中文社区最常见的搜索）
        (new[] { "钠", "钠优化", "sodium优化" }, "sodium", "sodium"),
        (new[] { "锂", "锂优化" }, "lithium", "lithium"),
        (new[] { "铱", "铱影", "光影前置" }, "iris", "iris"),
        (new[] { "磷", "磷优化" }, "phosphor", "phosphor"),
        (new[] { "钽", "钽优化" }, "tantalum", "tantalum"),
        (new[] { "铷", "铷优化" }, "rubidium", "rubidium"),
        (new[] { "铍", "铍优化" }, "beryllium", "beryllium"),
        (new[] { "嵌入", "嵌入ium" }, "embeddium", "embeddium"),
        (new[] { "铁氧体", "铁氧核" }, "ferrite core", "ferrite-core"),
        (new[] { "现代化", "立刻快" }, "immediatelyfast", "immediatelyfast"),
        (new[] { "快速箱子", "快箱" }, "fast chest", "fastchest"),
        (new[] { "并发块", "并发区块" }, "c2me", "c2me-fabric"),
        (new[] { "多线程", "多线程加载" }, "thread tweak", "threadtweak"),

        // 前置 / 库
        (new[] { "布料配置", "布料api", "配置api" }, "cloth config", "cloth-config"),
        (new[] { "架构", "建筑api", "architectury", "跨平台api" }, "architectury api", "architectury-api"),
        (new[] { "fabric接口", "fabric前置", "织物api" }, "fabric api", "fabric-api"),
        (new[] { "gecko动画", "geckolib" }, "geckolib", "geckolib"),
        (new[] { "库特林", "kotlin" }, "kotlin", null),

        // 玩法 / 内容
        (new[] { "小地图", "迷你地图" }, "minimap", "xaeros-minimap"),
        (new[] { "世界地图", "大地图" }, "world map", "xaeros-world-map"),
        (new[] { "jei", "物品管理器", "配方查看" }, "just enough items", "jei"),
        (new[] { "rei", "物品浏览器", "详细物品" }, "roughly enough items", "rei"),
        (new[] { "背包", "inventory" }, "inventory", null),
        (new[] { "存档备份", "备份" }, "backup", null),
        (new[] { "合成", "配方" }, "recipe", null),
        (new[] { "创造", "建造" }, "create", "create"),
        (new[] { "机械动力", "机械" }, "create", "create"),
        (new[] { "应用能源", "ae2", "ae" }, "applied energistics 2", "ae2"),
        (new[] { "植物魔法", "botania" }, "botania", "botania"),
        (new[] { "工业", "工业时代", "ic2" }, "industrial craft", "industrial-craft"),
        (new[] { "建筑", "建筑mod", "bc" }, "buildcraft", "buildcraft"),
        (new[] { "热力", "热力膨胀" }, "thermal expansion", "thermal-expansion"),
        (new[] { "更美的", "更美观", "美化" }, "beautiful", null),
        (new[] { "农夫", "农业", "种植" }, "farmer", null),
        (new[] { "家具" }, "furniture", null),
        (new[] { "建筑法杖", "建筑棒" }, "building wand", "building-wands"),
        (new[] { "背包mod", "旅行者背包" }, "travelers backpack", "travelers-backpack"),

        // 资源包 / 光影
        (new[] { "光影", "着色器" }, "shader", null),
        (new[] { "互补", "光影互补" }, "complementary", "complementary-reimagined"),
        (new[] { "光影包", "光影整合" }, "shader pack", null),
        (new[] { "真实", "写实" }, "realistic", null),
        (new[] { "材质包", "资源包" }, "resource pack", null),
        (new[] { "高清材质", "高分辨率" }, "high resolution", null),
        (new[] { "原版风格", "原味" }, "vanilla style", null),

        // 整合包
        (new[] { "整合包", "模组包" }, "modpack", null),
        (new[] { "空岛" }, "skyblock", null),
        (new[] { "冒险", "冒险包" }, "adventure", null),
        (new[] { "科技", "科技包" }, "tech modpack", null),
    };

    /// <summary>中文查询里常见的噪声词，查询前剥掉（「模组」「的」「那个」之类）。</summary>
    private static readonly string[] NoiseWords =
    {
        "的", "那个", "这个", "一个", "模组", "模组包", "插件", "资源", "资源包",
        "帮我", "找", "搜索", "搜一下", "有没有", "我要", "想要", "推荐", "一些",
        "吧", "吗", "呢", "啊", "哦", "了", "和", "与", "及",
    };

    /// <summary>查询里含这些字符时视为中文查询。</summary>
    public static bool ContainsChinese(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        foreach (var c in s)
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        return false;
    }

    /// <summary>剥掉噪声词，保留有意义的片段。</summary>
    public static string CleanNoise(string query)
    {
        var q = query.Trim();
        // 长词优先替换，避免「模组包」被「模组」先吃掉
        foreach (var w in NoiseWords.OrderByDescending(w => w.Length))
            q = q.Replace(w, " ", StringComparison.Ordinal);
        return string.Join(' ', q.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    /// <summary>
    /// 把中文查询转成英文候选（内置词典）。返回 (英文, slug) 列表，按相关度排序。
    /// 找不到返回空列表。
    /// </summary>
    public static List<(string English, string? Slug)> TranslateByDictionary(string query)
    {
        var result = new List<(string, string?)>();
        var cleaned = CleanNoise(query);
        var lower = cleaned.ToLowerInvariant();

        foreach (var (chinese, english, slug) in Known)
        {
            foreach (var cn in chinese)
            {
                if (lower.Contains(cn, StringComparison.OrdinalIgnoreCase))
                {
                    if (!result.Any(r => r.Item1.Equals(english, StringComparison.OrdinalIgnoreCase)))
                        result.Add((english, slug));
                    break;
                }
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- 主流程

    /// <summary>
    /// 执行一次中文感知的搜索。
    ///
    /// <paramref name="doSearch"/> 是实际的查询函数（通常是 ModrinthService.SearchAsync 的包装），
    /// 这样中文搜索逻辑与具体数据源解耦，CurseForge 也能复用。
    /// </summary>
    public static async Task<Outcome> SearchAsync(
        string query,
        Func<string, CancellationToken, Task<List<ModrinthService.Hit>>> doSearch,
        ResourceTranslate? translator = null,
        CancellationToken ct = default)
    {
        var outcome = new Outcome { EffectiveQuery = query };
        if (string.IsNullOrWhiteSpace(query)) return outcome;

        // 不是中文 → 原样查询
        if (!ContainsChinese(query))
        {
            try { outcome.Hits.AddRange(await doSearch(query, ct)); }
            catch (Exception ex) { outcome.Error = ex.Message; }
            return outcome;
        }

        // 1) 先直接用原文查（有些资源的中文名确实被写进了 description，能命中）
        try
        {
            var direct = await doSearch(query, ct);
            if (direct.Count > 0)
            {
                outcome.Hits.AddRange(direct);
                return outcome;
            }
        }
        catch (Exception ex) { Log.Debug("ChineseSearch", "原文查询失败：" + ex.Message); }

        // 2) 内置词典
        var dict = TranslateByDictionary(query);
        if (dict.Count > 0)
        {
            var collected = new List<ModrinthService.Hit>();
            foreach (var (english, _) in dict)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var hits = await doSearch(english, ct);
                    foreach (var h in hits)
                        if (!collected.Any(c => c.Id == h.Id)) collected.Add(h);
                }
                catch (Exception ex) { Log.Debug("ChineseSearch", $"英文查询「{english}」失败：{ex.Message}"); }
            }
            if (collected.Count > 0)
            {
                outcome.Hits.AddRange(collected);
                outcome.EffectiveQuery = string.Join(" / ", dict.Select(d => d.English));
                outcome.QueryNote = "已按中文名匹配到英文关键字：" + outcome.EffectiveQuery;
                outcome.Rewritten = true;
                return outcome;
            }
        }

        // 3) AI 翻译兜底（需要用户在设置里配了翻译/助手模型）
        if (translator is not null)
        {
            try
            {
                var cleaned = CleanNoise(query);
                var translated = await translator.TranslateAsync(
                    "search:" + cleaned, "", cleaned, ct);
                var term = (translated?.Text ?? "").Trim();
                // 翻译结果要像英文关键字才用；含中文说明翻译没成功
                if (term.Length > 0 && !ContainsChinese(term) && term.Length < 60)
                {
                    var hits = await doSearch(term, ct);
                    if (hits.Count > 0)
                    {
                        outcome.Hits.AddRange(hits);
                        outcome.EffectiveQuery = term;
                        outcome.QueryNote = $"已译为「{term}」后搜索";
                        outcome.Rewritten = true;
                        return outcome;
                    }
                }
            }
            catch (Exception ex) { Log.Debug("ChineseSearch", "AI 翻译兜底失败：" + ex.Message); }
        }

        // 全都没命中：如实告诉用户，不编造
        outcome.QueryNote = "没找到匹配资源。可以试试英文名（例：sodium / iris / jei），或在设置里配置 AI 翻译后再用中文搜。";
        return outcome;
    }
}