using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

/// <summary>购物车里的一项资源。只存"重新下单"需要的字段，不缓存大对象。</summary>
public sealed class CartItem
{
    public string Source { get; set; } = "modrinth";   // modrinth / curseforge
    public string Id { get; set; } = "";               // modrinth project_id / curseforge modId
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? IconUrl { get; set; }
    public string Kind { get; set; } = "mod";
    public long Downloads { get; set; }

    [JsonIgnore] public string Key => Source + ":" + Id;
}

/// <summary>购物车：攒一堆资源，最后一次性下到当前实例。</summary>
public sealed class CartStore
{
    public List<CartItem> Items { get; set; } = new();

    [JsonIgnore] public int Count => Items.Count;
    [JsonIgnore] public bool IsEmpty => Items.Count == 0;

    public event Action? Changed;

    public static CartStore Load() => Json.Load<CartStore>(Paths.CartFile) ?? new CartStore();

    public void Save() => Json.Save(Paths.CartFile, this);

    public bool Contains(CartItem item) => Items.Any(i => i.Key == item.Key);

    /// <summary>已存在则移除（一键切换），返回加入后是否在车里。</summary>
    public bool Toggle(CartItem item)
    {
        var existing = Items.FirstOrDefault(i => i.Key == item.Key);
        var added = existing is null;
        if (existing is not null) Items.Remove(existing);
        else Items.Add(item);
        Save();
        Changed?.Invoke();
        return added;
    }

    public void Remove(CartItem item)
    {
        Items.RemoveAll(i => i.Key == item.Key);
        Save();
        Changed?.Invoke();
    }

    public void Clear()
    {
        Items.Clear();
        Save();
        Changed?.Invoke();
    }
}
