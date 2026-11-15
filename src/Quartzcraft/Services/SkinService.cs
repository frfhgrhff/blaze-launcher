using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services.Skin;

namespace Quartzcraft.Services;

/// <summary>一个可选皮肤。</summary>
public sealed record SkinEntry(string Path, string Name, string Source, bool Builtin)
{
    public string Label => Source switch
    {
        "builtin" => Name,
        "imported" => Name,
        _ => $"{Name}（{Source}）",
    };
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
    private const string DefaultSkinAsset = "avares://BlazeLauncher/Assets/skins/steve.png";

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
                _entries.Add(new SkinEntry(f, Path.GetFileNameWithoutExtension(f), "imported", false));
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
}
