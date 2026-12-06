using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// Java 版 / 基岩版存档互转。
///
/// ⚠ 重要前提（必须如实告诉用户，不能假装无损）：
///   Java 与基岩版的存档格式**完全不同**，没有官方互转通道。
///   市面上的「转换工具」实际只做两件事：
///     1. 把种子（seed）与生成器设置搬过去，让新世界生成出**地形相近**的世界；
///     2. 搬玩家位置、时间、天气等少量元数据。
///   方块实体、红石状态、实体、容器内容、建筑完整性**都无法保证**。
///
/// 所以这里的实现刻意保守，底线是「不破坏原始存档」：
///   · 只读源 level.dat，绝不写入；
///   · 结果写进新目录，不与源存档混在一起；
///   · 生成「转换说明.txt」写清发生了什么、怎么用；
///   · 界面必须展示 <see cref="Disclaimer"/>，不能让用户以为是无损转换。
/// </summary>
public static class SaveConverter
{
    /// <summary>转换能力说明（界面必须展示，避免用户误以为能无损搬建筑）。</summary>
    public const string Disclaimer =
        "Java 与基岩版存档格式完全不同，没有官方无损转换。\n" +
        "本功能只迁移「世界种子 + 生成设置 + 基础元数据」，" +
        "导入后由游戏重新生成地形；建筑、红石、容器、实体会丢失。\n" +
        "原始存档不会被修改，转换结果写入新目录。";

    public sealed class Result
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
        /// <summary>输出目录（成功时有效）。</summary>
        public string? OutputDir { get; set; }
        /// <summary>迁移到的种子。</summary>
        public long? Seed { get; set; }
    }

    // ============================================================ Java → 基岩

    /// <summary>
    /// Java 存档 → 基岩版骨架。
    ///
    /// 读 Java 的 level.dat（gzip + big-endian NBT）取种子，生成基岩版
    /// 能识别的世界目录（little-endian、未压缩 level.dat + levelname.txt）。
    /// </summary>
    public static async Task<Result> JavaToBedrockAsync(
        string javaWorldDir, string outputRoot, string? name = null, CancellationToken ct = default)
    {
        var result = new Result();
        try
        {
            if (!Directory.Exists(javaWorldDir))
            {
                result.Message = "Java 存档目录不存在：" + javaWorldDir;
                return result;
            }

            var levelDat = Path.Combine(javaWorldDir, "level.dat");
            if (!File.Exists(levelDat))
            {
                result.Message = "这不是 Java 存档目录（缺少 level.dat）";
                return result;
            }

            // 1) 读源 level.dat
            var root = await Task.Run(() => NbtIO.ReadFile(levelDat), ct).ConfigureAwait(false);
            var data = root["Data"] as NbtCompound ?? root;
            var seed = data.TryGetLong("RandomSeed", out var s) ? s : 0L;
            var worldName = name ?? Path.GetFileName(javaWorldDir.TrimEnd(Path.DirectorySeparatorChar));

            // 2) 写基岩骨架
            var outDir = Path.Combine(outputRoot, SanitizeName(worldName) + "_bedrock");
            Directory.CreateDirectory(outDir);

            await File.WriteAllTextAsync(Path.Combine(outDir, "levelname.txt"), worldName, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "level.dat"),
                BuildBedrockLevelDat(worldName, seed), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(outDir, "转换说明.txt"),
                BuildReadme(javaWorldDir, seed,
                    "使用方法：把整个文件夹放进\r\n" +
                    "  %LOCALAPPDATA%\\Packages\\Microsoft.MinecraftUWP_8wekyb3d8bbwe\\LocalState\\games\\com.mojang\\minecraftWorlds\\\r\n" +
                    "然后启动基岩版，在「世界」列表里能看到它（按种子重新生成地形）。"),
                ct).ConfigureAwait(false);

            result.Ok = true;
            result.Seed = seed;
            result.OutputDir = outDir;
            result.Message = $"已生成基岩版骨架（种子 {seed}），基岩版会按这个种子重新生成地形。";
        }
        catch (Exception ex)
        {
            Log.Error("SaveConvert", "Java→基岩失败：" + ex.Message);
            result.Message = "转换失败：" + ex.Message;
        }
        return result;
    }

    // ============================================================ 基岩 → Java

    /// <summary>
    /// 基岩存档 → Java 骨架。
    ///
    /// 读基岩 level.dat（little-endian、通常未压缩）取种子，生成 Java 可识别的
    /// level.dat（gzip + big-endian），并把 initialized 设为 false，
    /// 这样进入世界时游戏会按种子生成地形，而不是当成空世界。
    /// </summary>
    public static async Task<Result> BedrockToJavaAsync(
        string bedrockWorldDir, string outputRoot, string? name = null, CancellationToken ct = default)
    {
        var result = new Result();
        try
        {
            if (!Directory.Exists(bedrockWorldDir))
            {
                result.Message = "基岩存档目录不存在：" + bedrockWorldDir;
                return result;
            }

            var levelDat = Path.Combine(bedrockWorldDir, "level.dat");
            if (!File.Exists(levelDat))
            {
                result.Message = "这不是基岩版存档目录（缺少 level.dat）";
                return result;
            }

            var root = await Task.Run(() => ReadAny(levelDat), ct).ConfigureAwait(false);
            if (root is null)
            {
                result.Message = "无法解析基岩 level.dat";
                return result;
            }

            var seed = root.TryGetLong("RandomSeed", out var s) ? s
                     : root.TryGetLong("Seed", out var s2) ? s2 : 0L;
            var worldName = name ?? Path.GetFileName(bedrockWorldDir.TrimEnd(Path.DirectorySeparatorChar));

            var outDir = Path.Combine(outputRoot, SanitizeName(worldName) + "_java");
            Directory.CreateDirectory(outDir);
            Directory.CreateDirectory(Path.Combine(outDir, "region"));
            Directory.CreateDirectory(Path.Combine(outDir, "data"));

            await File.WriteAllBytesAsync(Path.Combine(outDir, "level.dat"),
                BuildJavaLevelDat(worldName, seed), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(outDir, "转换说明.txt"),
                BuildReadme(bedrockWorldDir, seed,
                    "使用方法：把整个文件夹放进 .minecraft/saves/ 下，\r\n" +
                    "启动游戏后世界列表里会出现它，首次进入会按种子生成新地形。"),
                ct).ConfigureAwait(false);

            result.Ok = true;
            result.Seed = seed;
            result.OutputDir = outDir;
            result.Message = $"已生成 Java 骨架（种子 {seed}），进入游戏后会按种子生成地形。";
        }
        catch (Exception ex)
        {
            Log.Error("SaveConvert", "基岩→Java失败：" + ex.Message);
            result.Message = "转换失败：" + ex.Message;
        }
        return result;
    }

    // ---------------------------------------------------------------- level.dat 构造

    /// <summary>基岩版 level.dat：little-endian、未压缩、最小可用字段集。</summary>
    private static byte[] BuildBedrockLevelDat(string name, long seed)
    {
        var root = new NbtCompound();
        root.SetString("LevelName", name);
        root.SetLong("RandomSeed", seed);
        root.SetInt("GameType", 0);        // 生存
        root.SetInt("Difficulty", 2);      // 普通
        root.SetInt("Generator", 1);       // 无限
        root.SetLong("LastPlayed", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        root.SetInt("StorageVersion", 10);
        root.SetInt("NetworkVersion", 0);
        root.SetInt("Platform", 2);
        root.SetInt("SpawnX", 0);
        root.SetInt("SpawnY", 64);
        root.SetInt("SpawnZ", 0);
        root.SetLong("Time", 0);
        root.SetLong("DayCycleStopTime", -1);
        root.SetByte("CommandBlockOutput", 1);
        root.SetByte("CommandBlocksEnabled", 1);
        root.SetByte("cheatsEnabled", 0);
        root.Children["experiments"] = new NbtCompound { Name = "experiments" };

        return BedrockNbt.Write(root);
    }

    /// <summary>Java 版 level.dat：big-endian + gzip，initialized=false 让游戏生成地形。</summary>
    private static byte[] BuildJavaLevelDat(string name, long seed)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var gameRules = new NbtCompound { Name = "GameRules" };
        gameRules.SetString("doDaylightCycle", "true");
        gameRules.SetString("doWeatherCycle", "true");
        gameRules.SetString("keepInventory", "false");

        var dataPacks = new NbtCompound { Name = "DataPacks" };
        var enabled = new NbtList { Name = "Enabled", ItemType = NbtType.String };
        enabled.Items.Add(new NbtString { Value = "vanilla" });
        dataPacks.Children["Enabled"] = enabled;
        dataPacks.Children["Disabled"] = new NbtList { Name = "Disabled", ItemType = NbtType.String };

        var worldGen = new NbtCompound { Name = "WorldGenSettings" };
        worldGen.SetByte("bonus_chest", 0);
        worldGen.SetByte("generate_features", 1);
        worldGen.SetLong("seed", seed);
        worldGen.Children["dimensions"] = new NbtCompound { Name = "dimensions" };

        var data = new NbtCompound { Name = "Data" };
        data.SetInt("DataVersion", 4189);     // 1.21.x
        data.SetString("LevelName", name);
        data.SetLong("RandomSeed", seed);
        data.SetInt("version", 19133);
        data.SetInt("GameType", 0);
        data.SetInt("Difficulty", 2);
        data.SetByte("DifficultyLocked", 0);
        data.SetByte("initialized", 0);        // 关键：让游戏按种子生成地形
        data.SetByte("allowCommands", 0);
        data.SetByte("hardcore", 0);
        data.SetLong("DayTime", 0);
        data.SetLong("Time", 0);
        data.SetInt("SpawnX", 0);
        data.SetInt("SpawnY", 64);
        data.SetInt("SpawnZ", 0);
        data.SetLong("LastPlayed", now);
        data.SetInt("clearWeatherTime", 0);
        data.SetInt("rainTime", 0);
        data.SetByte("raining", 0);
        data.SetInt("thunderTime", 0);
        data.SetByte("thundering", 0);
        data.Children["GameRules"] = gameRules;
        data.Children["DataPacks"] = dataPacks;
        data.Children["WorldGenSettings"] = worldGen;

        var root = new NbtCompound();
        root.Children["Data"] = data;
        return NbtIO.Serialize(root, NbtCompression.Gzip);
    }

    /// <summary>基岩 level.dat 通常是未压缩的 little-endian；也兼容被压缩过的情况。</summary>
    private static NbtCompound? ReadAny(string path)
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            // gzip 头
            if (raw.Length > 2 && raw[0] == 0x1F && raw[1] == 0x8B)
                return NbtIO.ReadFile(path);
            return BedrockNbt.Read(raw);
        }
        catch (Exception ex)
        {
            Log.Debug("SaveConvert", "读 level.dat 失败：" + ex.Message);
            return null;
        }
    }

    private static string BuildReadme(string source, long seed, string usage) =>
        $"源存档：{source}\r\n" +
        $"转换时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n" +
        $"种子：{seed}\r\n\r\n" +
        Disclaimer + "\r\n\r\n" + usage;

    private static string SanitizeName(string name)
    {
        var arr = name.ToCharArray();
        for (var i = 0; i < arr.Length; i++)
            if (Array.IndexOf(Path.GetInvalidFileNameChars(), arr[i]) >= 0) arr[i] = '_';
        var s = new string(arr).Trim();
        return s.Length == 0 ? "world" : s;
    }
}