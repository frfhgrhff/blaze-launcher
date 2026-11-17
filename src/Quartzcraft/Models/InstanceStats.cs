using System;
using System.Collections.Generic;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

/// <summary>
/// 单个实例的游玩统计。
/// 单独存在数据目录，而不是写进实例的 quartzcraft.json：共享实例的原目录可能被别的
/// 启动器设成只读，写不进去的话统计就会静默丢失。
/// </summary>
public sealed class InstanceStatsEntry
{
    /// <summary>累计秒数。</summary>
    public long Seconds { get; set; }

    /// <summary>启动次数。</summary>
    public int Launches { get; set; }

    /// <summary>最近一次启动时间。</summary>
    public DateTime? LastLaunch { get; set; }
}

public sealed class InstanceStats
{
    /// <summary>key = 「游戏目录|实例名」，与实例所在目录绑定，改显示名不影响统计。</summary>
    public Dictionary<string, InstanceStatsEntry> Items { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static InstanceStats Load() => Json.Load<InstanceStats>(Paths.InstanceStatsFile) ?? new InstanceStats();

    public void Save()
    {
        try { Json.Save(Paths.InstanceStatsFile, this); }
        catch (Exception ex) { Log.Warn("Stats", "游玩统计写入失败：" + ex.Message); }
    }

    public static string Key(McInstance instance) =>
        (instance.GameDir + "|" + instance.Name).ToLowerInvariant();

    public InstanceStatsEntry Get(McInstance instance) =>
        Items.TryGetValue(Key(instance), out var entry) ? entry : new InstanceStatsEntry();

    /// <summary>启动时记一笔：次数 +1，刷新最近启动时间。</summary>
    public void MarkLaunch(McInstance instance, DateTime at)
    {
        var key = Key(instance);
        if (!Items.TryGetValue(key, out var entry))
        {
            entry = new InstanceStatsEntry();
            Items[key] = entry;
        }
        entry.Launches++;
        entry.LastLaunch = at;
        Save();
    }

    /// <summary>游戏退出时补上本次时长。</summary>
    public void AddSeconds(McInstance instance, long seconds)
    {
        if (seconds <= 0) return;
        var key = Key(instance);
        if (!Items.TryGetValue(key, out var entry))
        {
            entry = new InstanceStatsEntry();
            Items[key] = entry;
        }
        entry.Seconds += seconds;
        Save();
    }

    /// <summary>把秒数写成「3 小时 12 分」「48 分」「不到 1 分」这种给人看的形式。</summary>
    public static string DescribeSeconds(long seconds)
    {
        if (seconds <= 0) return "还没有记录";
        if (seconds < 60) return "不到 1 分钟";
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        return $"{span.Minutes} 分钟";
    }
}
