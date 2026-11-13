using System;
using System.IO;
using System.Linq;

namespace Quartzcraft.Services;

/// <summary>
/// 内存建议：按物理内存总量和实例里的模组数量给出一个不容易爆栈、也不至于让系统开始换页的数值。
/// 规则很朴素但有效：
///   · 基准 = 物理内存的 40%，夹在 2G ~ 8G 之间；
///   · 模组每多 40 个加 512M，大型整合包（200+）能拿到 6G 以上；
///   · 永远给系统留至少 2G 或者 30% 的物理内存（取较大者），避免开游戏后整机卡死；
///   · 32 位 Java 最多给 1G。
/// </summary>
public static class MemoryAdvisor
{
    /// <summary>物理内存总量（MB）。取不到时按 8G 估。</summary>
    public static int TotalMemoryMb()
    {
        try
        {
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (total > 0)
                return (int)Math.Min(int.MaxValue, total / 1024 / 1024);
        }
        catch
        {
            // 某些精简运行时拿不到，走兜底
        }
        return 8192;
    }

    /// <summary>统计实例 mods 目录下的 .jar 数量（只数文件，不解压，很快）。</summary>
    public static int CountMods(string contentRoot)
    {
        try
        {
            var dir = Path.Combine(contentRoot, "mods");
            if (!Directory.Exists(dir)) return 0;
            return Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly).Count();
        }
        catch
        {
            return 0;
        }
    }

    public sealed record Advice(int MemoryMb, int TotalMb, int Mods, string Reason);

    /// <summary>给出建议内存。mods 传 0 表示纯原版。</summary>
    public static Advice Recommend(int mods, int totalMb = 0, bool is32BitJava = false)
    {
        var total = totalMb > 0 ? totalMb : TotalMemoryMb();

        var suggested = (int)(total * 0.40);
        suggested = Math.Clamp(suggested, 2048, 8192);

        if (mods > 0)
        {
            // 每 40 个模组加 512M，最多再加 4G
            var extra = Math.Min(4096, (int)Math.Ceiling(mods / 40.0) * 512);
            suggested += extra;
        }

        // 给系统留出空间
        var reserve = Math.Max(2048, (int)(total * 0.30));
        var ceiling = total - reserve;
        if (ceiling >= 1024)
            suggested = Math.Min(suggested, ceiling);
        else
            ceiling = 1024;

        if (is32BitJava) suggested = Math.Min(suggested, 1024);

        suggested = Math.Clamp(suggested / 512 * 512, 512, Math.Max(512, ceiling));

        var reason = mods > 0
            ? $"物理内存 {total / 1024.0:0.#}G，检测到 {mods} 个模组，建议分配 {suggested / 1024.0:0.#}G"
            : $"物理内存 {total / 1024.0:0.#}G，没装模组，建议 {suggested / 1024.0:0.#}G";

        return new Advice(suggested, total, mods, reason);
    }

    /// <summary>给启动器界面用的一行摘要（不带换行，避免撑高卡片）。</summary>
    public static string Summary(int totalMb)
    {
        var total = totalMb > 0 ? totalMb : TotalMemoryMb();
        return $"本机物理内存约 {total / 1024.0:0.#} GB";
    }
}
