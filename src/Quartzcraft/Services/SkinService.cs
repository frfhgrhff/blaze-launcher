using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services.Skin;

namespace Quartzcraft.Services;

/// <summary>
/// 一个可选皮肤。Uuid / Origin 只对「按正版玩家名获取」的条目有值，
/// 用来在界面上显示 UUID 和「正版 / 离线」的来源，老条目保持默认 null 不受影响。
/// </summary>
public sealed record SkinEntry(
    string Path, string Name, string Source, bool Builtin,
    string? Uuid = null, string? Origin = null)
{
    public string Label => Source switch
    {
        "builtin" => Name,
        "imported" => Name,
        _ => $"{Name}（{Source}）",
    };

    /// <summary>是否来自 Mojang 官方接口（有 UUID 即视为正版条目）。</summary>
    public bool IsOfficial => !string.IsNullOrWhiteSpace(Uuid);

    /// <summary>来源文案：正版条目直接用 Origin，本地条目统一标成「离线」。</summary>
    public string OriginText => Origin ?? (Source switch
    {
        "builtin" => "内置皮肤（离线）",
        "imported" => "本地导入（离线）",
        "本地皮肤" => "CustomSkinLoader（离线）",
        _ => Source,
    });
}

/// <summary>
/// 皮肤管理：内置史蒂夫、用户导入、以及游戏里 CustomSkinLoader 的本地皮肤。
///
/// CustomSkinLoader 的本地皮肤放在
/// <c>versions/&lt;实例&gt;/CustomSkinLoader/LocalSkin/Skins/*.png</c>，
/// 不少整合包还会多套一层目录，所以扫描时按目录名模糊找，而不是把版本名写死。
/// </summary>
public sealed class SkinService
{
    private const string DefaultSkinAsset = "avares://BreezeLauncher/Assets/skins/steve.png";

    private readonly List<SkinEntry> _entries = new();
    private readonly Dictionary<string, SkinImage> _cache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<SkinEntry> Entries => _entries;
    public SkinEntry? Active { get; private set; }
    public SkinImage? ActiveSkin { get; private set; }
    public Bitmap? Avatar { get; private set; }
    public Bitmap? AvatarSmall { get; private set; }

    public event Action? Changed;

    public void Initialize(string? gameDir)
    {
        _entries.Clear();
        _entries.Add(new SkinEntry("", "史蒂夫", "builtin", true));

        // 用户导入过的
        try
        {
            foreach (var f in Directory.EnumerateFiles(Paths.SkinsDir, "*.png"))
            {
                var stem = Path.GetFileNameWithoutExtension(f);
                // 「按正版玩家名获取」落盘的缓存带 mojang- 前缀：重新扫描（例如切换游戏目录）时
                // 还原成玩家名显示，而不是列表里冒出一个 mojang-Notch。
                if (stem.StartsWith("mojang-", StringComparison.OrdinalIgnoreCase))
                    _entries.Add(new SkinEntry(f, stem["mojang-".Length..], "正版皮肤", false, null, "正版（Mojang 官方，本地缓存）"));
                else
                    _entries.Add(new SkinEntry(f, stem, "imported", false));
            }
        }
        catch { }

        // 游戏里 CustomSkinLoader 的本地皮肤
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            foreach (var f in DiscoverLocal(gameDir))
            {
                if (_entries.Any(e => string.Equals(e.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
                _entries.Add(new SkinEntry(f, Path.GetFileNameWithoutExtension(f), "本地皮肤", false));
            }
        }

        // 优先用上次选的
        var wanted = AppSettings?.ActiveSkinPath;
        var pick = _entries.FirstOrDefault(e => !string.IsNullOrEmpty(wanted) &&
                                                string.Equals(e.Path, wanted, StringComparison.OrdinalIgnoreCase));
        SetActive(pick ?? _entries[0], persist: false);
    }

    /// <summary>由 AppServices 注入，避免服务之间互相 new。</summary>
    public Settings? AppSettings { get; set; }

    /// <summary>
    /// 这张皮肤的手臂模型：classic（粗臂 4px）/ slim（细臂 Alex 3px）。
    /// 用户在皮肤页给这张皮肤选过就用选过的；否则用 fallback（正版获取的按 Mojang variant，其余 classic）。
    /// </summary>
    public string ModelOf(SkinEntry entry, string? fallback = "classic")
    {
        var key = entry.Builtin ? "" : entry.Path;
        try
        {
            if (AppSettings?.SkinModels is { } map && map.TryGetValue(key, out var picked) &&
                (picked == "slim" || picked == "classic"))
                return picked;
        }
        catch { }
        return fallback == "slim" ? "slim" : "classic";
    }

    /// <summary>扫描所有游戏目录里 CustomSkinLoader 的本地皮肤。</summary>
    public static IEnumerable<string> DiscoverLocal(string gameDir)
    {
        var versions = Path.Combine(gameDir, "versions");
        if (!Directory.Exists(versions)) yield break;

        foreach (var ver in SafeDirs(versions))
        {
            // CustomSkinLoader 的目录大小写在不同版本里不一样，直接按名字比对
            foreach (var csl in SafeDirs(ver).Where(d =>
                         Path.GetFileName(d).Equals("CustomSkinLoader", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var local in SafeDirs(csl).Where(d =>
                             Path.GetFileName(d).Equals("LocalSkin", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var skins in SafeDirs(local).Where(d =>
                                 Path.GetFileName(d).Equals("Skins", StringComparison.OrdinalIgnoreCase)))
                    {
                        foreach (var f in SafeFiles(skins, "*.png"))
                            yield return f;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories); }
        catch { return Array.Empty<string>(); }
    }

    public SkinImage? Load(SkinEntry entry)
    {
        var key = entry.Builtin ? "builtin:steve" : entry.Path;
        if (_cache.TryGetValue(key, out var cached)) return cached;

        SkinImage? img = null;
        if (entry.Builtin)
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri(DefaultSkinAsset));
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                img = SkinImage.Load(ms.ToArray());
            }
            catch { }
        }
        else if (File.Exists(entry.Path))
        {
            img = SkinImage.LoadFile(entry.Path);
        }

        if (img is not null) _cache[key] = img;
        return img;
    }

    public void SetActive(SkinEntry entry, bool persist = true)
    {
        Active = entry;
        ActiveSkin = Load(entry);
        Avatar = ActiveSkin is null ? null : SkinAvatar.Avatar(ActiveSkin, 96);
        AvatarSmall = ActiveSkin is null ? null : SkinAvatar.Avatar(ActiveSkin, 32);

        if (persist && AppSettings is not null)
        {
            AppSettings.ActiveSkinPath = entry.Builtin ? "" : entry.Path;
            AppSettings.Save();
        }
        Changed?.Invoke();
    }

    /// <summary>导入一个皮肤文件，返回新条目；不是合法皮肤返回 null。</summary>
    public SkinEntry? Import(string file)
    {
        var img = SkinImage.LoadFile(file);
        if (img is null || !SkinImage.LooksLikeSkin(img)) return null;

        Paths.EnsureDir(Paths.SkinsDir);
        var name = Path.GetFileNameWithoutExtension(file);
        var dest = Path.Combine(Paths.SkinsDir, Path.GetFileName(file));
        var n = 1;
        while (File.Exists(dest) && !string.Equals(Path.GetFullPath(dest), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
            dest = Path.Combine(Paths.SkinsDir, $"{name} ({n++}).png");

        if (!string.Equals(Path.GetFullPath(dest), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
            File.Copy(file, dest, true);

        var entry = new SkinEntry(dest, Path.GetFileNameWithoutExtension(dest), "imported", false);
        _entries.RemoveAll(e => string.Equals(e.Path, dest, StringComparison.OrdinalIgnoreCase));
        _entries.Add(entry);
        return entry;
    }

    /// <summary>把当前皮肤换回默认。</summary>
    public void ResetToDefault()
    {
        if (_entries.Count > 0) SetActive(_entries[0]);
    }

    /// <summary>
    /// 把从 Mojang 下载到的皮肤落进本地皮肤目录，存储约定与 <see cref="Import"/> 完全一致：
    /// 文件放 <c>Paths.SkinsDir</c>、条目追加进 Entries、当前选择仍由 SetActive 记进设置。
    ///
    /// 同一个玩家重复拉取时覆盖同名缓存文件，而不是生成「名字 (1).png」这种副本：
    /// 玩家换了皮肤，列表里应该更新那一张，而不是越攒越多。
    /// </summary>
    public SkinEntry? ImportDownloaded(MojangSkinProfile profile)
    {
        var img = SkinImage.Load(profile.Png);
        if (img is null || !SkinImage.LooksLikeSkin(img)) return null;

        Paths.EnsureDir(Paths.SkinsDir);
        var dest = Path.Combine(Paths.SkinsDir, "mojang-" + SafeStem(profile.Name) + ".png");
        try
        {
            File.WriteAllBytes(dest, profile.Png);
        }
        catch (Exception ex)
        {
            Log.Warn("Skin", $"写入正版皮肤缓存失败：{ex.Message}");
            return null;
        }

        // 覆盖了磁盘文件，像素缓存也要一起换掉，否则预览还是旧皮肤
        _cache[dest] = img;
        var entry = new SkinEntry(dest, profile.Name, "正版皮肤", false, profile.Uuid, "正版（Mojang 官方）");
        _entries.RemoveAll(e => string.Equals(e.Path, dest, StringComparison.OrdinalIgnoreCase));
        _entries.Add(entry);
        Log.Info("Skin", $"正版皮肤已缓存：{profile.Name} {profile.Uuid} → {dest}");
        return entry;
    }

    private static string SafeStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var stem = sb.ToString().Trim();
        return stem.Length == 0 ? "player" : stem;
    }
}
