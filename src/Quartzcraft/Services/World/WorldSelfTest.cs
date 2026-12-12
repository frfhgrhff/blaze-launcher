using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 世界设置的自检：在临时目录里造一个最小 level.dat（以及 options.txt），
/// 完整跑一遍「读 → 改 → 写 → 再读核对」，并逐项打印结果。
///
/// 用法：WorldSelfTest.Run()（控制台/测试工程均可调用），返回 0 表示全部通过。
/// </summary>
public static class WorldSelfTest
{
    private static int _pass;
    private static int _fail;

    public static int Run(string? workDir = null)
    {
        _pass = 0;
        _fail = 0;

        var dir = string.IsNullOrWhiteSpace(workDir)
            ? Path.Combine(Path.GetTempPath(), "breeze-world-selftest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"))
            : workDir!;

        Console.WriteLine("============================================================");
        Console.WriteLine("Breeze Launcher · 世界设置自检");
        Console.WriteLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Console.WriteLine("工作目录：" + dir);
        Console.WriteLine("============================================================");

        try
        {
            Directory.CreateDirectory(dir);
            TestLegacyLevelDat(dir);
            TestModernLevelDat(dir);
            TestRuleFormats(dir);
            TestOptionsAndBindings(dir);
        }
        catch (Exception ex)
        {
            Fail("未捕获异常", ex.ToString());
        }

        Console.WriteLine();
        Console.WriteLine("------------------------------------------------------------");
        Console.WriteLine($"结果：{_pass} 项通过，{_fail} 项失败");
        Console.WriteLine("============================================================");
        return _fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------ level.dat（经典格式）

    private static void TestLegacyLevelDat(string root)
    {
        var worldDir = Path.Combine(root, "saves", "自检世界");
        Directory.CreateDirectory(worldDir);
        var levelDat = Path.Combine(worldDir, "level.dat");

        Console.WriteLine();
        Console.WriteLine("[1] 生成最小 level.dat（gzip / Data.GameRules 字符串格式）");
        WriteMinimalLevelDat(levelDat, modernSeed: false);
        Check("level.dat 已生成", File.Exists(levelDat), levelDat);

        var head = File.ReadAllBytes(levelDat).Take(2).ToArray();
        Check("写入压缩格式为 gzip", head.Length == 2 && head[0] == 0x1F && head[1] == 0x8B,
            BitConverter.ToString(head));

        Console.WriteLine();
        Console.WriteLine("[2] 读取初始值");
        var snapshot = WorldSettingsStore.Read(levelDat);
        Console.WriteLine($"    LevelName={snapshot.LevelName}  GameType={snapshot.GameType}  " +
                          $"Difficulty={snapshot.Difficulty}  allowCommands={(snapshot.AllowCommands ? 1 : 0)}  " +
                          $"Seed={snapshot.Seed}");
        Console.WriteLine($"    keepInventory={snapshot.Rules["keepInventory"]}  " +
                          $"doDaylightCycle={snapshot.Rules["doDaylightCycle"]}  " +
                          $"randomTickSpeed={snapshot.Rules["randomTickSpeed"]}");
        Check("初始 keepInventory=false", snapshot.Rules["keepInventory"] == "false", snapshot.Rules["keepInventory"]);
        Check("初始 randomTickSpeed=3", snapshot.Rules["randomTickSpeed"] == "3", snapshot.Rules["randomTickSpeed"]);
        Check("初始 allowCommands=false", !snapshot.AllowCommands, snapshot.AllowCommands.ToString());
        Check("规则容器为 GameRules（字符串）", snapshot.RuleFormatName.Contains("GameRules"), snapshot.RuleFormatName);

        Console.WriteLine();
        Console.WriteLine("[3] 写入修改并读回校验");
        var request = new WorldEditRequest
        {
            LevelName = "自检世界-已改",
            GameType = 1,
            Difficulty = 3,
            AllowCommands = true,
            Seed = 998877665544L,
            Rules = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["keepInventory"] = "true",
                ["doDaylightCycle"] = "false",
                ["doWeatherCycle"] = "false",
                ["doMobSpawning"] = "false",
                ["mobGriefing"] = "false",
                ["doFireTick"] = "false",
                ["randomTickSpeed"] = "7",
            },
        };

        var result = WorldSettingsStore.Apply(levelDat, request);
        foreach (var check in result.Checks)
            Console.WriteLine("    " + check);
        foreach (var check in result.Checks.Where(c => !c.Ok))
            Fail(check.Field, check.Actual);
        _pass += result.Checks.Count(c => c.Ok);
        Check("保存后生成了 level.dat 备份", File.Exists(result.BackupPath), result.BackupPath);

        // 不信内存对象：完全独立地再读一次磁盘。
        Console.WriteLine();
        Console.WriteLine("[4] 独立重读磁盘核对");
        var again = WorldSettingsStore.Read(levelDat);
        Report("LevelName", "自检世界-已改", again.LevelName);
        Report("GameType", "1", again.GameType.ToString(CultureInfo.InvariantCulture));
        Report("Difficulty", "3", again.Difficulty.ToString(CultureInfo.InvariantCulture));
        Report("allowCommands", "true", again.AllowCommands ? "true" : "false");
        Report("RandomSeed", "998877665544", again.Seed.ToString(CultureInfo.InvariantCulture));
        Report("keepInventory", "true", again.Rules["keepInventory"]);
        Report("doDaylightCycle", "false", again.Rules["doDaylightCycle"]);
        Report("doWeatherCycle", "false", again.Rules["doWeatherCycle"]);
        Report("doMobSpawning", "false", again.Rules["doMobSpawning"]);
        Report("mobGriefing", "false", again.Rules["mobGriefing"]);
        Report("doFireTick", "false", again.Rules["doFireTick"]);
        Report("randomTickSpeed", "7", again.Rules["randomTickSpeed"]);

        // 无关字段必须原样保留。
        var doc = LevelDatEditor.Load(levelDat);
        var data = doc.Data;
        Report("Data.SizeOnDisk 未被删除", "123456",
            data.TryGetLong("SizeOnDisk", out var size) ? size.ToString(CultureInfo.InvariantCulture) : "(缺失)");
        Report("Data.Player.playerGameType 同步", "1",
            data["Player"] is NbtCompound player && player.TryGetInt("playerGameType", out var pgt)
                ? pgt.ToString(CultureInfo.InvariantCulture)
                : "(缺失)");
        Report("Data.GameRules 仍为复合标签", "Compound",
            data["GameRules"]?.Type.ToString() ?? "(缺失)");

        // 规则在文件里的原始类型也要保持字符串（原版 1.13-1.21.8 的写法）。
        var ruleText = (data["GameRules"] as NbtCompound)?["keepInventory"];
        Report("GameRules.keepInventory 值类型", "String", ruleText?.Type.ToString() ?? "(缺失)");
        Report("GameRules.keepInventory 原始值", "true", ruleText is NbtString s ? s.Value : "(非字符串)");
    }

    // ------------------------------------------------------------ level.dat（新版格式）

    private static void TestModernLevelDat(string root)
    {
        var worldDir = Path.Combine(root, "saves", "新版世界");
        Directory.CreateDirectory(worldDir);
        var levelDat = Path.Combine(worldDir, "level.dat");

        Console.WriteLine();
        Console.WriteLine("[5] 新版格式：WorldGenSettings.seed + Data.RandomSeed 必须同时更新");
        WriteMinimalLevelDat(levelDat, modernSeed: true);

        var before = WorldSettingsStore.Read(levelDat);
        Report("初始 WorldGenSettings.seed 可读", "12345", before.Seed.ToString(CultureInfo.InvariantCulture));

        var result = WorldSettingsStore.Apply(levelDat, new WorldEditRequest
        {
            Seed = 4242424242L,
            Rules = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["keepInventory"] = "true",
            },
        });
        foreach (var check in result.Checks)
            Console.WriteLine("    " + check);
        foreach (var check in result.Checks.Where(c => !c.Ok))
            Fail(check.Field, check.Actual);
        _pass += result.Checks.Count(c => c.Ok);

        var after = LevelDatEditor.Load(levelDat);
        var wgs = after.Data["WorldGenSettings"] as NbtCompound;
        Report("Data.WorldGenSettings.seed", "4242424242",
            wgs is not null && wgs.TryGetLong("seed", out var modernSeed)
                ? modernSeed.ToString(CultureInfo.InvariantCulture)
                : "(缺失)");
        Report("Data.RandomSeed", "4242424242",
            after.Data.TryGetLong("RandomSeed", out var legacySeed)
                ? legacySeed.ToString(CultureInfo.InvariantCulture)
                : "(缺失)");

        // 已生成区块不会被本工具重写：自检里没有 region 目录，写入后也不应该出现。
        Check("没有生成/改写区块文件", !Directory.Exists(Path.Combine(worldDir, "region")),
            Path.Combine(worldDir, "region"));
    }

    // ------------------------------------------------------------ 其它规则容器格式

    private static void TestRuleFormats(string root)
    {
        Console.WriteLine();
        Console.WriteLine("[6] 规则容器兼容：GameRules 字符串列表 / game_rules Byte（1.21.9+）");

        // 7.1 第三方工具常见的 GameRules 字符串列表
        var listDir = Path.Combine(root, "saves", "列表规则世界");
        Directory.CreateDirectory(listDir);
        var listPath = Path.Combine(listDir, "level.dat");

        var listRoot = new NbtCompound();
        var listData = new NbtCompound { Name = "Data" };
        listData.SetString("LevelName", "列表规则世界");
        listData.SetInt("DataVersion", 3465);
        var ruleList = new NbtList { Name = "GameRules", ItemType = NbtType.String };
        ruleList.Items.Add(new NbtString { Value = "keepInventory=false" });
        ruleList.Items.Add(new NbtString { Value = "randomTickSpeed=3" });
        listData.Children["GameRules"] = ruleList;
        listRoot.Children["Data"] = listData;
        NbtIO.WriteFile(listPath, listRoot, NbtCompression.Gzip);

        var listResult = WorldSettingsStore.Apply(listPath, new WorldEditRequest
        {
            Rules = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["keepInventory"] = "true",
                ["randomTickSpeed"] = "5",
            },
        });
        foreach (var check in listResult.Checks.Where(c => !c.Ok)) Fail(check.Field, check.Actual);
        _pass += listResult.Checks.Count(c => c.Ok);

        var listAfter = LevelDatEditor.Load(listPath).Data;
        var listStore = GameRuleStore.Open(listAfter);
        Report("列表容器仍为 List", "List", listAfter["GameRules"]?.Type.ToString() ?? "(缺失)");
        Report("列表条目数量不变", "2",
            (listAfter["GameRules"] as NbtList)?.Items.Count.ToString(CultureInfo.InvariantCulture) ?? "(缺失)");
        Report("列表.keepInventory", "true",
            WorldSettingsSnapshot.NormalizeRuleValue(GameRulesCatalog.Find("keepInventory")!, listStore.Get("keepInventory")!));
        Report("列表.randomTickSpeed", "5",
            WorldSettingsSnapshot.NormalizeRuleValue(GameRulesCatalog.Find("randomTickSpeed")!, listStore.Get("randomTickSpeed")!));

        // 7.2 1.21.9+ 的 game_rules 复合标签（Byte 值），写入时必须保持 Byte。
        var modernDir = Path.Combine(root, "saves", "现代规则世界");
        Directory.CreateDirectory(modernDir);
        var modernPath = Path.Combine(modernDir, "level.dat");

        var modernRoot = new NbtCompound();
        var modernData = new NbtCompound { Name = "Data" };
        modernData.SetString("LevelName", "现代规则世界");
        modernData.SetInt("DataVersion", 4600);
        var modernRules = new NbtCompound { Name = "game_rules" };
        modernRules.SetByte("doDaylightCycle", 1);
        modernRules.SetByte("randomTickSpeed", 3);
        modernData.Children["game_rules"] = modernRules;
        modernRoot.Children["Data"] = modernData;
        NbtIO.WriteFile(modernPath, modernRoot, NbtCompression.Gzip);

        var modernResult = WorldSettingsStore.Apply(modernPath, new WorldEditRequest
        {
            Rules = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["doDaylightCycle"] = "false",
                ["randomTickSpeed"] = "9",
            },
        });
        foreach (var check in modernResult.Checks.Where(c => !c.Ok)) Fail(check.Field, check.Actual);
        _pass += modernResult.Checks.Count(c => c.Ok);

        var modernAfter = LevelDatEditor.Load(modernPath).Data;
        var modernStore = GameRuleStore.Open(modernAfter);
        Report("现代容器仍为 game_rules", "game_rules", modernStore.ContainerName);
        Report("game_rules.doDaylightCycle 值类型", "Byte",
            (modernAfter["game_rules"] as NbtCompound)?["doDaylightCycle"]?.Type.ToString() ?? "(缺失)");
        Report("game_rules.doDaylightCycle 值", "false",
            WorldSettingsSnapshot.NormalizeRuleValue(GameRulesCatalog.Find("doDaylightCycle")!, modernStore.Get("doDaylightCycle")!));
        Report("game_rules.randomTickSpeed 值", "9",
            WorldSettingsSnapshot.NormalizeRuleValue(GameRulesCatalog.Find("randomTickSpeed")!, modernStore.Get("randomTickSpeed")!));
    }

    // ------------------------------------------------------------ options.txt / 按键

    private static void TestOptionsAndBindings(string root)
    {
        var optionsPath = Path.Combine(root, "options.txt");
        Console.WriteLine();
        Console.WriteLine("[7] options.txt 视频设置与按键绑定往返");

        File.WriteAllText(optionsPath,
            "version:3955\n" +
            "graphicsMode:1\n" +
            "renderDistance:12\n" +
            "simulationDistance:12\n" +
            "guiScale:0\n" +
            "particles:0\n" +
            "fov:70.0\n" +
            "gamma:0.5\n" +
            "maxFps:120\n" +
            "fullscreen:false\n" +
            "ao:true\n" +
            "entityShadows:true\n" +
            "key_key.forward:key.keyboard.w\n" +
            "key_key.jump:key.keyboard.space\n" +
            "key_key.attack:key.mouse.left\n" +
            "key_key.use:key.mouse.right\n" +
            "mod_only_option:keep-me\n");

        var doc = GameOptionsDocument.Load(optionsPath);
        var video = VideoOptions.Read(doc);
        Report("初始 renderDistance", "12", video.RenderDistance.ToString(CultureInfo.InvariantCulture));

        video.RenderDistance = 8;
        video.SimulationDistance = 6;
        video.GuiScale = 2;
        video.Particles = 1;
        video.Fov = 90;
        video.Gamma = 0.8;
        video.MaxFps = 260;
        video.Fullscreen = true;
        video.EntityShadows = false;
        video.ApplyTo(doc);

        var rows = KeyBindings.ReadAll(doc);
        Console.WriteLine($"    读取到 {rows.Count} 条按键（含缺失补全）");
        Check("至少覆盖 14 个必需动作", rows.Count >= 14, rows.Count.ToString(CultureInfo.InvariantCulture));

        // 把「前进」改成 Z，并检查冲突解绑逻辑的数据层支持（这里直接改值）。
        doc.Set("key_key.forward", "key.keyboard.z");
        var saveResult = doc.Save();
        foreach (var check in saveResult.Checks.Where(c => !c.Ok))
            Fail(check.Field, check.Actual);
        _pass += saveResult.Checks.Count(c => c.Ok);
        Check("保存后生成了 options.txt.bak", File.Exists(optionsPath + ".bak"), optionsPath + ".bak");

        var reloaded = GameOptionsDocument.Load(optionsPath);
        Report("options.renderDistance", "8", reloaded.Get("renderDistance") ?? "(缺失)");
        Report("options.simulationDistance", "6", reloaded.Get("simulationDistance") ?? "(缺失)");
        Report("options.guiScale", "2", reloaded.Get("guiScale") ?? "(缺失)");
        Report("options.particles", "1", reloaded.Get("particles") ?? "(缺失)");
        Report("options.fov", "90.0", reloaded.Get("fov") ?? "(缺失)");
        Report("options.gamma", "0.8", reloaded.Get("gamma") ?? "(缺失)");
        Report("options.maxFps", "260", reloaded.Get("maxFps") ?? "(缺失)");
        Report("options.fullscreen", "true", reloaded.Get("fullscreen") ?? "(缺失)");
        Report("options.entityShadows", "false", reloaded.Get("entityShadows") ?? "(缺失)");
        Report("options.key_key.forward", "key.keyboard.z", reloaded.Get("key_key.forward") ?? "(缺失)");
        Report("未知键 mod_only_option 被保留", "keep-me", reloaded.Get("mod_only_option") ?? "(缺失)");
        Report("按键显示名 key.keyboard.left.shift", "左Shift", KeyBindings.Pretty("key.keyboard.left.shift"));
        Report("按键显示名 key.mouse.left", "鼠标左键", KeyBindings.Pretty("key.mouse.left"));

        var finalRows = KeyBindings.ReadAll(reloaded);
        var forward = finalRows.FirstOrDefault(r => r.OptionKey == "key_key.forward");
        Report("按键列表中的前进值", "key.keyboard.z", forward?.Value ?? "(缺失)");
    }

    // ------------------------------------------------------------ 工具

    private static void WriteMinimalLevelDat(string path, bool modernSeed)
    {
        var root = new NbtCompound();
        var data = new NbtCompound { Name = "Data" };
        data.SetString("LevelName", "自检世界");
        data.SetInt("GameType", 0);
        data.SetByte("Difficulty", 2);
        data.SetByte("allowCommands", 0);
        data.SetByte("hardcore", 0);
        data.SetInt("DataVersion", modernSeed ? 4189 : 3955);
        data.SetLong("RandomSeed", 12345);
        data.SetLong("SizeOnDisk", 123456);
        data.SetLong("LastPlayed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var rules = new NbtCompound { Name = "GameRules" };
        rules.SetString("keepInventory", "false");
        rules.SetString("doDaylightCycle", "true");
        rules.SetString("doWeatherCycle", "true");
        rules.SetString("doMobSpawning", "true");
        rules.SetString("mobGriefing", "true");
        rules.SetString("doFireTick", "true");
        rules.SetString("randomTickSpeed", "3");
        data.Children["GameRules"] = rules;

        if (modernSeed)
        {
            var wgs = new NbtCompound { Name = "WorldGenSettings" };
            wgs.SetLong("seed", 12345);
            wgs.SetByte("generate_features", 1);
            data.Children["WorldGenSettings"] = wgs;
        }

        var player = new NbtCompound { Name = "Player" };
        player.SetInt("playerGameType", 0);
        player.SetString("Name", "自检玩家");
        data.Children["Player"] = player;

        root.Children["Data"] = data;
        NbtIO.WriteFile(path, root, NbtCompression.Gzip);
    }

    private static void Report(string name, string expected, string actual)
    {
        Check($"{name}（期望 {expected}）", string.Equals(expected, actual, StringComparison.Ordinal), actual);
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"    [通过] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" · {detail}"));
        }
        else
        {
            Fail(name, detail);
        }
    }

    private static void Fail(string name, string? detail)
    {
        _fail++;
        Console.WriteLine($"    [失败] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" · {detail}"));
    }
}