using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 一套「新世界预设」：游戏模式、难度、种子、作弊、视频设置、快捷键。
///
/// 应用时机：Minecraft 没有给启动器暴露「创建世界」的钩子，所以这里采用
/// "启动前比对 + 只对新出现的存档应用一次" 的策略：
///   1. 每次启动某实例前扫描 saves/；
///   2. 之前没见过的存档目录（或换了预设名）视为「新世界」；
///   3. 把预设写进它的 level.dat，并把视频/按键写进实例的 options.txt；
///   4. 在实例目录记一份 marker，同一个世界不会被反复改。
/// 这样用户装好预设后进游戏建的世界，下次启动前会拿到这些设置；已存在的世界不受影响。
/// </summary>
public sealed class GamePreset
{
    public string Name { get; set; } = "自定义";
    /// <summary>survival / creative / adventure / spectator</summary>
    public string GameMode { get; set; } = "survival";
    /// <summary>peaceful / easy / normal / hard</summary>
    public string Difficulty { get; set; } = "normal";
    public string Seed { get; set; } = "";
    public bool Cheats { get; set; }

    public int RenderDistance { get; set; } = 12;
    public int GuiScale { get; set; } // 0 = 自动
    public double Fov { get; set; } = 70;
    /// <summary>0 流畅 / 1 高品质 / 2 极佳</summary>
    public int Graphics { get; set; } = 1;
    /// <summary>0 全部 / 1 减少 / 2 最少</summary>
    public int Particles { get; set; }

    /// <summary>options.txt 里的 key_* 键名 → GLFW 键名（如 key.keyboard.w）。</summary>
    public Dictionary<string, string> KeyBinds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public GamePreset Clone() => new()
    {
        Name = Name,
        GameMode = GameMode,
        Difficulty = Difficulty,
        Seed = Seed,
        Cheats = Cheats,
        RenderDistance = RenderDistance,
        GuiScale = GuiScale,
        Fov = Fov,
        Graphics = Graphics,
        Particles = Particles,
        KeyBinds = new Dictionary<string, string>(KeyBinds, StringComparer.OrdinalIgnoreCase),
    };
}

public static class WorldPresets
{
    private sealed class Store
    {
        public string Active { get; set; } = "生存";
        public List<GamePreset> Presets { get; set; } = new();
    }

    private static readonly object Gate = new();
    private static Store? _store;

    public static string FilePath => Path.Combine(Paths.DataDir, "world-presets.json");

    public static IReadOnlyList<GamePreset> BuiltIns { get; } = new List<GamePreset>
    {
        new()
        {
            Name = "生存", GameMode = "survival", Difficulty = "normal", Cheats = false,
            RenderDistance = 12, GuiScale = 0, Fov = 70, Graphics = 1, Particles = 0,
            KeyBinds = DefaultKeys(),
        },
        new()
        {
            Name = "创造", GameMode = "creative", Difficulty = "peaceful", Cheats = true,
            RenderDistance = 16, GuiScale = 0, Fov = 80, Graphics = 1, Particles = 0,
            KeyBinds = DefaultKeys(),
        },
        new()
        {
            Name = "极限", GameMode = "survival", Difficulty = "hard", Cheats = false,
            RenderDistance = 10, GuiScale = 0, Fov = 70, Graphics = 1, Particles = 1,
            KeyBinds = DefaultKeys(),
        },
        new()
        {
            Name = "服务器友好", GameMode = "survival", Difficulty = "normal", Cheats = false,
            RenderDistance = 8, GuiScale = 2, Fov = 70, Graphics = 0, Particles = 1,
            KeyBinds = DefaultKeys(),
        },
    };

    private static Dictionary<string, string> DefaultKeys() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["key_key.forward"] = "key.keyboard.w",
        ["key_key.back"] = "key.keyboard.s",
        ["key_key.left"] = "key.keyboard.a",
        ["key_key.right"] = "key.keyboard.d",
        ["key_key.jump"] = "key.keyboard.space",
        ["key_key.sneak"] = "key.keyboard.left.shift",
        ["key_key.sprint"] = "key.keyboard.left.control",
        ["key_key.inventory"] = "key.keyboard.e",
        ["key_key.drop"] = "key.keyboard.q",
        ["key_key.chat"] = "key.keyboard.t",
        ["key_key.playerlist"] = "key.keyboard.tab",
        ["key_key.pickItem"] = "key.mouse.middle",
    };

    public static List<GamePreset> Presets
    {
        get
        {
            EnsureLoaded();
            return _store!.Presets;
        }
    }

    public static GamePreset Active
    {
        get
        {
            EnsureLoaded();
            return _store!.Presets.FirstOrDefault(p => p.Name == _store.Active)
                   ?? _store.Presets.FirstOrDefault()
                   ?? BuiltIns[0].Clone();
        }
    }

    public static string ActiveName
    {
        get { EnsureLoaded(); return _store!.Active; }
    }

    public static void SetActive(string name)
    {
        EnsureLoaded();
        if (_store!.Presets.All(p => p.Name != name)) return;
        _store.Active = name;
        Save();
    }

    public static void Upsert(GamePreset preset)
    {
        EnsureLoaded();
        var index = _store!.Presets.FindIndex(p => p.Name == preset.Name);
        if (index >= 0) _store.Presets[index] = preset;
        else _store.Presets.Add(preset);
        Save();
    }

    public static void Delete(string name)
    {
        EnsureLoaded();
        if (_store!.Presets.Count <= 1) return;
        _store.Presets.RemoveAll(p => p.Name == name);
        if (_store.Active == name) _store.Active = _store.Presets[0].Name;
        Save();
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_store is not null) return;
            try
            {
                _store = JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath));
            }
            catch { _store = null; }

            if (_store is null || _store.Presets.Count == 0)
            {
                _store = new Store
                {
                    Active = "生存",
                    Presets = BuiltIns.Select(p => p.Clone()).ToList(),
                };
            }
            // 内置预设如果被删光，补回来；但保留用户改过的同名项。
            foreach (var builtin in BuiltIns)
                if (_store.Presets.All(p => p.Name != builtin.Name))
                    _store.Presets.Add(builtin.Clone());
        }
    }

    public static void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Paths.DataDir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex) { Log.Warn("Preset", "保存世界预设失败：" + ex.Message); }
        }
    }

    /// <summary>
    /// 给「启动前第一次见到」的世界应用当前预设。返回实际应用的世界数量。
    /// 失败只记日志，绝不阻断启动。
    /// </summary>
    public static int ApplyPending(AppServices app, McInstance instance)
    {
        try
        {
            var preset = Active;
            var markerPath = Path.Combine(instance.Dir, ".breeze-presets.json");
            var applied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(markerPath))
            {
                try
                {
                    applied = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(markerPath))
                              ?? applied;
                }
                catch { applied.Clear(); }
            }

            var worlds = app.Worlds.Scan(instance).Where(w => w.HasLevelDat).ToList();
            var changed = 0;
            foreach (var world in worlds)
            {
                var key = world.Folder;
                if (string.IsNullOrWhiteSpace(key)) key = Path.GetFileName(world.Path);
                if (applied.TryGetValue(key, out var seen) && seen == preset.Name) continue;

                var levelDat = Path.Combine(world.Path, "level.dat");
                if (!File.Exists(levelDat)) continue;
                try
                {
                    var req = new WorldEditRequest
                    {
                        GameType = GameModeToId(preset.GameMode),
                        Difficulty = DifficultyToId(preset.Difficulty),
                        AllowCommands = preset.Cheats,
                        Rules = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["keepInventory"] = preset.Cheats ? "true" : "false",
                        },
                    };
                    if (TryParseSeed(preset.Seed, out var seed)) req.Seed = seed;
                    WorldSettingsStore.Apply(levelDat, req);

                    ApplyOptions(instance, preset);
                    applied[key] = preset.Name;
                    changed++;
                    Log.Info("Preset", $"已对世界「{world.Name}」应用预设 {preset.Name}");
                }
                catch (Exception ex)
                {
                    Log.Warn("Preset", $"世界「{world.Name}」应用预设失败：{ex.Message}");
                }
            }

            if (changed > 0)
            {
                try { File.WriteAllText(markerPath, JsonSerializer.Serialize(applied)); } catch { }
            }
            return changed;
        }
        catch (Exception ex)
        {
            Log.Warn("Preset", "扫描/应用预设失败：" + ex.Message);
            return 0;
        }
    }

    private static void ApplyOptions(McInstance instance, GamePreset preset)
    {
        var dir = instance.ContentRoot;
        var path = Path.Combine(dir, "options.txt");
        var doc = GameOptionsDocument.Load(path);
        doc.Set("renderDistance", preset.RenderDistance.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (preset.GuiScale > 0) doc.Set("guiScale", preset.GuiScale.ToString(System.Globalization.CultureInfo.InvariantCulture));
        doc.Set("fov", preset.Fov.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        doc.Set("graphicsMode", preset.Graphics.ToString(System.Globalization.CultureInfo.InvariantCulture));
        doc.Set("particles", preset.Particles.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (key, value) in preset.KeyBinds)
            if (key.StartsWith("key_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                doc.Set(key, value);
        doc.Save();
    }

    private static int GameModeToId(string mode) => mode?.ToLowerInvariant() switch
    {
        "creative" => 1,
        "adventure" => 2,
        "spectator" => 3,
        _ => 0,
    };

    private static int DifficultyToId(string difficulty) => difficulty?.ToLowerInvariant() switch
    {
        "peaceful" => 0,
        "easy" => 1,
        "hard" => 3,
        _ => 2,
    };

    /// <summary>种子允许数字或文本；文本按 Java String.hashCode 转 long（与原版行为一致）。</summary>
    private static bool TryParseSeed(string? raw, out long seed)
    {
        seed = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (long.TryParse(raw.Trim(), out seed)) return true;

        var hash = 0;
        foreach (var c in raw.Trim())
            hash = unchecked(31 * hash + c);
        seed = hash;
        return true;
    }
}