using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Quartzcraft.Core;

namespace Quartzcraft.Services.World;

/// <summary>
/// 一个世界的区块总表 + 区块级编辑。
///
/// 这一层的定位是「MCA Selector 的读写内核」：把 region 目录读成一张
/// 坐标 → 区块摘要的表，支持按区块删除 / 保留 / 复制粘贴，并且带一键撤销。
///
/// 首次扫描要解压并解析每个区块的 NBT，几万个区块会慢到没法用，
/// 所以结果按 region 文件缓存（文件名带长度 + 修改时间，文件一变缓存自动失效）。
/// 第二次打开同一个世界基本是秒开。
/// </summary>
public sealed class ChunkMap
{
    private const string CacheMagic = "QCC1";

    public string RegionDir { get; }
    /// <summary>缓存键：世界路径 + 维度，避免不同存档互相污染。</summary>
    private readonly string _cacheDir;

    private readonly Dictionary<(int X, int Z), RegionFile> _regions = new();
    private readonly Dictionary<(int X, int Z), ChunkSnapshot> _chunks = new();
    private readonly List<Dictionary<string, byte[]?>> _undo = new();

    /// <summary>解析失败 / 不支持而被跳过的区块数（界面照实提示，别假装全读到了）。</summary>
    public int SkippedChunks { get; private set; }

    public IReadOnlyDictionary<(int X, int Z), ChunkSnapshot> Chunks => _chunks;
    public int ChunkCount => _chunks.Count;
    public int RegionCount => _regions.Count;
    public bool CanUndo => _undo.Count > 0;
    public int UndoDepth => _undo.Count;

    private ChunkMap(string regionDir)
    {
        RegionDir = regionDir;
        var key = HashPath(Path.GetFullPath(regionDir));
        _cacheDir = Path.Combine(Paths.CacheDir, "chunkmap", key);
    }

    public static string DimRegionDir(string worldDir, int dim) => dim switch
    {
        -1 => Path.Combine(worldDir, "DIM-1", "region"),
        1 => Path.Combine(worldDir, "DIM1", "region"),
        _ => Path.Combine(worldDir, "region"),
    };

    /// <summary>
    /// 扫描整个维度。progress 回调给界面显示「正在解析第 n / m 个区域」。
    /// </summary>
    public static ChunkMap Load(string regionDir, Action<int, int>? progress = null)
    {
        var map = new ChunkMap(regionDir);
        map.Scan(progress);
        return map;
    }

    public void Scan(Action<int, int>? progress = null)
    {
        _chunks.Clear();
        _regions.Clear();
        SkippedChunks = 0;

        if (!Directory.Exists(RegionDir)) return;

        var files = Directory.GetFiles(RegionDir, "r.*.mca");
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(_cacheDir);
        PurgeStaleCaches(files);

        for (var i = 0; i < files.Length; i++)
        {
            var path = files[i];
            progress?.Invoke(i + 1, files.Length);
            var region = RegionFile.Open(path);
            if (region is null) continue;
            _regions[(region.RegionX, region.RegionZ)] = region;

            var cached = TryReadCache(path, region);
            if (cached is not null)
            {
                foreach (var snapshot in cached)
                    _chunks[(snapshot.X, snapshot.Z)] = snapshot;
                continue;
            }

            var list = new List<ChunkSnapshot>();
            foreach (var index in region.Indices)
            {
                var localX = index & 31;
                var localZ = index >> 5;
                var chunkX = (region.RegionX << 5) + localX;
                var chunkZ = (region.RegionZ << 5) + localZ;

                var nbt = region.ReadNbt(index);
                if (nbt is null)
                {
                    SkippedChunks++;
                    continue;
                }

                try
                {
                    var snapshot = ChunkSnapshot.Parse(nbt, chunkX, chunkZ);
                    list.Add(snapshot);
                }
                catch
                {
                    // 单个区块解析失败不该让整张地图消失
                    SkippedChunks++;
                }
            }

            foreach (var snapshot in list)
                _chunks[(snapshot.X, snapshot.Z)] = snapshot;
            WriteCache(path, list);
        }
    }

    // ------------------------------------------------------------------ 编辑

    /// <summary>删除区块：下次进游戏这些区块会按种子重新生成。</summary>
    public EditResult DeleteChunks(IReadOnlyCollection<(int X, int Z)> chunks) => Apply(chunks);

    /// <summary>只保留给定区块，其余全部删除。</summary>
    public EditResult KeepOnly(IReadOnlyCollection<(int X, int Z)> keep)
    {
        var keepSet = new HashSet<(int X, int Z)>(keep);
        var remove = _chunks.Keys.Where(k => !keepSet.Contains(k)).ToList();
        return Apply(remove);
    }

    private EditResult Apply(IReadOnlyCollection<(int X, int Z)> targets)
    {
        if (targets.Count == 0) return new EditResult(0, 0, "没有选中任何区块");

        // 先分组到 region，同时做一次「能不能写」的预检：
        // 只要有一个 region 含外部 .mcc，就整批拒绝，避免写一半留下不一致的存档。
        var byRegion = new Dictionary<(int X, int Z), List<(int X, int Z)>>();
        foreach (var chunk in targets)
        {
            var key = (chunk.X >> 5, chunk.Z >> 5);
            if (!byRegion.TryGetValue(key, out var list)) byRegion[key] = list = new List<(int X, int Z)>();
            list.Add(chunk);
        }

        foreach (var key in byRegion.Keys)
        {
            if (!_regions.TryGetValue(key, out var region))
                return new EditResult(0, 0, "对应区域文件不在内存里，请先刷新");
            if (region.HasExternalChunks)
                return new EditResult(0, 0, $"{Path.GetFileName(region.FilePath)} 含外部 .mcc 区块，为安全起见不写入");
        }

        // 撤销点：整份 region 文件的原始字节。比记「改动差分」简单，而且还原是精确的。
        var snapshot = new Dictionary<string, byte[]?>();
        foreach (var key in byRegion.Keys)
        {
            var path = _regions[key].FilePath;
            try { snapshot[path] = File.ReadAllBytes(path); }
            catch (Exception ex)
            {
                return new EditResult(0, 0, $"读取 {Path.GetFileName(path)} 失败：{ex.Message}");
            }
        }

        var removed = 0;
        var regionsTouched = 0;
        try
        {
            foreach (var (key, chunks) in byRegion)
            {
                var region = _regions[key];
                var before = region.ChunkCount;
                foreach (var chunk in chunks)
                    region.Remove(RegionFile.IndexOf(chunk.X, chunk.Z));
                if (region.ChunkCount == before) continue;
                region.Save();
                regionsTouched++;
                removed += before - region.ChunkCount;
            }
        }
        catch (Exception ex)
        {
            // 写失败：把已经改过的文件还原回去，保证存档不处于「半改」状态
            foreach (var (path, bytes) in snapshot)
            {
                try
                {
                    if (bytes is null) File.Delete(path);
                    else File.WriteAllBytes(path, bytes);
                }
                catch (Exception restoreEx)
                {
                    Log.Error("ChunkEdit", $"还原 {Path.GetFileName(path)} 失败：{restoreEx.Message}");
                }
            }
            return new EditResult(0, 0, "写入失败，已回滚：" + ex.Message);
        }

        _undo.Add(snapshot);

        // 内存模型同步：删掉的就从表里去掉，不用整盘重扫
        foreach (var chunk in targets)
            _chunks.Remove(chunk);

        return new EditResult(removed, regionsTouched, null);
    }

    /// <summary>撤销上一次编辑：把当时保存的文件字节写回去。</summary>
    public string? Undo()
    {
        if (_undo.Count == 0) return "没有可撤销的操作";
        var snapshot = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);

        var failed = new List<string>();
        foreach (var (path, bytes) in snapshot)
        {
            try
            {
                if (bytes is null) File.Delete(path);
                else File.WriteAllBytes(path, bytes);
            }
            catch (Exception ex)
            {
                failed.Add($"{Path.GetFileName(path)}：{ex.Message}");
            }
        }

        Scan();
        return failed.Count == 0 ? null : "部分文件还原失败：" + string.Join("；", failed);
    }

    // ------------------------------------------------------------------ 缓存

    private string CachePathFor(string regionPath)
    {
        var info = new FileInfo(regionPath);
        return Path.Combine(_cacheDir, $"{Path.GetFileNameWithoutExtension(regionPath)}.{info.Length}.{info.LastWriteTimeUtc.Ticks}.qcc");
    }

    private void PurgeStaleCaches(string[] regionFiles)
    {
        try
        {
            var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in regionFiles) alive.Add(CachePathFor(f));
            foreach (var file in Directory.GetFiles(_cacheDir, "*.qcc"))
            {
                if (alive.Contains(file)) continue;
                try { File.Delete(file); } catch { /* 删不掉就留着，下次再试 */ }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ChunkMap", "清理旧缓存失败：" + ex.Message);
        }
    }

    private List<ChunkSnapshot>? TryReadCache(string regionPath, RegionFile region)
    {
        var path = CachePathFor(regionPath);
        if (!File.Exists(path)) return null;

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(ms, Encoding.UTF8);

            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != CacheMagic) return null;
            var stringCount = reader.ReadInt32();
            if (stringCount < 0 || stringCount > 4096) return null;
            var table = new string[stringCount];
            for (var i = 0; i < stringCount; i++)
            {
                var len = reader.ReadByte();
                table[i] = Encoding.UTF8.GetString(reader.ReadBytes(len));
            }

            var count = reader.ReadInt32();
            // 一个 region 最多 1024 个区块，超出说明缓存文件被改过
            if (count < 0 || count > 1024) return null;

            var list = new List<ChunkSnapshot>(count);
            for (var i = 0; i < count; i++)
            {
                var x = reader.ReadInt32();
                var z = reader.ReadInt32();
                var argb = reader.ReadUInt32();
                var inhabited = reader.ReadInt64();
                var lastUpdate = reader.ReadInt64();
                var blockIndex = reader.ReadInt32();
                var flags = reader.ReadByte();

                list.Add(new ChunkSnapshot
                {
                    X = x,
                    Z = z,
                    SurfaceArgb = argb,
                    InhabitedTime = inhabited,
                    LastUpdate = lastUpdate,
                    SurfaceBlock = blockIndex >= 0 && blockIndex < table.Length ? table[blockIndex] : "",
                    // 0 = 完整生成，1 = 未完成（只存这一位，地图上只区分「能不能用」）
                    Status = (flags & 1) != 0 ? "minecraft:full" : "minecraft:partial",
                });
            }
            return list;
        }
        catch (Exception ex)
        {
            Log.Warn("ChunkMap", $"读取区块缓存 {Path.GetFileName(path)} 失败：{ex.Message}");
            return null;
        }
    }

    private void WriteCache(string regionPath, List<ChunkSnapshot> chunks)
    {
        try
        {
            var table = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);

            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Encoding.UTF8);

            writer.Write(Encoding.ASCII.GetBytes(CacheMagic));

            // 先占位，字符串表写完再回填数量
            var tableCountPos = ms.Position;
            writer.Write(0);
            var tableCount = 0;
            foreach (var chunk in chunks)
            {
                var name = chunk.SurfaceBlock;
                if (string.IsNullOrEmpty(name) || index.ContainsKey(name)) continue;
                var utf8 = Encoding.UTF8.GetBytes(name);
                // 方块名不会长到 255 字节；真超了说明数据不对，直接不放进表里，
                // 否则「写进表」和「写进文件」会错位，整份缓存都读不回来。
                if (utf8.Length > 255) continue;
                index[name] = table.Count;
                table.Add(name);
                writer.Write((byte)utf8.Length);
                writer.Write(utf8);
                tableCount++;
            }

            writer.Write(chunks.Count);
            foreach (var chunk in chunks)
            {
                writer.Write(chunk.X);
                writer.Write(chunk.Z);
                writer.Write(chunk.SurfaceArgb);
                writer.Write(chunk.InhabitedTime);
                writer.Write(chunk.LastUpdate);
                writer.Write(index.TryGetValue(chunk.SurfaceBlock, out var bi) ? bi : -1);
                writer.Write((byte)(chunk.IsFull ? 1 : 0));
            }

            var end = ms.Position;
            ms.Position = tableCountPos;
            writer.Write(tableCount);
            ms.Position = end;

            File.WriteAllBytes(CachePathFor(regionPath), ms.ToArray());
        }
        catch (Exception ex)
        {
            // 缓存写不进去只是下次慢一点，不能影响地图本身
            Log.Warn("ChunkMap", "写区块缓存失败：" + ex.Message);
        }
    }

    private static string HashPath(string path)
    {
        // FNV-1a：稳定、不依赖 GetHashCode（后者每次进程都可能不同）
        var hash = 2166136261u;
        foreach (var c in path.ToLowerInvariant())
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return hash.ToString("x8");
    }
}

public readonly record struct EditResult(int Removed, int RegionsTouched, string? Error)
{
    public bool Ok => Error is null;
}
