using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>游戏规则的值类型：开关（true/false）或整数。</summary>
public enum GameRuleKind { Bool, Int }

/// <summary>
/// 一条游戏规则的界面元数据。默认值按原版填写，level.dat 里缺这一项时界面就显示默认值，
/// 保存时再显式写进去——这样规则列表不会出现“看着关着、其实游戏用默认开着”的错觉。
/// </summary>
public sealed record GameRuleDef(
    string Id,
    string Label,
    GameRuleKind Kind,
    bool DefaultBool = false,
    int DefaultInt = 0,
    int Min = 0,
    int Max = 1_000_000,
    string Hint = "");

/// <summary>
/// 世界设置里展示的游戏规则清单。前 7 条是需求里点名必须支持的，
/// 其余是玩家最常改的规则；顺序按“常用 → 少见”排列。
/// </summary>
public static class GameRulesCatalog
{
    public static readonly IReadOnlyList<GameRuleDef> All = new GameRuleDef[]
    {
        new("keepInventory", "死亡保留物品", GameRuleKind.Bool, Hint: "死亡后不掉落背包与经验。"),
        new("doDaylightCycle", "昼夜交替", GameRuleKind.Bool, DefaultBool: true, Hint: "关闭后太阳不再移动，时间冻结。"),
        new("doWeatherCycle", "天气变化", GameRuleKind.Bool, DefaultBool: true, Hint: "关闭后不再自动下雨 / 下雪。"),
        new("doMobSpawning", "生物自然生成", GameRuleKind.Bool, DefaultBool: true, Hint: "关闭后不再自然刷怪（刷怪笼仍然工作）。"),
        new("mobGriefing", "生物破坏方块", GameRuleKind.Bool, DefaultBool: true, Hint: "苦力怕炸方块、末影人搬方块、羊吃草等。"),
        new("doFireTick", "火焰蔓延", GameRuleKind.Bool, DefaultBool: true, Hint: "关闭后火不会烧到其它方块，也不会自然熄灭。"),
        new("randomTickSpeed", "随机刻速度", GameRuleKind.Int, DefaultInt: 3, Min: 0, Max: 4096, Hint: "3 为原版速度；0 停止作物生长，调高会明显增加 CPU 占用。"),

        new("doMobLoot", "生物掉落物", GameRuleKind.Bool, DefaultBool: true, Hint: "生物死亡时是否掉落物品与经验。"),
        new("doTileDrops", "方块掉落物", GameRuleKind.Bool, DefaultBool: true, Hint: "破坏方块时是否掉落物品。"),
        new("doEntityDrops", "实体掉落物", GameRuleKind.Bool, DefaultBool: true, Hint: "非生物实体（矿车、船等）是否掉落。"),
        new("naturalRegeneration", "自然回血", GameRuleKind.Bool, DefaultBool: true, Hint: "饥饿值足够时是否自动恢复生命。"),
        new("doImmediateRespawn", "立即重生", GameRuleKind.Bool, Hint: "死亡后跳过死亡界面，直接重生。"),
        new("doInsomnia", "幻翼生成", GameRuleKind.Bool, DefaultBool: true, Hint: "连续多日不睡觉是否生成幻翼。"),
        new("doPatrolSpawning", "灾厄巡逻队", GameRuleKind.Bool, DefaultBool: true, Hint: "是否生成灾厄巡逻队。"),
        new("doTraderSpawning", "流浪商人", GameRuleKind.Bool, DefaultBool: true, Hint: "是否生成流浪商人。"),
        new("doWardenSpawning", "监守者生成", GameRuleKind.Bool, DefaultBool: true, Hint: "远古城市是否生成监守者。"),
        new("announceAdvancements", "进度公告", GameRuleKind.Bool, DefaultBool: true, Hint: "获得进度时是否在聊天栏公告。"),
        new("commandBlockOutput", "命令方块输出", GameRuleKind.Bool, DefaultBool: true, Hint: "命令方块执行结果是否写进聊天栏。"),
        new("sendCommandFeedback", "指令反馈", GameRuleKind.Bool, DefaultBool: true, Hint: "玩家执行指令时是否收到反馈。"),
        new("logAdminCommands", "记录管理员指令", GameRuleKind.Bool, DefaultBool: true, Hint: "是否把管理员指令写入服务器日志。"),
        new("showDeathMessages", "死亡消息", GameRuleKind.Bool, DefaultBool: true, Hint: "死亡时是否在聊天栏显示消息。"),
        new("doVinesSpread", "藤蔓蔓延", GameRuleKind.Bool, DefaultBool: true, Hint: "藤蔓是否会向相邻方块生长。"),
        new("spectatorsGenerateChunks", "旁观者加载区块", GameRuleKind.Bool, DefaultBool: true, Hint: "旁观模式玩家是否触发区块加载。"),
        new("disableElytraMovementCheck", "关闭鞘翅移动检测", GameRuleKind.Bool, Hint: "关闭鞘翅飞行速度校验（主要用于高延迟服务器）。"),
        new("playersSleepingPercentage", "睡觉所需比例", GameRuleKind.Int, DefaultInt: 100, Min: 0, Max: 100, Hint: "跳过夜晚所需的入睡玩家百分比，0 表示一人即可。"),
        new("spawnRadius", "出生点半径", GameRuleKind.Int, DefaultInt: 10, Min: 0, Max: 128, Hint: "新玩家在出生点附近随机出生的半径。"),
        new("maxEntityCramming", "实体挤压上限", GameRuleKind.Int, DefaultInt: 24, Min: 0, Max: 1000, Hint: "同一格内实体超过该数量会受伤，0 关闭。"),
        new("snowAccumulationHeight", "积雪高度", GameRuleKind.Int, DefaultInt: 1, Min: 0, Max: 8, Hint: "雪最多堆积到几层。"),
    };

    public static GameRuleDef? Find(string id) => All.FirstOrDefault(d => d.Id == id);
}

/// <summary>
/// 一次 level.dat 读取的界面快照。只放世界设置页需要的字段，
/// 但规则格式（GameRules / game_rules）也一并带出来，界面可以显示“写的是哪种容器”。
/// </summary>
public sealed class WorldSettingsSnapshot
{
    public string LevelName { get; set; } = "";
    public int GameType { get; set; }
    public int Difficulty { get; set; } = 2;
    public bool AllowCommands { get; set; }
    public bool DifficultyLocked { get; set; }
    public bool Hardcore { get; set; }
    public bool HasPlayerData { get; set; }
    public long Seed { get; set; }
    public bool HasSeed { get; set; }
    public int DataVersion { get; set; }
    public string RuleFormatName { get; set; } = "GameRules（字符串）";
    public string RuleContainer { get; set; } = "GameRules";
    public bool RuleContainerPresent { get; set; }

    /// <summary>规则 id → 归一化文本（true/false 或整数）。缺失的规则取原版默认值。</summary>
    public Dictionary<string, string> Rules { get; } = new(StringComparer.Ordinal);

    public static WorldSettingsSnapshot Read(LevelDatDocument doc)
    {
        var data = doc.Data;
        var snap = new WorldSettingsSnapshot
        {
            DataVersion = doc.DataVersion,
        };

        if (data.TryGetString("LevelName", out var name)) snap.LevelName = name;
        if (data.TryGetInt("GameType", out var gameType)) snap.GameType = gameType;
        if (data.TryGetByte("Difficulty", out var difficulty))
            snap.Difficulty = Math.Clamp((int)difficulty, 0, 3);
        snap.AllowCommands = data.TryGetByte("allowCommands", out var allow) && allow != 0;
        snap.DifficultyLocked = data.TryGetByte("DifficultyLocked", out var locked) && locked != 0;
        snap.Hardcore = data.TryGetByte("hardcore", out var hardcore) && hardcore != 0;
        snap.HasPlayerData = data["Player"] is NbtCompound;

        if (LevelDatEditor.TryReadSeed(data, out var seed, out _))
        {
            snap.Seed = seed;
            snap.HasSeed = true;
        }

        var store = GameRuleStore.Open(data);
        snap.RuleFormatName = store.FormatName;
        snap.RuleContainer = store.ContainerName;
        snap.RuleContainerPresent = store.IsPresent;

        foreach (var def in GameRulesCatalog.All)
        {
            var tag = store.Get(def.Id);
            snap.Rules[def.Id] = tag is null
                ? DefaultText(def)
                : NormalizeRuleValue(def, tag);
        }

        return snap;
    }

    public static string DefaultText(GameRuleDef def) =>
        def.Kind == GameRuleKind.Bool
            ? (def.DefaultBool ? "true" : "false")
            : def.DefaultInt.ToString(CultureInfo.InvariantCulture);

    public static string NormalizeRuleValue(GameRuleDef def, NbtTag tag) =>
        def.Kind == GameRuleKind.Bool
            ? (GameRuleStore.TagToBool(tag) ? "true" : "false")
            : GameRuleStore.TagToInt(tag).ToString(CultureInfo.InvariantCulture);

    public static string NormalizeRuleText(GameRuleDef def, string raw)
    {
        if (def.Kind == GameRuleKind.Bool)
            return ParseBool(raw) ? "true" : "false";
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, def.Min, def.Max).ToString(CultureInfo.InvariantCulture)
            : def.DefaultInt.ToString(CultureInfo.InvariantCulture);
    }

    public static bool ParseBool(string? raw) =>
        raw is not null &&
        (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1");
}

/// <summary>一次保存要写入的字段。null 表示“这一项不修改”。</summary>
public sealed class WorldEditRequest
{
    public string? LevelName { get; set; }
    public int? GameType { get; set; }
    public int? Difficulty { get; set; }
    public bool? DifficultyLocked { get; set; }
    public bool? AllowCommands { get; set; }
    public long? Seed { get; set; }

    /// <summary>规则 id → 归一化文本；不在字典里的规则保持原样。</summary>
    public Dictionary<string, string>? Rules { get; set; }
}

/// <summary>写回后逐字段核对的结果。</summary>
public sealed class WorldFieldCheck
{
    public string Field { get; init; } = "";
    public string Expected { get; init; } = "";
    public string Actual { get; init; } = "";
    public bool Ok { get; init; }

    public override string ToString() =>
        $"{(Ok ? "OK  " : "FAIL")} {Field}：期望 {Expected}，实际 {Actual}";
}

public sealed class WorldSaveResult
{
    public string BackupPath { get; init; } = "";
    public List<WorldFieldCheck> Checks { get; init; } = new();
    public bool Ok => Checks.All(c => c.Ok);
    public int PassedCount => Checks.Count(c => c.Ok);
}

/// <summary>写回校验失败：已把备份复制回 level.dat，再抛出给界面提示。</summary>
public sealed class WorldSaveVerificationException : Exception
{
    public IReadOnlyList<WorldFieldCheck> Checks { get; }
    public string BackupPath { get; }

    public WorldSaveVerificationException(IReadOnlyList<WorldFieldCheck> checks, string backupPath)
        : base(BuildMessage(checks, backupPath))
    {
        Checks = checks;
        BackupPath = backupPath;
    }

    private static string BuildMessage(IReadOnlyList<WorldFieldCheck> checks, string backupPath)
    {
        var failed = checks.Where(c => !c.Ok).Take(3).Select(c => $"{c.Field}（期望 {c.Expected}，实际 {c.Actual}）");
        var more = checks.Count(c => !c.Ok) > 3 ? " 等" : "";
        return $"写回校验失败：{string.Join("；", failed)}{more}。已自动恢复备份 {Path.GetFileName(backupPath)}。";
    }
}

/// <summary>
/// 世界设置的“读 → 改 → 写 → 再读核对”闭环。所有写入都走 Core/NbtIO，
/// 不另写解析器；写回后一定重新从磁盘加载，逐字段比对，失败自动回滚。
/// </summary>
public static class WorldSettingsStore
{
    public static WorldSettingsSnapshot Read(string levelDatPath)
    {
        var doc = LevelDatEditor.Load(levelDatPath);
        return WorldSettingsSnapshot.Read(doc);
    }

    public static WorldSaveResult Apply(string levelDatPath, WorldEditRequest request)
    {
        if (!File.Exists(levelDatPath))
            throw new FileNotFoundException("找不到 level.dat", levelDatPath);

        var doc = LevelDatEditor.Load(levelDatPath);
        var data = doc.Data;

        // 记录写前状态：这些字段不参与修改，但必须完整保留。
        var hadDataVersion = data.TryGetInt("DataVersion", out var dataVersionBefore);
        var hadPlayerBefore = data["Player"] is NbtCompound;
        var hadDataWrapper = doc.HasDataWrapper;

        var backup = LevelDatEditor.CreateBackup(levelDatPath);

        if (!string.IsNullOrWhiteSpace(request.LevelName))
            data.SetString("LevelName", request.LevelName.Trim());

        if (request.GameType is int gameType)
            data.SetInt("GameType", gameType);

        if (request.Difficulty is int difficulty)
            WriteDifficulty(data, Math.Clamp(difficulty, 0, 3), request.DifficultyLocked);
        else if (request.DifficultyLocked is bool locked)
            WriteDifficulty(data, CurrentDifficulty(data), locked);

        if (request.AllowCommands is bool allowCommands)
            data.SetByte("allowCommands", (byte)(allowCommands ? 1 : 0));

        if (request.Seed is long seed)
            LevelDatEditor.WriteSeed(data, seed);

        if (request.Rules is { Count: > 0 })
        {
            var store = GameRuleStore.Open(data);
            foreach (var (id, raw) in request.Rules)
            {
                var def = GameRulesCatalog.Find(id);
                var text = def is null ? raw : WorldSettingsSnapshot.NormalizeRuleText(def, raw);
                if (def is null)
                {
                    // 未知规则按值的形态写入，尽量保留原来的 NBT 类型。
                    if (text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                        text.Equals("false", StringComparison.OrdinalIgnoreCase))
                        store.SetBool(id, text.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                        store.SetInt(id, n);
                    else
                        store.SetString(id, text);
                }
                else if (def.Kind == GameRuleKind.Bool)
                {
                    store.SetBool(id, text == "true");
                }
                else
                {
                    store.SetInt(id, int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                        ? n
                        : def.DefaultInt);
                }
            }
        }

        // 游戏模式同时写进玩家档案，否则已进入过世界的玩家还要手动 /gamemode。
        if (request.GameType is int immediateGameType && data["Player"] is NbtCompound player)
            player.SetInt("playerGameType", immediateGameType);

        LevelDatEditor.Save(doc);
        Log.Info("World", $"已写入 {levelDatPath}（备份 {Path.GetFileName(backup)}）");

        // 关键一步：不信任内存里的对象，重新从磁盘读一遍再核对。
        var reloaded = LevelDatEditor.Load(levelDatPath);
        var after = reloaded.Data;
        var checks = new List<WorldFieldCheck>();

        void Check(string field, string expected, string actual) =>
            checks.Add(new WorldFieldCheck
            {
                Field = field,
                Expected = expected,
                Actual = actual,
                Ok = string.Equals(expected, actual, StringComparison.Ordinal),
            });

        if (!hadDataWrapper && reloaded.HasDataWrapper)
        {
            // 极老存档可能直接以字段为根；这里只写字段，不应凭空多出 Data 包装。
            Check("Root.Data 包装", "无", "有");
        }

        if (request.LevelName is not null)
        {
            var expected = request.LevelName.Trim();
            after.TryGetString("LevelName", out var actual);
            Check("Data.LevelName", expected, actual);
        }

        if (request.GameType is int expectedGameType)
        {
            Check("Data.GameType", expectedGameType.ToString(CultureInfo.InvariantCulture),
                after.TryGetInt("GameType", out var actualGameType)
                    ? actualGameType.ToString(CultureInfo.InvariantCulture)
                    : "(缺失)");
        }

        if (request.Difficulty is int expectedDifficulty)
        {
            var clamped = Math.Clamp(expectedDifficulty, 0, 3);
            Check("Data.Difficulty", clamped.ToString(CultureInfo.InvariantCulture),
                after.TryGetByte("Difficulty", out var actualDifficulty)
                    ? ((int)actualDifficulty).ToString(CultureInfo.InvariantCulture)
                    : "(缺失)");
        }

        if (request.AllowCommands is bool expectedAllow)
        {
            var actual = after.TryGetByte("allowCommands", out var raw) && raw != 0;
            Check("Data.allowCommands", expectedAllow ? "1" : "0", actual ? "1" : "0");
        }

        if (request.Seed is long expectedSeed)
        {
            Check("Data.RandomSeed", expectedSeed.ToString(CultureInfo.InvariantCulture),
                after.TryGetLong("RandomSeed", out var randomSeed)
                    ? randomSeed.ToString(CultureInfo.InvariantCulture)
                    : "(缺失)");

            // 其它种子字段也必须同步，否则不同版本会读到新旧两个值。
            // RandomSeed 上面已经单独核对过，这里不再重复。
            foreach (var field in LevelDatEditor.FindSeedFields(after).Where(f => f.Path != "RandomSeed"))
            {
                var value = LevelDatEditor.ReadSeedValue(after, field);
                Check("Data." + field.Path, expectedSeed.ToString(CultureInfo.InvariantCulture),
                    value?.ToString(CultureInfo.InvariantCulture) ?? "(缺失)");
            }
        }

        if (request.Rules is { Count: > 0 })
        {
            var store = GameRuleStore.Open(after);
            foreach (var (id, raw) in request.Rules)
            {
                var def = GameRulesCatalog.Find(id);
                if (def is null) continue;
                var expected = WorldSettingsSnapshot.NormalizeRuleText(def, raw);
                var tag = store.Get(id);
                var actual = tag is null ? "(缺失)" : WorldSettingsSnapshot.NormalizeRuleValue(def, tag);
                Check($"{store.ContainerName}.{id}", expected, actual);
            }
        }

        if (request.GameType is not null && hadPlayerBefore)
        {
            var actual = after["Player"] is NbtCompound playerAfter &&
                         playerAfter.TryGetInt("playerGameType", out var pgt)
                ? pgt.ToString(CultureInfo.InvariantCulture)
                : "(缺失)";
            Check("Data.Player.playerGameType",
                request.GameType.Value.ToString(CultureInfo.InvariantCulture), actual);
        }

        if (hadPlayerBefore)
            Check("Data.Player", "存在", after["Player"] is NbtCompound ? "存在" : "丢失");

        Check("Data.DataVersion",
            hadDataVersion ? dataVersionBefore.ToString(CultureInfo.InvariantCulture) : "(缺失)",
            after.TryGetInt("DataVersion", out var dvAfter)
                ? dvAfter.ToString(CultureInfo.InvariantCulture)
                : "(缺失)");

        var result = new WorldSaveResult { BackupPath = backup, Checks = checks };
        foreach (var check in checks)
            Log.Info("World", "校验 " + check);

        if (!result.Ok)
        {
            try
            {
                File.Copy(backup, levelDatPath, overwrite: true);
                Log.Warn("World", $"校验失败，已恢复 {Path.GetFileName(backup)}");
            }
            catch (Exception ex)
            {
                Log.Error("World", $"校验失败且恢复备份失败：{ex.Message}");
            }
            throw new WorldSaveVerificationException(checks, backup);
        }

        return result;
    }

    private static int CurrentDifficulty(NbtCompound data) =>
        data.TryGetByte("Difficulty", out var d) ? Math.Clamp((int)d, 0, 3) : 2;

    public static string DifficultyName(int value) => value switch
    {
        0 => "peaceful",
        1 => "easy",
        2 => "normal",
        _ => "hard",
    };

    /// <summary>
    /// 难度不是游戏规则，而是 Data.Difficulty（0-3）。1.21.2+ 部分版本另存
    /// difficulty_settings 复合标签，存在时按原有类型同步，避免新版本只认那一份。
    /// </summary>
    private static void WriteDifficulty(NbtCompound data, int value, bool? locked)
    {
        data.SetByte("Difficulty", (byte)value);

        if (data["difficulty_settings"] is NbtCompound settings)
        {
            switch (settings["difficulty"])
            {
                case NbtString: settings.SetString("difficulty", DifficultyName(value)); break;
                case NbtByte: settings.SetByte("difficulty", (byte)value); break;
                case NbtInt: settings.SetInt("difficulty", value); break;
                default: settings.SetString("difficulty", DifficultyName(value)); break;
            }

            if (locked is bool lockedInner)
            {
                switch (settings["locked"])
                {
                    case NbtInt: settings.SetInt("locked", lockedInner ? 1 : 0); break;
                    default: settings.SetByte("locked", (byte)(lockedInner ? 1 : 0)); break;
                }
            }
        }

        if (locked is bool lockedOuter)
        {
            switch (data["DifficultyLocked"])
            {
                case NbtInt: data.SetInt("DifficultyLocked", lockedOuter ? 1 : 0); break;
                default: data.SetByte("DifficultyLocked", (byte)(lockedOuter ? 1 : 0)); break;
            }
        }
    }
}