using System;
using System.Collections.Generic;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// JVM 参数预设。
///
/// 为什么需要：调 JVM 参数是新手最容易被劝退的一步——满屏 `-XX:` 开关，
/// 抄错一个等于白调，而且不同机器的最佳组合还不一样。
/// Prism / PCL2 都提供「点一下就用」的预设，这里做同样的事，但**每条预设都写明取舍**，
/// 不搞「一键神仙优化」那种玄学。
///
/// 设计原则：
///   · 预设只是「参数片段」，不覆盖用户自己写的；应用时是追加/替换固定段，不是清空；
///   · 每条都标注适用场景和代价（例如 ZGC 会多吃内存、大页需要 root）；
///   · 不预设 `-Xmx`，内存由实例自己的设置决定——那里已经做了 clamp 与推荐值；
///   · 全部附带中文说明，用户看得懂才不会乱开。
/// </summary>
public static class JvmPresets
{
    /// <summary>一条预设。</summary>
    public sealed record Preset(
        string Id,
        string Name,
        string Summary,
        string Detail,
        string[] Args,
        bool Recommended = false);

    /// <summary>
    /// 内置预设。顺序即界面上显示的顺序，把「推荐」放最前面。
    /// </summary>
    public static readonly IReadOnlyList<Preset> All = new Preset[]
    {
        new(
            "balanced",
            "均衡（推荐）",
            "G1 GC + 合理停顿目标，适合绝大多数机器",
            "G1 是 Java 9 起的默认收集器，在「吞吐」和「停顿」之间平衡得最好。\n" +
            "这几项是社区长期验证过的常见调优，不会引入额外风险：\n" +
            "  G1NewSizePercent=20    年轻代起始占比\n" +
            "  G1ReservePercent=20    预留空间，降低 Full GC 概率\n" +
            "  MaxGCPauseMillis=50    目标停顿 50ms\n" +
            "  G1HeapRegionSize=32M   大堆（8G+）时减少区域数量\n" +
            "如果不知道选什么，就用这个。",
            new[]
            {
                "-XX:+UseG1GC",
                "-XX:G1NewSizePercent=20",
                "-XX:G1ReservePercent=20",
                "-XX:MaxGCPauseMillis=50",
                "-XX:G1HeapRegionSize=32M",
            },
            Recommended: true),

        new(
            "lowlatency",
            "低延迟（模组多 / 卡顿明显）",
            "ZGC 分代模式，停顿更短，但吃更多内存",
            "ZGC 能把 GC 停顿压到 1ms 级别，代价是多用 10~20% 内存，且需要\n" +
            "Java 21+（分代 ZGC 需要 21+，非分代需要 17+）。\n" +
            "适合：大量模组、红石机器多、跑着跑着一顿一顿的整合包。\n" +
            "不适合：内存紧张（<8G 给游戏）、Java 17 以下的实例。",
            new[]
            {
                "-XX:+UseZGC",
                "-XX:+ZGenerational",
                "-XX:+AlwaysPreTouch",
            }),

        new(
            "throughput",
            "高吞吐（服务器 / 大量区块加载）",
            "Parallel GC，单次停顿长但总吞吐高",
            "Parallel GC 会让 GC 线程尽量跑满，单位时间处理量最大，\n" +
            "但单次停顿可能上百毫秒。\n" +
            "适合：本地开服、跑区块预生成、单机长时间挂机。\n" +
            "不适合：需要稳定帧率的游戏过程。",
            new[]
            {
                "-XX:+UseParallelGC",
                "-XX:+UseParallelOldGC",
                "-XX:ParallelGCThreads=8",
            }),

        new(
            "largeheap",
            "大堆（16G 以上）",
            "大内存专用的 G1 参数，避免区域过多导致卡顿",
            "堆超过 16G 时，G1 默认的区域切分会变得很碎，\n" +
            "反而出现「内存够却卡」的现象。这组参数加大区域、拉长停顿目标。\n" +
            "如果堆小于 16G，不要用——反而更慢。",
            new[]
            {
                "-XX:+UseG1GC",
                "-XX:G1HeapRegionSize=32M",
                "-XX:MaxGCPauseMillis=100",
                "-XX:G1NewSizePercent=30",
                "-XX:G1MaxNewSizePercent=40",
                "-XX:InitiatingHeapOccupancyPercent=15",
            }),

        new(
            "debug",
            "诊断（崩溃排查）",
            "打开 GC 日志与堆转储，崩溃后能分析原因",
            "排查「内存溢出」「突然卡死」时需要这些：\n" +
            "  GC 日志         记录每次回收的耗时与堆占用\n" +
            "  HeapDumpOnOOM   内存溢出时自动导出堆快照\n" +
            "注意：GC 日志会持续写盘，日常游玩不要开。\n" +
            "日志位置由启动器的 LogsDir 决定。",
            new[]
            {
                "-XX:+HeapDumpOnOutOfMemoryError",
                "-XX:+PrintGCDetails",
                "-XX:+PrintGCDateStamps",
                "-Xloggc:gc.log",
            }),

        new(
            "compat",
            "兼容（老版本 / 老 Java）",
            "只保留最基础的开关，避免老版本不认识的参数",
            "远古版本（1.12 及更早）用的 Java 8 不认识很多新参数，\n" +
            "写了会直接报「Unrecognized VM option」启动失败。\n" +
            "这个预设只留 Java 8 也支持的部分。",
            new[]
            {
                "-XX:+UseG1GC",
                "-XX:MaxGCPauseMillis=50",
            }),
    };

    /// <summary>按 id 取预设。</summary>
    public static Preset? Find(string? id) =>
        All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 把预设应用到现有的参数列表上。
    ///
    /// 规则：
    ///   · 先移除「同类」的旧参数（例如已有 -XX:+UseG1GC 就换掉它），
    ///     避免 -XX:+UseG1GC 和 -XX:+UseZGC 同时存在导致 JVM 报错；
    ///   · 再追加新参数；
    ///   · 保留用户自己写的其它参数（-Dxxx、-javaagent 等）。
    /// </summary>
    public static List<string> Apply(IEnumerable<string>? existing, Preset preset)
    {
        var keep = new List<string>();
        var conflicts = ConflictPrefixes(preset.Id);

        foreach (var arg in existing ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            // 只要是同族的 GC / 日志类开关就丢掉，避免互相冲突
            if (conflicts.Any(c => arg.StartsWith(c, StringComparison.OrdinalIgnoreCase)))
                continue;
            keep.Add(arg);
        }

        foreach (var arg in preset.Args)
            if (!keep.Contains(arg)) keep.Add(arg);

        return keep;
    }

    /// <summary>
    /// 每个预设会「接管」的参数前缀。应用时先清掉这些前缀的旧参数。
    ///
    /// 关键是 GC 选择器：同时给两个 -XX:+Use?GC，JVM 会启动失败。
    /// </summary>
    private static string[] ConflictPrefixes(string presetId) => presetId switch
    {
        "balanced" or "largeheap" => new[]
        {
            "-XX:+UseG1GC", "-XX:+UseZGC", "-XX:+UseParallelGC", "-XX:+UseParallelOldGC",
            "-XX:+UseSerialGC", "-XX:+UseShenandoahGC",
            "-XX:G1NewSizePercent", "-XX:G1ReservePercent", "-XX:MaxGCPauseMillis",
            "-XX:G1HeapRegionSize", "-XX:G1MaxNewSizePercent",
            "-XX:InitiatingHeapOccupancyPercent",
        },
        "lowlatency" => new[]
        {
            "-XX:+UseG1GC", "-XX:+UseZGC", "-XX:+UseParallelGC", "-XX:+UseParallelOldGC",
            "-XX:+UseSerialGC", "-XX:+UseShenandoahGC", "-XX:+ZGenerational",
        },
        "throughput" => new[]
        {
            "-XX:+UseG1GC", "-XX:+UseZGC", "-XX:+UseParallelGC", "-XX:+UseParallelOldGC",
            "-XX:+UseSerialGC", "-XX:+UseShenandoahGC", "-XX:ParallelGCThreads",
        },
        "debug" => new[]
        {
            "-XX:+HeapDumpOnOutOfMemoryError", "-XX:+PrintGCDetails",
            "-XX:+PrintGCDateStamps", "-Xloggc",
        },
        "compat" => new[]
        {
            "-XX:+UseG1GC", "-XX:+UseZGC", "-XX:+UseParallelGC", "-XX:+UseParallelOldGC",
            "-XX:+UseSerialGC", "-XX:MaxGCPauseMillis",
        },
        _ => Array.Empty<string>(),
    };

    /// <summary>
    /// 根据实例情况给一个建议（不自动应用，只提示）。
    ///
    /// 这比「静默优化」更诚实：启动器不该偷偷改用户的参数，
    /// 但应该告诉用户「你这个配置可能有更好的选择」。
    /// </summary>
    public static string? Suggest(int? memoryMb, int? javaMajor, bool manyMods)
    {
        if (memoryMb is null or < 2048 && manyMods)
            return "模组较多但分配给游戏的内存不足 2G，建议先调大内存再考虑 GC 调优。";

        if (javaMajor is { } jv && jv < 17)
            return "这个实例用的是 Java " + jv + "，ZGC 之类的新参数不支持，建议用「兼容」预设。";

        if (memoryMb is { } mb && mb >= 16384)
            return "分配内存超过 16G，建议套用「大堆」预设，否则 G1 区域过碎反而卡顿。";

        if (manyMods)
            return "模组数量较多，如果游戏中有明显卡顿，可以试试「低延迟」预设（需要 Java 21+）。";

        return null;
    }

    /// <summary>把参数列表拼成可读文本（界面显示用）。</summary>
    public static string ToText(IEnumerable<string> args) => string.Join(' ', args.Where(a => !string.IsNullOrWhiteSpace(a)));
}