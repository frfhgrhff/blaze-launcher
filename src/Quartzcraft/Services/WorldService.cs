using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.WebShell;

namespace Quartzcraft.Services;

/// <summary>本地世界（saves）读取与 level.dat 设置读写（对应 G08 的功能语义）。</summary>
public sealed class WorldService
{
    public sealed class WorldInfo
    {
        public string Folder { get; set; } = "";
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string? Version { get; set; }
        public string? GameMode { get; set; }
        public string? Difficulty { get; set; }
        public bool AllowCommands { get; set; }
        public long Seed { get; set; }
        public long LastPlayedUnix { get; set; }
        public bool Hardcore { get; set; }
        public long SizeBytes { get; set; }
        public bool HasLevelDat { get; set; }
        public string IconPath { get; set; } = "";
        public DateTime LastPlayed => LastPlayedUnix > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(LastPlayedUnix).LocalDateTime : File.GetLastWriteTime(Path);
    }

    public static readonly string[] GameModes = { "生存", "创造", "冒险", "旁观" };
    public static readonly string[] Difficulties = { "和平", "简单", "普通", "困难" };

    public List<WorldInfo> Scan(McInstance instance)
    {
        // 隔离实例的存档在 versions/<名字>/saves 下；非隔离实例就是游戏根目录。
        // 用 ContentRoot 而不是 Dir，否则非隔离实例会去一个根本不存在的目录里找存档。
        var savesDir = Path.Combine(instance.ContentRoot, "saves");
        var dirs = new List<string>();
        if (Directory.Exists(savesDir)) dirs.Add(savesDir);
        var globalSaves = Path.Combine(instance.GameDir, "saves");
        if (Directory.Exists(globalSaves) && !Path.GetFullPath(globalSaves).Equals(Path.GetFullPath(savesDir), StringComparison.OrdinalIgnoreCase))
            dirs.Add(globalSaves);

        var result = new List<WorldInfo>();
        foreach (var baseDir in dirs)
        {
            // 优先 Rust 原生核心（breeze_scan_worlds）：读目录 / gzip 解压 / NBT 解析 / 大小统计都在 Rust 做；
            // 原生不可用（QC_NO_RUST_CORE=1 / DLL 缺失 / 返回异常）时回退到下面的 C# 实现，两边字段一致。
            if (BreezeCore.TryScanWorlds(baseDir) is { } native && native.TryGetProperty("ok", out var nok) && nok.ValueKind == JsonValueKind.True &&
                native.TryGetProperty("worlds", out var nworlds) && nworlds.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in nworlds.EnumerateArray())
                {
                    try { result.Add(WorldFromNative(w)); }
                    catch (Exception ex) { Log.Warn("World", $"映射 Rust 世界信息失败：{ex.Message}"); }
                }
                continue;
            }
            // 以「.」开头的目录是启动器自己放的（.qc-backups 世界备份等），不能当成存档列出来
            foreach (var worldDir in Directory.EnumerateDirectories(baseDir)
                         .Where(d => !Path.GetFileName(d).StartsWith('.')))
            {
                try
                {
                    var levelDat = Path.Combine(worldDir, "level.dat");
                    var info = new WorldInfo
                    {
                        Folder = Path.GetFileName(worldDir),
                        Name = Path.GetFileName(worldDir),
                        Path = worldDir,
                        IconPath = Path.Combine(worldDir, "icon.png"),
                    };
                    if (File.Exists(levelDat))
                    {
                        info.HasLevelDat = true;
                        var data = NbtIO.ReadFile(levelDat);
                        var root = data["Data"] as NbtCompound ?? data;
                        if (root.TryGetString("LevelName", out var levelName) && !string.IsNullOrWhiteSpace(levelName))
                            info.Name = levelName;
                        if (root.TryGetString("Version", out var ver)) info.Version = ver;
                        if (root["Version"] is NbtCompound vc && vc.TryGetString("Name", out var vn)) info.Version = vn;
                        if (root.TryGetInt("GameType", out var gt)) info.GameMode = GameModeName(gt);
                        if (root.TryGetByte("Difficulty", out var diff) && diff < Difficulties.Length) info.Difficulty = Difficulties[diff];
                        info.AllowCommands = root.TryGetByte("allowCommands", out var ac) && ac != 0;
                        info.Hardcore = root.TryGetByte("hardcore", out var hc) && hc != 0;
                        if (root.TryGetLong("LastPlayed", out var lpTs)) info.LastPlayedUnix = lpTs;
                        if (TryReadSeed(root, out var seed)) info.Seed = seed;
                        if (root["Data"] is null && info.Version is null && root.TryGetString("LevelName", out _)) { }
                    }
                    info.SizeBytes = DirSize(worldDir);
                    result.Add(info);
                }
                catch (Exception ex)
                {
                    Log.Warn("World", $"读取世界 {worldDir} 失败：{ex.Message}");
                }
            }
        }
        return result.OrderByDescending(w => w.LastPlayed).ToList();
    }

    private static WorldInfo WorldFromNative(JsonElement w)
    {
        string S(string k) => w.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string? SN(string k) => w.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long L(string k) => w.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        bool B(string k) => w.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        var folder = S("folder");
        var path = S("path");
        var name = S("name");
        return new WorldInfo
        {
            Folder = folder,
            Name = string.IsNullOrWhiteSpace(name) ? folder : name,
            Path = path,
            Version = SN("version"),
            GameMode = SN("gameMode"),
            Difficulty = SN("difficulty"),
            AllowCommands = B("allowCommands"),
            Seed = L("seed"),
            LastPlayedUnix = L("lastPlayedUnix"),
            Hardcore = B("hardcore"),
            SizeBytes = L("sizeBytes"),
            HasLevelDat = B("hasLevelDat"),
            IconPath = S("iconPath"),
        };
    }

    private static bool TryReadSeed(NbtCompound root, out long seed)
    {
        seed = 0;
        if (root["WorldGenSettings"] is NbtCompound wgs && wgs.TryGetLong("seed", out var s1)) { seed = s1; return true; }
        if (root["generatorSettings"] is NbtString gs)
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(gs.Value);
                if (node?["seed"] is System.Text.Json.Nodes.JsonValue v)
                {
                    if (v.TryGetValue<long>(out var l)) { seed = l; return true; }
                    if (long.TryParse(v.ToJsonString().Trim('"'), out var l2)) { seed = l2; return true; }
                }
            }
            catch { }
        }
        if (root.TryGetLong("RandomSeed", out var r)) { seed = r; return true; }
        return false;
    }

    private static long DirSize(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }); }
        catch { return 0; }
    }

    public static string GameModeName(int id) => id switch { 0 => "生存", 1 => "创造", 2 => "冒险", 3 => "旁观", _ => "生存" };
    public static int GameModeId(string name) => name switch { "创造" => 1, "冒险" => 2, "旁观" => 3, _ => 0 };

    // ------------------------------------------------------------- 设置读写

    public WorldSettings ReadSettings(string worldDir)
    {
        var levelDat = Path.Combine(worldDir, "level.dat");
        var settings = new WorldSettings { Path = worldDir, Folder = Path.GetFileName(worldDir), Name = Path.GetFileName(worldDir) };
        if (!File.Exists(levelDat)) return settings;
        var data = NbtIO.ReadFile(levelDat);
        var root = data["Data"] as NbtCompound ?? data;

        if (root.TryGetString("LevelName", out var levelName)) settings.Name = levelName;
        if (root.TryGetInt("GameType", out var gt)) settings.GameMode = GameModeName(gt);
        if (root.TryGetInt("Difficulty", out var diff) && diff < Difficulties.Length) settings.Difficulty = Difficulties[diff];
        settings.AllowCommands = root.TryGetByte("allowCommands", out var ac) && ac != 0;
        if (TryReadSeed(root, out var seed)) settings.Seed = seed;
        if (root["Data"] is NbtCompound p && p.TryGetInt("playerGameType", out var pgt)) settings.PlayerGameMode = GameModeName(pgt);
        settings.HasPlayerData = root["Player"] is NbtCompound;
        return settings;
    }

    public void SaveSettings(WorldSettings settings)
    {
        var levelDat = Path.Combine(settings.Path, "level.dat");
        if (!File.Exists(levelDat)) throw new FileNotFoundException("找不到 level.dat");
        IoEx.BackupFile(levelDat);

        var data = NbtIO.ReadFile(levelDat);
        var root = data["Data"] as NbtCompound ?? data;

        root.SetString("LevelName", settings.Name);
        root.SetInt("GameType", GameModeId(settings.GameMode ?? "生存"));
        root.SetByte("Difficulty", (byte)Math.Max(0, Array.IndexOf(Difficulties, settings.Difficulty ?? "普通")));
        root.SetByte("allowCommands", settings.AllowCommands ? (byte)1 : (byte)0);

        // 种子：新版本在 WorldGenSettings 里，旧版本在 generatorSettings
        if (root["WorldGenSettings"] is NbtCompound wgs)
            wgs.SetLong("seed", settings.Seed);
        else if (root["generatorSettings"] is NbtString gs)
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(gs.Value) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    node["seed"] = settings.Seed;
                    root.SetString("generatorSettings", node.ToJsonString());
                }
            }
            catch { }
        }
        else root.SetLong("RandomSeed", settings.Seed);

        // 玩家进入后的游戏模式，确保立即生效
        if (root["Player"] is NbtCompound player)
            player.SetInt("playerGameType", GameModeId(settings.GameMode ?? "生存"));

        NbtIO.WriteFile(levelDat, data, gzip: true);
        Log.Info("World", $"已保存世界设置 {settings.Name}");
    }

    public bool RestoreBackup(WorldSettings settings)
    {
        var levelDat = Path.Combine(settings.Path, "level.dat");
        var backup = levelDat + ".bak";
        if (!File.Exists(backup)) return false;
        File.Copy(backup, levelDat, true);
        Log.Info("World", $"已从备份还原 {settings.Name}");
        return true;
    }

    public static void DeleteWorld(string worldDir) => IoEx.MoveToRecycleBin(worldDir);

    public static string CopyWorld(string worldDir)
    {
        var dest = IoEx.UniquePath(worldDir);
        CopyDir(worldDir, dest);
        return dest;
    }

    private static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
        foreach (var d in Directory.EnumerateDirectories(src)) CopyDir(d, Path.Combine(dest, Path.GetFileName(d)));
    }
}

/// <summary>
/// 世界备份：把整个存档目录压成 zip 放到 saves/.qc-backups 下。
/// 还原前会先把当前存档再备份一次，压坏了也能退回去。
/// </summary>
public static class WorldBackups
{
    public static string Folder(string worldDir) =>
        Path.Combine(Path.GetDirectoryName(worldDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!, ".qc-backups");

    public static string Create(string worldDir, string? suffix = null)
    {
        var name = Path.GetFileName(worldDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var dir = Folder(worldDir);
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var file = Path.Combine(dir, $"{name}-{stamp}{(string.IsNullOrEmpty(suffix) ? "" : "-" + suffix)}.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(worldDir, file,
            System.IO.Compression.CompressionLevel.Optimal, false);
        return file;
    }

    public static List<FileInfo> List(string worldDir)
    {
        try
        {
            var dir = Folder(worldDir);
            if (!Directory.Exists(dir)) return new List<FileInfo>();
            return Directory.EnumerateFiles(dir, "*.zip")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .ToList();
        }
        catch { return new List<FileInfo>(); }
    }

    /// <summary>还原：先把当前存档备份成「-还原前」，“移开 → 解压 → 删临时”，失败自动退回。</summary>
    public static void Restore(string zipPath, string worldDir)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException("备份文件不存在", zipPath);
        if (!Directory.Exists(worldDir)) throw new DirectoryNotFoundException("存档目录不存在：" + worldDir);

        Create(worldDir, "还原前");
        var temp = worldDir + ".restoring-" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            Directory.Move(worldDir, temp);
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, worldDir);
            try { Directory.Delete(temp, true); } catch { }
        }
        catch
        {
            try
            {
                if (Directory.Exists(worldDir)) Directory.Delete(worldDir, true);
                if (Directory.Exists(temp)) Directory.Move(temp, worldDir);
            }
            catch { }
            throw;
        }
    }
}

public sealed class WorldSettings
{
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GameMode { get; set; } = "生存";
    public string? Difficulty { get; set; } = "普通";
    public bool AllowCommands { get; set; }
    public long Seed { get; set; }
    public string? PlayerGameMode { get; set; }
    public bool HasPlayerData { get; set; }
}

// ---------------------------------------------------------------- 服务器列表（servers.dat）

public sealed class ServerListEntry
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool AcceptTextures { get; set; }
    public override string ToString() => Name;
}

public static class ServerListReader
{
    public static List<ServerListEntry> Read(McInstance instance)
    {
        var candidates = new[]
        {
            Path.Combine(instance.ContentRoot, "servers.dat"),
            Path.Combine(instance.GameDir, "servers.dat"),
        };
        foreach (var file in candidates)
        {
            if (!File.Exists(file)) continue;
            // 优先 Rust 原生核心（breeze_read_servers）解析 servers.dat；失败或不可用时回退下面的 C# NBT 解析。
            if (BreezeCore.TryReadServers(file) is { } nsv && nsv.TryGetProperty("ok", out var nok) && nok.ValueKind == JsonValueKind.True &&
                nsv.TryGetProperty("servers", out var nlist) && nlist.ValueKind == JsonValueKind.Array)
            {
                var fromNative = new List<ServerListEntry>();
                foreach (var s in nlist.EnumerateArray())
                {
                    string GS(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    fromNative.Add(new ServerListEntry
                    {
                        Name = GS("name"),
                        Ip = GS("ip"),
                        Icon = GS("icon"),
                        AcceptTextures = s.TryGetProperty("acceptTextures", out var at) && at.ValueKind == JsonValueKind.True,
                    });
                }
                return fromNative;
            }
            try
            {
                var list = new List<ServerListEntry>();
                var data = NbtIO.ReadFile(file);
                if (data["servers"] is not NbtList servers) return list;
                foreach (var item in servers.Items)
                {
                    if (item is not NbtCompound c) continue;
                    var entry = new ServerListEntry();
                    if (c.TryGetString("name", out var name)) entry.Name = name;
                    if (c.TryGetString("ip", out var ip)) entry.Ip = ip;
                    if (c.TryGetString("icon", out var icon)) entry.Icon = icon;
                    if (c.TryGetByte("acceptTextures", out var at)) entry.AcceptTextures = at != 0;
                    list.Add(entry);
                }
                return list;
            }
            catch (Exception ex)
            {
                Log.Warn("Servers", $"读取 servers.dat 失败：{ex.Message}");
            }
        }
        return new List<ServerListEntry>();
    }

    public static void Write(McInstance instance, List<ServerListEntry> servers)
    {
        var file = Path.Combine(instance.ContentRoot, "servers.dat");
        var root = new NbtCompound();
        var list = root.EnsureList("servers");
        foreach (var s in servers)
        {
            var c = new NbtCompound { Name = "" };
            c.SetString("name", s.Name);
            c.SetString("ip", s.Ip);
            c.SetByte("acceptTextures", (byte)(s.AcceptTextures ? 1 : 0));
            list.Items.Add(c);
        }
        NbtIO.WriteFile(file, root, gzip: false);
    }
}
