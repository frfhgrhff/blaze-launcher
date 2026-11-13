using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 截图中心：扫描各实例 <c>screenshots</c> 目录里的游戏截图，
/// 并按「游玩时间落在哪个存档的活跃区间内」把截图归到对应的世界。
/// 原版游戏把所有截图统一放在 screenshots 根目录，不区分世界，
/// 所以世界归属是根据截图拍摄时间与存档活动时间推断的（尽力而为）。
/// </summary>
public sealed class ScreenshotService
{
    public sealed class Shot
    {
        public string Path { get; set; } = "";
        public string FileName { get; set; } = "";
        public DateTime TakenAt { get; set; }
        public long SizeBytes { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public McInstance? Instance { get; set; }
        /// <summary>推断出的世界文件夹名；null 表示未能归类。</summary>
        public string? WorldFolder { get; set; }
        public string? WorldName { get; set; }

        public string InstanceName => Instance?.DisplayName ?? Instance?.Name ?? "未知实例";
        public string WorldText => WorldName ?? "未归档";
    }

    public sealed class WorldWindow
    {
        public string Folder { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime First { get; set; }
        public DateTime Last { get; set; }
    }

    private readonly WorldService _worlds = new();   // 预留：后续世界详情复用

    /// <summary>扫描一个实例的截图（非隔离实例用游戏根目录，隔离实例用实例目录）。</summary>
    public List<Shot> ScanInstance(McInstance instance)
    {
        var result = new List<Shot>();
        var dir = Path.Combine(instance.ContentRoot, "screenshots");
        if (!Directory.Exists(dir)) return result;

        List<WorldWindow>? windows = null;
        foreach (var file in EnumerateShots(dir))
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Length == 0) continue;
                var shot = new Shot
                {
                    Path = file,
                    FileName = Path.GetFileName(file),
                    TakenAt = info.LastWriteTime,
                    SizeBytes = info.Length,
                    Instance = instance,
                };
                (shot.Width, shot.Height) = ImageUtil.ReadPngSize(file) ?? (0, 0);
                windows ??= LoadWorldWindows(instance);
                var world = AttributeToWorld(shot.TakenAt, windows);
                shot.WorldFolder = world?.Folder;
                shot.WorldName = world?.Name;
                result.Add(shot);
            }
            catch { /* 单个文件损坏不影响整体 */ }
        }
        return result.OrderByDescending(s => s.TakenAt).ToList();
    }

    /// <summary>扫描所有实例，同一文件只在首次出现的实例里计入（非隔离实例共用一个 screenshots 目录）。</summary>
    public List<Shot> ScanAll(IEnumerable<McInstance> instances)
    {
        var all = new List<Shot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var instance in instances)
        {
            foreach (var shot in ScanInstance(instance))
            {
                if (seen.Add(Path.GetFullPath(shot.Path))) all.Add(shot);
            }
        }
        return all.OrderByDescending(s => s.TakenAt).ToList();
    }

    private static IEnumerable<string> EnumerateShots(string dir)
    {
        IEnumerable<string> files = Array.Empty<string>();
        try { files = Directory.EnumerateFiles(dir, "*.png", SearchOption.TopDirectoryOnly); } catch { }
        foreach (var f in files) yield return f;
        // 一些整合包 / 模组会把截图放到子目录（例如 screenshots/2024.05/），一并收录
        IEnumerable<string> subs = Array.Empty<string>();
        try { subs = Directory.EnumerateDirectories(dir); } catch { }
        foreach (var sub in subs)
        {
            IEnumerable<string> inner = Array.Empty<string>();
            try { inner = Directory.EnumerateFiles(sub, "*.png", SearchOption.TopDirectoryOnly); } catch { }
            foreach (var f in inner) yield return f;
        }
    }

    /// <summary>把截图时间归到某个世界：落在活跃区间内取最近活跃的，否则就近（48 小时内）。</summary>
    private static WorldWindow? AttributeToWorld(DateTime time, List<WorldWindow> windows)
    {
        WorldWindow? best = null;
        foreach (var w in windows)
        {
            if (time >= w.First.AddHours(-2) && time <= w.Last.AddHours(8))
                if (best is null || w.Last > best.Last) best = w;
        }
        if (best is not null) return best;
        foreach (var w in windows)
        {
            var gap = time > w.Last ? time - w.Last : w.First - time;
            if (gap <= TimeSpan.FromHours(48) && (best is null || w.Last > best.Last)) best = w;
        }
        return best;
    }

    /// <summary>计算每个世界的活跃时间窗（依据存档文件的修改时间与 level.dat 的 LastPlayed）。</summary>
    public List<WorldWindow> LoadWorldWindows(McInstance instance)
    {
        var windows = new List<WorldWindow>();
        var savesDirs = new List<string>();
        var isolatedSaves = Path.Combine(instance.Dir, "saves");
        if (Directory.Exists(isolatedSaves)) savesDirs.Add(isolatedSaves);
        var globalSaves = Path.Combine(instance.GameDir, "saves");
        if (Directory.Exists(globalSaves) && !SamePath(globalSaves, isolatedSaves)) savesDirs.Add(globalSaves);

        foreach (var saves in savesDirs)
        {
            string[] worldDirs;
            try { worldDirs = Directory.GetDirectories(saves); } catch { continue; }
            foreach (var world in worldDirs)
            {
                try
                {
                    var (first, last) = ActivityRange(world);
                    var name = Path.GetFileName(world);
                    var levelDat = Path.Combine(world, "level.dat");
                    if (File.Exists(levelDat))
                    {
                        try
                        {
                            var data = NbtIO.ReadFile(levelDat);
                            var root = data["Data"] as NbtCompound ?? data;
                            if (root.TryGetString("LevelName", out var levelName) && !string.IsNullOrWhiteSpace(levelName))
                                name = levelName;
                            if (root.TryGetLong("LastPlayed", out var lp))
                            {
                                var lpLocal = DateTimeOffset.FromUnixTimeMilliseconds(lp).LocalDateTime;
                                if (lpLocal > last) last = lpLocal;
                            }
                        }
                        catch { }
                    }
                    if (first == DateTime.MinValue) continue;
                    windows.Add(new WorldWindow { Folder = Path.GetFileName(world), Name = name, First = first, Last = last });
                }
                catch { }
            }
        }
        return windows;
    }

    /// <summary>WorldService.Scan 需要 Name/GameDir 才能定位 saves；这里只读单个世界目录，直接给个轻量入口。</summary>
    private (DateTime First, DateTime Last) ActivityRange(string worldDir)
    {
        var times = new List<DateTime>();
        CollectTimes(worldDir, times, 0);
        if (times.Count == 0) return (DateTime.MinValue, DateTime.MinValue);
        times.Sort();
        return (times[0], times[^1]);
    }

    private static void CollectTimes(string dir, List<DateTime> times, int depth)
    {
        if (depth > 2 || times.Count > 400) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { times.Add(File.GetLastWriteTime(f)); } catch { }
                if (times.Count > 400) return;
            }
            if (depth == 0)
                foreach (var d in Directory.EnumerateDirectories(dir))
                    CollectTimes(d, times, depth + 1);
        }
        catch { }
    }

    private static bool SamePath(string a, string b)
    {
        try { return Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
