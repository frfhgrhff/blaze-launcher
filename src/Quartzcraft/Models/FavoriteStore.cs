using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

/// <summary>收藏的资源（模组 / 整合包 / 资源包 / 光影 / 地图），与购物车分开保存。</summary>
public sealed class FavoriteStore
{
    public List<CartItem> Items { get; set; } = new();

    [JsonIgnore] public int Count => Items.Count;

    public static FavoriteStore Load() => Json.Load<FavoriteStore>(Paths.FavoritesFile) ?? new FavoriteStore();

    public void Save() => Json.Save(Paths.FavoritesFile, this);

    public bool Contains(CartItem item) => Items.Any(i => i.Key == item.Key);

    public bool Toggle(CartItem item)
    {
        var existing = Items.FirstOrDefault(i => i.Key == item.Key);
        var added = existing is null;
        if (existing is not null) Items.Remove(existing);
        else Items.Add(item);
        Save();
        return added;
    }

    public void Remove(CartItem item)
    {
        Items.RemoveAll(i => i.Key == item.Key);
        Save();
    }
}
