using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>level.dat 的压缩方式。游戏存档默认 gzip；写入时必须按原样保留。</summary>
public enum LevelFormat { None, Gzip, Zlib }

/// <summary>
/// 一次 level.dat 读取结果：保留原始压缩方式与 root/Data 层级，
/// 写入时才能做到「只改字段、其它一切照旧」。
/// </summary>
public sealed class LevelDatDocument
{
    public string Path { get; init; } = "";
    public NbtCompound Root { get; init; } = new();
    public LevelFormat Compression { get; init; } = LevelFormat.Gzip;

    /// <summary>1.13+ 的 level.dat 是 root.Data；极老的存档可能直接是字段本身。</summary>
    public NbtCompound Data => Root["Data"] as NbtCompound ?? Root;

    public bool HasDataWrapper => Root["Data"] is NbtCompound;

    public int DataVersion => Data.TryGetInt("DataVersion", out var v) ? v : 0;
}

/// <summary>
/// level.dat 的底层读写：压缩方式识别、临时文件 + File.Replace 原子替换、备份、种子字段定位。
/// 与界面无关，自检和 WorldService 共用同一套代码。
/// </summary>
public static class LevelDatEditor
{
    public const string LegacyRulesKey = "GameRules";
    public const string ModernRulesKey = "game_rules";

    /// <summary>1.21.9+ 把游戏规则换成了 game_rules（带命名空间 id）。</summary>
    public const int ModernGameRulesDataVersion = 4600;

    // ---------------------------------------------------------------- 文件读写

    public static LevelFormat DetectCompression(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var head = new byte[2];
            if (fs.Read(head, 0, 2) < 2) return LevelFormat.None;
            if (head[0] == 0x1F && head[1] == 0x8B) return LevelFormat.Gzip;
            if ((head[0] & 0x0F) == 0x08 && (head[1] & 0x03) == 0x00) return LevelFormat.Zlib;
            return LevelFormat.None;
        }
        catch { return LevelFormat.None; }
    }

    public static LevelDatDocument Load(string path)
    {
        var format = DetectCompression(path);
        var root = NbtIO.ReadFile(path);
        return new LevelDatDocument { Path = path, Root = root, Compression = format };
    }

    /// <summary>
    /// 原子写入：先写 level.dat.tmp（落盘），再用 File.Replace 顶替正式文件；
    /// 不支持 Replace 的场合退回 Move（此时调用方必须已经备份过原文件）。
    /// </summary>
    public static void Save(LevelDatDocument doc)
    {
        var path = doc.Path;
        var tmp = path + ".tmp";
        var compression = doc.Compression switch
        {
            LevelFormat.Gzip => NbtCompression.Gzip,
            LevelFormat.Zlib => NbtCompression.Zlib,
            _ => NbtCompression.None,
        };
        var bytes = NbtIO.Serialize(doc.Root, compression);

        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }

        if (File.Exists(path))
        {
            try
            {
                File.Replace(tmp, path, null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex)
            {
                // 某些网络盘 / 只读属性会让 Replace 失败；Move 仍然可用。
                Log.Warn("World", $"File.Replace 失败，回退 Move：{ex.Message}");
                File.Move(tmp, path, overwrite: true);
                return;
            }
        }
        File.Move(tmp, path);
    }

    /// <summary>同目录 level.dat.bak-yyyyMMdd-HHmmss；同一秒内多次保存自动加序号。</summary>
    public static string CreateBackup(string levelDat)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backup = levelDat + ".bak-" + stamp;
        var n = 1;
        while (File.Exists(backup))
            backup = levelDat + ".bak-" + stamp + "-" + n++;
        File.Copy(levelDat, backup, overwrite: false);
        return backup;
    }

    /// <summary>找出最近一次备份（时间戳备份与老版 level.dat.bak 一起比较）。找不到返回 null。</summary>
    public static string? FindLatestBackup(string levelDat)
    {
        try
        {
            var dir = Path.GetDirectoryName(levelDat);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var name = Path.GetFileName(levelDat);
            return Directory.EnumerateFiles(dir, name + ".bak*")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 种子字段

    public sealed class SeedField
    {
        public string Path { get; init; } = "";
        public bool Json { get; init; }
    }

    public static bool TryReadSeed(NbtCompound data, out long seed, out SeedField? field)
    {
        foreach (var f in FindSeedFields(data))
        {
            if (ReadSeedValue(data, f) is { } v) { seed = v; field = f; return true; }
        }
        seed = 0;
        field = null;
        return false;
    }

    public static List<SeedField> FindSeedFields(NbtCompound data)
    {
        var list = new List<SeedField>();
        if (data["WorldGenSettings"] is NbtCompound wgs && wgs["seed"] is not null)
            list.Add(new SeedField { Path = "WorldGenSettings.seed" });
        if (data["generatorSettings"] is NbtString gs && JsonSeed(gs.Value) is not null)
            list.Add(new SeedField { Path = "generatorSettings.seed", Json = true });
        if (data["generatorOptions"] is NbtString go && JsonSeed(go.Value) is not null)
            list.Add(new SeedField { Path = "generatorOptions.seed", Json = true });
        if (data["RandomSeed"] is not null)
            list.Add(new SeedField { Path = "RandomSeed" });
        return list;
    }

    /// <summary>
    /// 写入种子：<b>始终</b>写 Data.RandomSeed（界面与文档都承诺这个字段），
    /// 同时把所有已存在的其它种子字段一起更新——新版 WorldGenSettings.seed、
    /// 1.15 及以前 generatorSettings / generatorOptions 里的 JSON。
    /// 只改一个字段的话，不同版本可能各读各的，玩家会看到「种子没变」。
    /// 返回实际写到的字段，供读回校验。
    /// </summary>
    public static List<SeedField> WriteSeed(NbtCompound data, long seed)
    {
        var written = new List<SeedField>();

        foreach (var f in FindSeedFields(data))
        {
            switch (f.Path)
            {
                case "WorldGenSettings.seed":
                    if (data["WorldGenSettings"] is NbtCompound wgs) wgs.SetLong("seed", seed);
                    break;
                case "RandomSeed":
                    // 稍后统一写，避免在列表里出现两次
                    continue;
                case "generatorSettings.seed":
                    WriteJsonSeed(data, "generatorSettings", seed);
                    break;
                case "generatorOptions.seed":
                    WriteJsonSeed(data, "generatorOptions", seed);
                    break;
                default:
                    continue;
            }
            written.Add(f);
        }

        // 原版一旦生成过世界，RandomSeed 一定存在；缺失时补上，保证所有版本都能读到。
        data.SetLong("RandomSeed", seed);
        written.Add(new SeedField { Path = "RandomSeed" });

        // 1.16+ 的存档有 WorldGenSettings，但可能还没有 seed 子项；一起补上。
        if (data["WorldGenSettings"] is NbtCompound modern &&
            !written.Any(f => f.Path == "WorldGenSettings.seed"))
        {
            modern.SetLong("seed", seed);
            written.Add(new SeedField { Path = "WorldGenSettings.seed" });
        }

        return written;
    }

    public static long? ReadSeedValue(NbtCompound data, SeedField field)
    {
        switch (field.Path)
        {
            case "WorldGenSettings.seed":
                if (data["WorldGenSettings"] is NbtCompound wgs && wgs.TryGetLong("seed", out var v)) return v;
                return null;
            case "RandomSeed":
                return data.TryGetLong("RandomSeed", out var r) ? r : null;
            case "generatorSettings.seed":
                return data["generatorSettings"] is NbtString s ? JsonSeed(s.Value) : null;
            case "generatorOptions.seed":
                return data["generatorOptions"] is NbtString o ? JsonSeed(o.Value) : null;
            default:
                return null;
        }
    }

    public static string ReadSeedText(NbtCompound data, SeedField field)
        => ReadSeedValue(data, field)?.ToString(CultureInfo.InvariantCulture) ?? "(缺失)";

    private static long? JsonSeed(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is JsonObject obj && obj["seed"] is JsonNode node)
            {
                if (node.GetValueKind() == System.Text.Json.JsonValueKind.Number && node.AsValue().TryGetValue<long>(out var l))
                    return l;
                var text = node.ToJsonString().Trim('"');
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l2)) return l2;
            }
        }
        catch { }
        return null;
    }

    private static void WriteJsonSeed(NbtCompound data, string key, long seed)
    {
        if (data[key] is not NbtString s || string.IsNullOrWhiteSpace(s.Value)) return;
        try
        {
            if (JsonNode.Parse(s.Value) is not JsonObject obj) return;
            obj["seed"] = seed;
            data.SetString(key, obj.ToJsonString());
        }
        catch { }
    }
}

/// <summary>游戏规则容器的格式。1.13-1.21.8 是 GameRules（值是 String），1.21.9+ 是 game_rules（byte/int）。</summary>
public enum GameRuleFormat
{
    /// <summary>GameRules 复合标签，值为字符串（原版 1.13-1.21.8）。</summary>
    LegacyCompound,
    /// <summary>GameRules 字符串列表，形如 "doDaylightCycle=true"（更老/第三方工具写的格式）。</summary>
    StringList,
    /// <summary>game_rules 复合标签，值为 byte / int（1.21.9+）。</summary>
    ModernCompound,
}

/// <summary>
/// 游戏规则的读写视图：不关心容器是 compound 还是 string 列表，
/// 写入时保留该项原本的标签类型（String / Byte / Short / Int / Long），避免游戏读不出来。
/// </summary>
public sealed class GameRuleStore
{
    private readonly NbtCompound _data;

    public string ContainerName { get; }
    public GameRuleFormat Format { get; }
    public bool Modern => Format == GameRuleFormat.ModernCompound;
    public string FormatName => Format switch
    {
        GameRuleFormat.ModernCompound => "game_rules（1.21.9+ 命名空间规则）",
        GameRuleFormat.StringList => "GameRules（字符串列表）",
        _ => "GameRules（字符串）",
    };

    private GameRuleStore(NbtCompound data, string name, GameRuleFormat format)
    {
        _data = data;
        ContainerName = name;
        Format = format;
    }

    public static GameRuleStore Open(NbtCompound data)
    {
        if (data[LevelDatEditor.ModernRulesKey] is NbtCompound)
            return new GameRuleStore(data, LevelDatEditor.ModernRulesKey, GameRuleFormat.ModernCompound);
        if (data[LevelDatEditor.LegacyRulesKey] is NbtList)
            return new GameRuleStore(data, LevelDatEditor.LegacyRulesKey, GameRuleFormat.StringList);
        if (data[LevelDatEditor.LegacyRulesKey] is NbtCompound)
            return new GameRuleStore(data, LevelDatEditor.LegacyRulesKey, GameRuleFormat.LegacyCompound);

        // 没有规则容器：按 DataVersion 判断该用哪种格式新建。
        var dv = data.TryGetInt("DataVersion", out var v) ? v : 0;
        return dv >= LevelDatEditor.ModernGameRulesDataVersion
            ? new GameRuleStore(data, LevelDatEditor.ModernRulesKey, GameRuleFormat.ModernCompound)
            : new GameRuleStore(data, LevelDatEditor.LegacyRulesKey, GameRuleFormat.LegacyCompound);
    }

    public bool IsPresent => _data[ContainerName] is NbtCompound or NbtList;

    public NbtTag? Get(string id)
    {
        if (Format == GameRuleFormat.StringList)
        {
            if (_data[ContainerName] is not NbtList list) return null;
            foreach (var item in list.Items)
            {
                if (item is not NbtString s) continue;
                var eq = s.Value.IndexOf('=');
                if (eq <= 0) continue;
                if (s.Value[..eq].Trim() == id)
                    return new NbtString { Name = id, Value = s.Value[(eq + 1)..].Trim() };
            }
            return null;
        }
        return (_data[ContainerName] as NbtCompound)?[id];
    }

    /// <summary>当前值实际使用的 NBT 类型名；缺失时给出该格式写入时的类型。</summary>
    public string TypeName(string id)
    {
        var existing = Get(id);
        if (existing is not null) return existing.Type.ToString();
        return Format == GameRuleFormat.ModernCompound ? "Byte/Int" : "String";
    }

    public void SetBool(string id, bool value)
    {
        if (Format == GameRuleFormat.StringList) { SetListEntry(id, value ? "true" : "false"); return; }
        var compound = EnsureCompound();
        switch (compound[id])
        {
            case NbtString: compound.SetString(id, value ? "true" : "false"); break;
            case NbtByte: compound.SetByte(id, (byte)(value ? 1 : 0)); break;
            case NbtShort: compound.Children[id] = new NbtShort { Name = id, Value = (short)(value ? 1 : 0) }; break;
            case NbtInt: compound.SetInt(id, value ? 1 : 0); break;
            case NbtLong: compound.SetLong(id, value ? 1 : 0); break;
            default:
                if (Modern) compound.SetByte(id, (byte)(value ? 1 : 0));
                else compound.SetString(id, value ? "true" : "false");
                break;
        }
    }

    public void SetInt(string id, int value)
    {
        if (Format == GameRuleFormat.StringList) { SetListEntry(id, value.ToString(CultureInfo.InvariantCulture)); return; }
        var compound = EnsureCompound();
        switch (compound[id])
        {
            case NbtString: compound.SetString(id, value.ToString(CultureInfo.InvariantCulture)); break;
            case NbtByte: compound.SetByte(id, (byte)Math.Clamp(value, 0, 255)); break;
            case NbtShort: compound.Children[id] = new NbtShort { Name = id, Value = (short)Math.Clamp(value, short.MinValue, short.MaxValue) }; break;
            case NbtInt: compound.SetInt(id, value); break;
            case NbtLong: compound.SetLong(id, value); break;
            default:
                if (Modern) compound.SetInt(id, value);
                else compound.SetString(id, value.ToString(CultureInfo.InvariantCulture));
                break;
        }
    }

    /// <summary>
    /// 写非 bool / 非整数形态的规则值（模组自定义规则可能用字符串）。
    /// 已有数字类型时尽量按数字写回，避免把模组期望的 Byte 改成 String。
    /// </summary>
    public void SetString(string id, string value)
    {
        if (Format == GameRuleFormat.StringList) { SetListEntry(id, value); return; }
        var compound = EnsureCompound();
        switch (compound[id])
        {
            case NbtByte:
                if (byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)) compound.SetByte(id, b);
                else compound.SetString(id, value);
                break;
            case NbtShort:
                if (short.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sh))
                    compound.Children[id] = new NbtShort { Name = id, Value = sh };
                else compound.SetString(id, value);
                break;
            case NbtInt:
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) compound.SetInt(id, i);
                else compound.SetString(id, value);
                break;
            case NbtLong:
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) compound.SetLong(id, l);
                else compound.SetString(id, value);
                break;
            default:
                compound.SetString(id, value);
                break;
        }
    }

    private NbtCompound EnsureCompound()
    {
        if (_data[ContainerName] is NbtCompound c) return c;
        c = new NbtCompound { Name = ContainerName };
        _data.Children[ContainerName] = c;
        return c;
    }

    private void SetListEntry(string id, string value)
    {
        if (_data[ContainerName] is not NbtList list)
        {
            list = new NbtList { Name = ContainerName, ItemType = NbtType.String };
            _data.Children[ContainerName] = list;
        }
        foreach (var item in list.Items)
        {
            if (item is not NbtString s) continue;
            var eq = s.Value.IndexOf('=');
            if (eq <= 0 || s.Value[..eq].Trim() != id) continue;
            s.Value = id + "=" + value;
            return;
        }
        list.Items.Add(new NbtString { Name = "", Value = id + "=" + value });
    }

    public static bool TagToBool(NbtTag? tag) => tag switch
    {
        NbtString s => s.Value.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Value == "1",
        NbtByte b => b.Value != 0,
        NbtShort s => s.Value != 0,
        NbtInt i => i.Value != 0,
        NbtLong l => l.Value != 0,
        _ => false,
    };

    public static int TagToInt(NbtTag? tag) => tag switch
    {
        NbtString s => int.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n
            : s.Value.Equals("true", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
        NbtByte b => b.Value,
        NbtShort s => s.Value,
        NbtInt i => i.Value,
        NbtLong l => (int)Math.Clamp(l.Value, int.MinValue, int.MaxValue),
        _ => 0,
    };
}
