using System;
using System.Collections.Generic;
using System.Linq;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>「最近游玩 / 固定到首页」（对应 G06 的语义：实例、世界、服务器统一记录）。</summary>
public sealed class RecentService
{
    private readonly AppServices _app;
    private RecentStore _store;
    public event Action? Changed;

    public RecentService(AppServices app)
    {
        _app = app;
        _store = RecentStore.Load();
    }

    public IReadOnlyList<RecentEntry> All => _store.Entries;
    public IEnumerable<RecentEntry> Pinned => _store.Entries.Where(e => e.Pinned).OrderByDescending(e => e.LastPlayed);
    public IEnumerable<RecentEntry> Recent => _store.Entries.Where(e => !e.Pinned).OrderByDescending(e => e.LastPlayed).Take(12);

    public void Record(RecentEntry entry)
    {
        var existing = _store.Entries.FirstOrDefault(e => e.Key == entry.Key);
        if (existing is null)
        {
            entry.LastPlayed = DateTime.Now;
            entry.PlayCount = 1;
            _store.Entries.Add(entry);
        }
        else
        {
            existing.LastPlayed = DateTime.Now;
            existing.PlayCount++;
            existing.Title = entry.Title;
            existing.Subtitle = entry.Subtitle;
            existing.Extra = entry.Extra;
        }

        // 最多保留 60 条，固定项不限
        var overflow = _store.Entries.Where(e => !e.Pinned).OrderByDescending(e => e.LastPlayed).Skip(40).ToList();
        foreach (var e in overflow) _store.Entries.Remove(e);

        _store.Save();
        Changed?.Invoke();
    }

    public void RecordInstance(McInstance instance)
    {
        Record(new RecentEntry
        {
            Kind = "instance",
            GameDir = instance.GameDir,
            Instance = instance.Name,
            Target = "",
            Title = instance.DisplayName ?? instance.Name,
            Subtitle = instance.Name,
            Extra = instance.LoaderText,
        });
    }

    public void RecordWorld(McInstance instance, string folder, string worldName, string? version)
    {
        Record(new RecentEntry
        {
            Kind = "world",
            GameDir = instance.GameDir,
            Instance = instance.Name,
            Target = folder,
            Title = worldName,
            Subtitle = instance.Name,
            Extra = version,
        });
    }

    public void RecordServer(McInstance instance, string address, string title)
    {
        Record(new RecentEntry
        {
            Kind = "server",
            GameDir = instance.GameDir,
            Instance = instance.Name,
            Target = address,
            Title = title,
            Subtitle = instance.Name,
        });
    }

    public void TogglePin(RecentEntry entry)
    {
        var target = _store.Entries.FirstOrDefault(e => e.Key == entry.Key) ?? entry;
        target.Pinned = !target.Pinned;
        if (!_store.Entries.Contains(target)) _store.Entries.Add(target);
        _store.Save();
        Changed?.Invoke();
    }

    public bool IsPinned(string key) => _store.Entries.Any(e => e.Key == key && e.Pinned);
}
