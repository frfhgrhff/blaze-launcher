using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 「按实例筛选资源」的判定核心。
///
/// 这里刻意做成纯函数 + 可注入数据的小对象：UI 只是把实例和资源版本喂进来，
/// 判定逻辑可以脱离界面直接跑自检（--filter-selftest），
/// 不会再出现「界面上看着兼容、装下去才发现版本不对」。
/// </summary>
public sealed record ResourceTarget(string InstanceName, string McVersion, IReadOnlyList<string> Loaders)
{
    /// <summary>界面上显示的加载器文案，例如 Fabric / Forge + Fabric。</summary>
    public string LoaderText => Loaders.Count == 0 ? "原版" : string.Join(" + ", Loaders.Select(Pretty));

    /// <summary>过滤条件的一行摘要：「1.21.11 · Fabric」。</summary>
    public string Condition => McVersion.Length == 0 ? LoaderText : $"{McVersion} · {LoaderText}";

    /// <summary>实例卡片上的名字：优先显示自定义名，退化成目录名。</summary>
    public string Display => InstanceName;

    public static ResourceTarget Empty { get; } = new("", "", Array.Empty<string>());

    /// <summary>
    /// 从实例解析出「游戏版本 + 加载器」。
    ///
    /// 实例的 VersionId 经常是 fabric-loader-0.19.3-1.21.1 这种带加载器版本号的串，
    /// 直接丢给 Modrinth 会一条都搜不到，所以先按纯版本号判定，再退回到命名里抠。
    /// </summary>
    public static ResourceTarget FromInstance(McInstance instance)
    {
        var version = ResolveMcVersion(instance);
        var loaders = instance.Loaders
            .Select(ModrinthService.NormLoader)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ResourceTarget(instance.DisplayName ?? instance.Name, version, loaders);
    }

    private static string ResolveMcVersion(McInstance instance)
    {
        if (VersionClassifier.LooksLikeMinecraftVersion(instance.VersionId))
            return instance.VersionId.Trim();

        var fromId = VersionClassifier.ExtractMinecraftVersion(instance.VersionId);
        if (fromId is not null) return fromId;

        var fromName = VersionClassifier.ExtractMinecraftVersion(instance.Name);
        if (fromName is not null) return fromName;

        return VersionClassifier.ExtractMinecraftVersion(instance.DisplayName) ?? "";
    }

    /// <summary>Modrinth 的加载器标识是小写，展示时还原成常见写法。</summary>
    public static string Pretty(string loader) => loader.ToLowerInvariant() switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        "optifine" => "OptiFine",
        "liteloader" => "LiteLoader",
        "rift" => "Rift",
        _ => loader,
    };
}

/// <summary>一条资源的兼容性结论。Reason 为 null 表示兼容。</summary>
public sealed record Compatibility(bool Ok, string? Reason)
{
    public static Compatibility Compatible { get; } = new(true, null);
}

public static class ResourceFilter
{
    /// <summary>
    /// 判定一条资源的版本数据是否适配目标实例。
    /// </summary>
    /// <param name="target">当前实例（版本 + 加载器）。</param>
    /// <param name="gameVersions">资源声明的游戏版本（Modrinth hit.versions）。</param>
    /// <param name="loaders">资源声明的加载器（Modrinth hit.categories 里的 fabric / forge…）。</param>
    /// <param name="kind">资源类型：mod / modpack / resourcepack / shader …</param>
    public static Compatibility Judge(ResourceTarget target, IReadOnlyList<string>? gameVersions,
        IReadOnlyList<string>? loaders, string kind)
    {
        var versions = Clean(gameVersions);
        var resLoaders = Clean(loaders);

        // 加载器：只有模组强绑定加载器。原版实例（没有加载器）不判，避免把 Fabric 模组全标红。
        if (kind == "mod" && target.Loaders.Count > 0 && resLoaders.Count > 0)
        {
            var overlap = resLoaders.Any(l => target.Loaders.Contains(l, StringComparer.OrdinalIgnoreCase));
            if (!overlap)
                return new Compatibility(false, $"需要 {JoinLoaders(resLoaders)}，当前 {JoinLoaders(target.Loaders)}");
        }

        // 游戏版本：光影的版本字段经常只写个大概，判了反而误伤，跳过。
        if (kind != "shader" && target.McVersion.Length > 0 && versions.Count > 0)
        {
            if (!versions.Contains(target.McVersion, StringComparer.OrdinalIgnoreCase))
                return new Compatibility(false, $"需要 {DescribeVersions(versions)}，当前 {target.McVersion}");
        }

        return Compatibility.Compatible;
    }

    /// <summary>把 Modrinth 的 categories 里混着的加载器挑出来。</summary>
    private static readonly string[] LoaderIds = { "fabric", "forge", "neoforge", "quilt", "optifine", "liteloader", "rift" };

    public static List<string> PickLoaders(IEnumerable<string>? categories)
    {
        if (categories is null) return new List<string>();
        return categories
            .Where(c => LoaderIds.Contains(c.ToLowerInvariant(), StringComparer.Ordinal))
            .Select(c => c.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static List<string> Clean(IReadOnlyList<string>? source) =>
        source is null
            ? new List<string>()
            : source.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string JoinLoaders(IReadOnlyList<string> loaders) =>
        string.Join(" / ", loaders.Select(ResourceTarget.Pretty));

    /// <summary>「1.21.1 / 1.21 / 1.20.6 等 14 个版本」——只列最新的 3 个，别把整行撑爆。</summary>
    public static string DescribeVersions(IReadOnlyList<string> versions)
    {
        var sorted = versions
            .OrderByDescending(v => v, Comparer<string>.Create(CompareGameVersions))
            .ToList();
        var head = string.Join(" / ", sorted.Take(3));
        return sorted.Count > 3 ? $"{head} 等 {sorted.Count} 个版本" : head;
    }

    /// <summary>版本号比较：1.21.11 &gt; 1.21.4 &gt; 1.21；快照按字符串降序排在后面。</summary>
    public static int CompareGameVersions(string? a, string? b)
    {
        var pa = Split(a);
        var pb = Split(b);
        if (pa is null || pb is null) return string.CompareOrdinal(a, b);

        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return string.CompareOrdinal(a, b);
    }

    private static int[]? Split(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var parts = v.Trim().Split('.');
        var nums = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out nums[i])) return null;
        return nums;
    }

    // ------------------------------------------------------------------ 自检

    /// <summary>
    /// 兼容性判定的自检（--filter-selftest）。
    ///
    /// 用「实例 1.21.11 / Fabric」去判几条真实形态的资源版本数据：
    /// 完全匹配、只支持老版本、加载器不对、光影不判版本、原版实例不判加载器。
    /// 返回 0 = 全部通过。
    /// </summary>
    public static int SelfTest(Action<string> print)
    {
        var target = new ResourceTarget("实例 1.21.11-Fabric", "1.21.11", new[] { "fabric" });
        var failures = 0;

        void Case(string name, Compatibility actual, bool expectOk, string? expectReasonPart)
        {
            var ok = actual.Ok == expectOk &&
                     (expectReasonPart is null
                         ? actual.Reason is null
                         : actual.Reason is not null && actual.Reason.Contains(expectReasonPart, StringComparison.Ordinal));
            if (!ok) failures++;
            print($"[{(ok ? "PASS" : "FAIL")}] {name}\n" +
                  $"        => 兼容={actual.Ok} 原因={actual.Reason ?? "(无)"}" +
                  (ok ? "" : $"\n        期望 兼容={expectOk} 原因含「{expectReasonPart}」"));
        }

        print($"目标实例：{target.Display}（{target.Condition}）");

        Case("sodium 1.21.11 / fabric（完全匹配）",
            Judge(target, new[] { "1.21.11", "1.21.10" }, new[] { "fabric" }, "mod"),
            true, null);

        Case("某个只支持 1.20.1 的模组",
            Judge(target, new[] { "1.20.1" }, new[] { "fabric" }, "mod"),
            false, "需要 1.20.1，当前 1.21.11");

        Case("多版本资源：最新的 3 个列出来 + 总数",
            Judge(target, new[] { "1.20.1", "1.21.1", "1.21.4", "1.20.4", "1.19.4" }, new[] { "fabric" }, "mod"),
            false, "需要 1.21.4 / 1.21.1 / 1.20.4 等 5 个版本，当前 1.21.11");

        Case("加载器不对：只出 Forge 版",
            Judge(target, new[] { "1.21.11" }, new[] { "forge" }, "mod"),
            false, "需要 Forge，当前 Fabric");

        Case("加载器多合一：Fabric + NeoForge",
            Judge(target, new[] { "1.21.11" }, new[] { "neoforge", "fabric" }, "mod"),
            true, null);

        Case("光影不判游戏版本（版本字段常年不全）",
            Judge(target, new[] { "1.20.1" }, new[] { "iris" }, "shader"),
            true, null);

        Case("资源包只看版本",
            Judge(target, new[] { "1.20.1" }, Array.Empty<string>(), "resourcepack"),
            false, "需要 1.20.1，当前 1.21.11");

        Case("原版实例（无加载器）不因加载器被判不兼容",
            Judge(new ResourceTarget("原版 1.21.11", "1.21.11", Array.Empty<string>()),
                new[] { "1.21.11" }, new[] { "fabric" }, "mod"),
            true, null);

        Case("资源没写版本（数据缺失）：不误判",
            Judge(target, Array.Empty<string>(), new[] { "fabric" }, "mod"),
            true, null);

        // 版本号比较：确保「取最新 3 个」不是按字符串排的（"1.21.9" > "1.21.11" 是错的）
        var ordered = new[] { "1.21.9", "1.21.11", "1.21.1" }
            .OrderByDescending(v => v, Comparer<string>.Create(CompareGameVersions))
            .ToArray();
        var orderOk = ordered.SequenceEqual(new[] { "1.21.11", "1.21.9", "1.21.1" });
        if (!orderOk) failures++;
        print($"[{(orderOk ? "PASS" : "FAIL")}] 版本排序 1.21.11 > 1.21.9 > 1.21.1\n        => {string.Join(" > ", ordered)}");

        print(failures == 0 ? "自检结果：全部通过" : $"自检结果：{failures} 项失败");
        return failures;
    }
}
