using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

/// <summary>某天某个实例玩了多少分钟（日历明细用）。</summary>
public sealed class PlayDayInstance
{
    /// <summary>日期（yyyy-MM-dd）。</summary>
    public string Day { get; set; } = "";

    /// <summary>实例名（与实例目录里的名字一致）。</summary>
    public string Instance { get; set; } = "";

    /// <summary>当天累计分钟数。</summary>
    public int Minutes { get; set; }
}

/// <summary>
/// 游玩记录：只记"哪天玩过、大概多久"，用来在首页画日历热力图。
/// 存成本地 json，不上传。
/// </summary>
public sealed class PlayLog
{
    /// <summary>日期（yyyy-MM-dd）→ 当天累计分钟数。</summary>
    public Dictionary<string, int> Days { get; set; } = new();

    /// <summary>按「天 + 实例」拆开的明细，日历点开某天时用。旧版本没有这段数据，读出来就是空列表。</summary>
    public List<PlayDayInstance> Sessions { get; set; } = new();

    public static PlayLog Load() => Json.Load<PlayLog>(Paths.PlaysFile) ?? new PlayLog();

    public void Save() => Json.Save(Paths.PlaysFile, this);

    private static string Key(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>记一次游玩（分钟），不区分实例。</summary>
    public void Add(DateTime day, int minutes) => Add(day, minutes, null);

    /// <summary>记一次游玩（分钟）。给了实例名时顺手补一份「当天该实例」的明细。</summary>
    public void Add(DateTime day, int minutes, string? instance)
    {
        if (minutes <= 0) minutes = 1;
        var k = Key(day);
        Days[k] = Days.TryGetValue(k, out var old) ? old + minutes : minutes;

        if (!string.IsNullOrWhiteSpace(instance))
        {
            var session = Sessions.FirstOrDefault(s => s.Day == k &&
                                                       string.Equals(s.Instance, instance, StringComparison.Ordinal));
            if (session is null)
                Sessions.Add(new PlayDayInstance { Day = k, Instance = instance, Minutes = minutes });
            else
                session.Minutes += minutes;
        }

        // 只留最近两年，避免文件无限膨胀
        var cutoff = Key(DateTime.Today.AddYears(-2));
        foreach (var key in Days.Keys.Where(x => string.CompareOrdinal(x, cutoff) < 0).ToList())
            Days.Remove(key);
        Sessions.RemoveAll(s => string.CompareOrdinal(s.Day, cutoff) < 0);
        Save();
    }

    /// <summary>某天各实例的游玩明细（没有明细时返回空列表，调用方别自己编数据）。</summary>
    public IReadOnlyList<PlayDayInstance> SessionsOn(DateTime day)
    {
        var k = Key(day);
        return Sessions.Where(s => s.Day == k).ToList();
    }

    public int MinutesOn(DateTime day) => Days.TryGetValue(Key(day), out var m) ? m : 0;

    public bool PlayedOn(DateTime day) => MinutesOn(day) > 0;

    public int DaysPlayedThisYear => Days.Keys.Count(k => k.StartsWith(DateTime.Today.Year.ToString(), StringComparison.Ordinal));

    public int TotalDays => Days.Count;

    public int CurrentStreak()
    {
        var streak = 0;
        var day = DateTime.Today;
        // 今天还没玩不算断，从昨天开始数
        if (!PlayedOn(day)) day = day.AddDays(-1);
        while (PlayedOn(day))
        {
            streak++;
            day = day.AddDays(-1);
        }
        return streak;
    }

    /// <summary>最近 n 天里玩过的天数。</summary>
    public int PlayedInLast(int n)
    {
        var count = 0;
        for (var i = 0; i < n; i++)
            if (PlayedOn(DateTime.Today.AddDays(-i))) count++;
        return count;
    }
}
