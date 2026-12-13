using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Quartzcraft.Services;

/// <summary>
/// Minecraft 版本约束匹配器。
///
/// 为什么需要它：
/// 之前判定「版本不符」用的是 `constraint.Contains(instanceMc)` —— 只对**完全相等**
/// 的写法有效。但真实模组里的 `depends.minecraft` 有至少 6 种形式：
///
///   · 1.21.11                   精确
///   · 1.21.x                    通配
///   · >=1.21.10                 下限
///   · >=1.21.11- &lt;1.21.12-      区间（Fabric 常见，末尾的 - 是预发布标记）
///   · >=1.21.9-beta.1           带预发布后缀
///   · *                         不限
///
/// 用 Contains 判这些全是 false，于是**装了一堆在游戏里跑得好好的模组**，
/// 启动器却报一片「版本不符」。这不是用户的问题，是判定方式太原始。
///
/// 这里实现一个足够用的约束解析器：支持比较符（&gt;= &lt;= &gt; &lt; =）、空格分隔的多条件、
/// x/* 通配、以及末尾的 - 后缀（Fabric 的预发布分隔符，语义上忽略）。
/// </summary>
public static class VersionConstraint
{
    /// <summary>版本号：主.次.补丁，补丁可缺省。</summary>
    private readonly record struct Ver(int Major, int Minor, int Patch) : IComparable<Ver>
    {
        public int CompareTo(Ver other)
        {
            if (Major != other.Major) return Major.CompareTo(other.Major);
            if (Minor != other.Minor) return Minor.CompareTo(other.Minor);
            return Patch.CompareTo(other.Patch);
        }

        public override string ToString() => $"{Major}.{Minor}.{Patch}";
    }

    private static Ver? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // 去掉前后空白与末尾的 - 号（Fabric 用它标记预发布，语义上不影响比较）
        var s = text.Trim().TrimEnd('-', '+');
        var m = Regex.Match(s, @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;

        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        var patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        return new Ver(major, minor, patch);
    }

    /// <summary>
    /// 判断实例版本是否满足模组声明的约束。
    ///
    /// 解析失败时**返回 true**（视为兼容）：
    /// 无法理解的约束不应该冤枉用户 —— 宁可漏报，也不要误报让人去卸能用的模组。
    /// </summary>
    public static bool Satisfies(string? constraint, string? instanceVersion)
    {
        if (string.IsNullOrWhiteSpace(constraint)) return true;
        if (string.IsNullOrWhiteSpace(instanceVersion)) return true;

        var raw = constraint.Trim();

        // * 或空 → 不限
        if (raw is "*" or "x" or "~") return true;

        var actual = Parse(instanceVersion);
        if (actual is null) return true;

        // 空格分隔的多条件，全部满足才算通过
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return true;

        foreach (var part in parts)
        {
            if (!MatchOne(part, actual.Value)) return false;
        }
        return true;
    }

    private static bool MatchOne(string token, Ver actual)
    {
        if (string.IsNullOrWhiteSpace(token) || token is "*" or "x") return true;

        var t = token.Trim();

        // 连字符区间：1.21.9-1.21.11 表示「1.21.9 到 1.21.11 之间」。
        // 注意要先于「去掉末尾 -」的逻辑判断，否则会被当成预发布后缀干掉。
        // 规则：形如 A-B 且两侧都能解析成版本号，才视为区间。
        var dash = t.IndexOf('-');
        if (dash > 0 && dash < t.Length - 1)
        {
            var lo = Parse(t[..dash]);
            var hi = Parse(t[(dash + 1)..]);
            if (lo is not null && hi is not null)
                return actual.CompareTo(lo.Value) >= 0 && actual.CompareTo(hi.Value) <= 0;
        }

        // 处理比较符前缀。Parse 失败时保守视为「不限制」（返回 true），
        // 避免因看不懂的约束把能用的模组判成不兼容。
        if (t.StartsWith(">=", StringComparison.Ordinal))
        {
            var v = Parse(t[2..]);
            return v is null || actual.CompareTo(v.Value) >= 0;
        }
        if (t.StartsWith("<=", StringComparison.Ordinal))
        {
            var v = Parse(t[2..]);
            return v is null || actual.CompareTo(v.Value) <= 0;
        }
        if (t.StartsWith(">", StringComparison.Ordinal))
        {
            var v = Parse(t[1..]);
            return v is null || actual.CompareTo(v.Value) > 0;
        }
        if (t.StartsWith("<", StringComparison.Ordinal))
        {
            var v = Parse(t[1..]);
            return v is null || actual.CompareTo(v.Value) < 0;
        }
        if (t.StartsWith("=", StringComparison.Ordinal))
            return MatchWildcard(t[1..], actual);

        // 没有比较符 → 精确或通配匹配
        return MatchWildcard(t, actual);
    }

    /// <summary>处理 1.21.x / 1.21.* / 1.21.11 这类写法。</summary>
    private static bool MatchWildcard(string token, Ver actual)
    {
        var parts = token.Trim().TrimEnd('-', '+').Split('.');

        // 1.21.x → 只比主次
        if (parts.Length >= 2 && (parts[^1] is "x" or "*"))
        {
            if (!int.TryParse(parts[0], out var major)) return true;
            if (!int.TryParse(parts[1], out var minor)) return true;
            return actual.Major == major && actual.Minor == minor;
        }

        // 1.21 → 主次匹配即可（Minecraft 里 1.21 指整个 1.21 系列）
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], out var major)) return true;
            if (!int.TryParse(parts[1], out var minor)) return true;
            return actual.Major == major && actual.Minor == minor;
        }

        // 完整版本号
        var target = Parse(token);
        if (target is null) return true;   // 解析失败 → 视为兼容
        return actual.CompareTo(target.Value) == 0;
    }

    /// <summary>
    /// 给界面用的一句话解释：约束是否满足，不满足时差在哪。
    /// </summary>
    public static string Explain(string? constraint, string? instanceVersion)
    {
        if (string.IsNullOrWhiteSpace(constraint)) return "未声明版本要求";
        return Satisfies(constraint, instanceVersion)
            ? $"兼容（要求 {constraint}）"
            : $"不兼容（要求 {constraint}，当前 {instanceVersion}）";
    }
}
