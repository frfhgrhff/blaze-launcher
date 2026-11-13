using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

public enum VersionKind
{
    Release = 0,
    Snapshot = 1,
    AprilFools = 2,
    Ancient = 3,
}

/// <summary>
/// 把 Mojang 版本清单分成四类。
///
/// 官方清单只给了 release / snapshot / old_beta / old_alpha，愚人节版本混在快照里，
/// 所以这里靠 id 白名单 + 关键字把它们单独挑出来——这样界面上四种版本才有各自的图标。
/// </summary>
public static class VersionClassifier
{
    /// <summary>确认过的愚人节版本 id（含历史上的特殊版本号）。</summary>
    private static readonly HashSet<string> AprilIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "2.0",
        "15w14a",
        "1.RV-Pre1",
        "3D Shareware v1.34",
        "20w14infinite",
        "22w13oneBlockAtATime",
        "23w13a_or_b",
        "24w14potato",
        "25w14craftmine",
    };

    private static readonly Regex AprilPattern = new(
        "oneblockatatime|potato|craftmine|shareware|rv-pre|20w14|23w13a_or_b|^15w14a$|^2\\.0$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 1.0 ~ 1.6.x 都算「远古」：这批版本的资源结构（以及方块贴图）跟现代版本差得远，
    // 顺手把 alpha / beta / rc 的纯字母版本号也一起收进来。
    private static readonly Regex AncientRelease = new(@"^1\.[0-6](\.|$)", RegexOptions.Compiled);
    private static readonly Regex AncientCode = new(@"^([abc])\d", RegexOptions.Compiled);

    public static VersionKind Of(VersionManifest.VersionManifestEntry e)
    {
        var id = e.Id ?? "";
        var type = e.Type ?? "release";

        if (AprilIds.Contains(id) || AprilPattern.IsMatch(id)) return VersionKind.AprilFools;

        if (type is "old_alpha" or "old_beta") return VersionKind.Ancient;
        if (type == "snapshot") return VersionKind.Snapshot;

        if (AncientRelease.IsMatch(id) || AncientCode.IsMatch(id)) return VersionKind.Ancient;
        return VersionKind.Release;
    }

    public static string Label(VersionKind kind) => kind switch
    {
        VersionKind.Release => "正式版",
        VersionKind.Snapshot => "快照版",
        VersionKind.AprilFools => "愚人节版",
        _ => "远古版",
    };

    /// <summary>对应的方块图标资源。</summary>
    public static string Icon(VersionKind kind) => kind switch
    {
        VersionKind.Release => "icons/ver-release.png",
        VersionKind.Snapshot => "icons/ver-snapshot.png",
        VersionKind.AprilFools => "icons/ver-april.png",
        _ => "icons/ver-old.png",
    };

    public static IEnumerable<VersionManifest.VersionManifestEntry> Where(
        IEnumerable<VersionManifest.VersionManifestEntry> all, VersionKind kind) =>
        all.Where(e => Of(e) == kind);

    // ---------------------------------------------------------------- 版本号识别

    /// <summary>现代正式版版本号：1.8 / 1.21.11 / 1.20.1 这种。</summary>
    private static readonly Regex ModernVersion = new(@"^\d+\.\d+(\.\d+)?$", RegexOptions.Compiled);

    /// <summary>快照版本号：24w14a / 23w13a 这种。</summary>
    private static readonly Regex SnapshotVersion = new(@"^\d{2}w\d{2}[a-z]$", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>远古版本号：a1.2.6 / b1.7.3 / 1.0 / 1.6.4 这种（ModernVersion 也覆盖 1.x）。</summary>
    private static readonly Regex AncientVersion = new(@"^[ab]\d+(\.\d+)*[a-z]?$", RegexOptions.Compiled);

    /// <summary>
    /// 判断一个字符串是不是「可以直接拿去查 Modrinth 的 Minecraft 版本号」。
    ///
    /// 例：1.21.11 ✔  1.21 ✔  24w14a ✔  a1.2.6 ✔
    ///     1.21.11-Fabric 0.19.3 ✘ （带加载器和构建号，不是纯版本号）
    ///     fabric-loader-0.20.1-1.21.1 ✘
    /// </summary>
    public static bool LooksLikeMinecraftVersion(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var v = s.Trim();
        if (v.Length > 24) return false;
        return ModernVersion.IsMatch(v) || SnapshotVersion.IsMatch(v) || AncientVersion.IsMatch(v);
    }

    /// <summary>
    /// 从任意名字里抠出 Minecraft 版本号。找不到返回 null。
    ///
    /// 处理的是真实存在的实例命名习惯：
    ///   1.21.11-Fabric 0.19.3      → 1.21.11
    ///   fabric-loader-0.20.1-1.21.1 → 1.21.1（取最后一个像版本号的）
    ///   Fabric 1.21.11              → 1.21.11
    ///   1.21.11                     → 1.21.11
    ///   OptiFine_1.21.11_HD_U_J1    → 1.21.11
    ///
    /// 关键点：要从**右往左**找，因为加载器版本号（0.20.1）往往排在游戏版本号前面，
    /// 从左往右找会把 0.20.1 误当成游戏版本。
    /// </summary>
    public static string? ExtractMinecraftVersion(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = name.Trim();

        // 整体就是版本号
        if (LooksLikeMinecraftVersion(text)) return text;

        // 按非版本字符切分，收集所有「像版本号」的片段
        var tokens = Regex.Split(text, @"[^0-9A-Za-z\.]+")
            .Select(t => t.Trim('.'))
            .Where(t => t.Length > 0)
            .ToList();

        var candidates = new List<string>();
        foreach (var token in tokens)
        {
            if (SnapshotVersion.IsMatch(token)) { candidates.Add(token); continue; }

            // 片段可能还粘着前缀（如 "v1.21"），去掉非数字前缀再判断
            var cleaned = Regex.Match(token, @"\d+\.\d+(\.\d+)?").Value;
            if (cleaned.Length > 0 && ModernVersion.IsMatch(cleaned))
                candidates.Add(cleaned);
        }

        // 只要 1.x / 更大的版本：加载器版本通常是 0.x，直接排除
        var gameLike = candidates
            .Where(v => !v.StartsWith("0.", StringComparison.Ordinal))
            .ToList();
        if (gameLike.Count == 0) gameLike = candidates;
        if (gameLike.Count == 0) return null;

        // 取最靠右的那个：真正紧跟实例名的游戏版本一般排在最后
        return gameLike[^1];
    }
}
