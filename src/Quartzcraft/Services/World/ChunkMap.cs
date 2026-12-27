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
/// 坐标 → 区块摘要的表，支持按区块重新生成 / 复制 / 剪切 / 粘贴（可限定 Y 段），
/// 每次写盘前把受影响的 .mca 备份到存档目录下，并且带一键撤销。
///
/// 首次扫描要解压并解析每个区块的 NBT，几万个区块会慢到没法用，
/// 所以结果按 region 文件缓存（文件名带长度 + 修改时间，文件一变缓存自动失效）。
/// 第二次打开同一个世界基本是秒开。
/// </summary>
public sealed class ChunkMap
{
    // QCC4：缓存里补全生成状态原文 / DataVersion / 实体数量 / 方块实体数量（QCC3 只存了 full/partial 一位，
    // 命中缓存后摘要里的 status 会被压成 minecraft:partial、实体数归零 —— 撤销 / 二次打开后与真实区块对不上）。
    private const string CacheMagic = "QCC4";

    /// <summary>一次复制最多读进内存的原始 NBT 字节数，防止误选超大区域把内存吃光。</summary>
    private const long MaxClipboardBytes = 512L * 1024 * 1024;

    public string RegionDir { get; }

    /// <summary>存档根目录（level.dat 所在目录）。备份按「存档/backups/时间戳/维度/」落盘。</summary>
    public string WorldDir { get; }

    /// <summary>最近一次写入前的备份目录；没有备份时为 null。</summary>
    public string? LastBackupDir { get; private set; }

    /// <summary>缓存键：世界路径 + 维度，避免不同存档互相污染。</summary>
    private readonly string _cacheDir;

    private readonly Dictionary<(int X, int Z), RegionFile> _regions = new();
    private readonly Dictionary<(int X, int Z), ChunkSnapshot> _chunks = new();
    private readonly List<Dictionary<string, byte[]?>> _undo = new();
    private readonly Dictionary<(int X, int Z), ChunkTools.Facts> _facts = new();

    /// <summary>解析失败 / 不支持而被跳过的区块数（界面照实提示，别假装全读到了）。</summary>
    public int SkippedChunks { get; private set; }

    public IReadOnlyDictionary<(int X, int Z), ChunkSnapshot> Chunks => _chunks;
    public int ChunkCount => _chunks.Count;
    public int RegionCount => _regions.Count;
    public bool CanUndo => _undo.Count > 0;
    public int UndoDepth => _undo.Count;

    private ChunkMap(string regionDir, string? worldDir)
    {
        RegionDir = regionDir;
        WorldDir = string.IsNullOrEmpty(worldDir) ? GuessWorldDir(regionDir) : Path.GetFullPath(worldDir);
        var key = HashPath(Path.GetFullPath(regionDir));
        _cacheDir = Path.Combine(Paths.CacheDir, "chunkmap", key);
    }

    /// <summary>
    /// 没传存档根目录时，从 region 路径反推：
    /// 主世界是 &lt;world&gt;/region，下界/末地是 &lt;world&gt;/DIM-1|DIM1/region。
    /// </summary>
    private static string GuessWorldDir(string regionDir)
    {
        try
        {
            var full = Path.GetFullPath(regionDir);
            var parent = Directory.GetParent(full);
            if (parent is null) return full;
            if (parent.Name is "DIM-1" or "DIM1" or "dim-1" or "dim1")
                return parent.Parent?.FullName ?? full;
            return parent.FullName;
        }
        catch
        {
            return regionDir;
        }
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
        => Load(regionDir, null, progress);

    /// <summary>
    /// 扫描整个维度，并记住存档根目录（写档前备份要用）。
    /// worldDir 传 null 时自动从 regionDir 反推。
    /// </summary>
    public static ChunkMap Load(string regionDir, string? worldDir, Action<int, int>? progress = null)
    {
        var map = new ChunkMap(regionDir, worldDir);
        map.Scan(progress);
        return map;
    }

    public void Scan(Action<int, int>? progress = null)
    {
        _facts.Clear();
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

        var backupDir = BackupRegions(byRegion.Keys, out var backupError);
        if (backupDir is null) return new EditResult(0, 0, backupError);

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

        return new EditResult(removed, regionsTouched, null, backupDir);
    }

    // ------------------------------------------------------------------ 真实区块编辑（Y 段 / 剪贴板）

    /// <summary>
    /// 重新生成：删掉选中区块，下次进游戏按种子重新生成。
    /// Y 段不是整列（-64..319）时，只把范围内的 section 清成空气，范围外原样保留。
    /// 写盘前一定会先备份受影响的 .mca，备份失败就不写。
    /// </summary>
    public EditResult Regenerate(IReadOnlyCollection<(int X, int Z)> chunks, int yMin, int yMax)
    {
        var targets = Existing(chunks);
        if (targets.Count == 0) return new EditResult(0, 0, "选区里没有已生成的区块");

        var byRegion = GroupByRegion(targets);
        foreach (var key in byRegion.Keys)
        {
            if (!_regions.ContainsKey(key))
                return new EditResult(0, 0, "对应区域文件不在内存里，请先刷新");
        }

        var snapshot = PrepareWrite(byRegion.Keys, out var backupDir, out var error);
        if (snapshot is null) return new EditResult(0, 0, error);

        var full = ChunkNbt.CoversFullHeight(yMin, yMax);
        var removed = new List<(int X, int Z)>();
        var refreshed = new List<(int X, int Z)>();

        try
        {
            foreach (var (key, list) in byRegion)
            {
                var region = _regions[key];
                foreach (var chunk in list)
                {
                    var index = RegionFile.IndexOf(chunk.X, chunk.Z);
                    if (!region.HasChunk(index)) continue;

                    if (full)
                    {
                        if (region.Remove(index)) removed.Add(chunk);
                    }
                    else
                    {
                        var nbt = region.ReadNbt(index);
                        if (nbt is null)
                        {
                            SkippedChunks++;
                            continue;
                        }
                        region.PutNbt(index, ChunkNbt.ClearSections(nbt, yMin, yMax), region.TimestampOf(index));
                        refreshed.Add(chunk);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RestoreSnapshot(snapshot);
            try { Scan(); } catch { /* 回滚后刷新失败也不能吞掉原始错误 */ }
            return new EditResult(0, 0, "重新生成失败，已回滚：" + ex.Message, backupDir);
        }

        return CommitEdit(byRegion.Keys, snapshot, backupDir, removed, refreshed);
    }

    /// <summary>把选中区块的真实 NBT 读进内存剪贴板（只读，不改存档）。</summary>
    public ChunkClipboard CopyChunks(IReadOnlyCollection<(int X, int Z)> chunks, int yMin, int yMax,
        string sourceLabel = "")
    {
        var targets = Existing(chunks);
        if (targets.Count == 0)
            return new ChunkClipboard { Error = "选区里没有已生成的区块" };

        var minX = targets.Min(c => c.X);
        var minZ = targets.Min(c => c.Z);
        var maxX = targets.Max(c => c.X);
        var maxZ = targets.Max(c => c.Z);
        var (alignedMin, alignedMax) = ChunkNbt.Align(yMin, yMax);
        var full = ChunkNbt.CoversFullHeight(yMin, yMax);

        var result = new Dictionary<(int DX, int DZ), byte[]>();
        long bytes = 0;
        var skipped = 0;

        foreach (var chunk in targets)
        {
            var key = (chunk.X >> 5, chunk.Z >> 5);
            if (!_regions.TryGetValue(key, out var region)) { skipped++; continue; }
            var index = RegionFile.IndexOf(chunk.X, chunk.Z);
            var nbt = region.ReadNbt(index);
            if (nbt is null) { skipped++; continue; }

            var data = full ? nbt : ChunkNbt.Slice(nbt, alignedMin, alignedMax);
            bytes += data.Length;
            if (bytes > MaxClipboardBytes)
            {
                return new ChunkClipboard
                {
                    Error = $"选区太大：剪贴板超过 {MaxClipboardBytes / (1024 * 1024)} MB，请缩小范围",
                };
            }

            result[(chunk.X - minX, chunk.Z - minZ)] = data;
        }

        if (result.Count == 0)
            return new ChunkClipboard { Error = "选区里的区块都读取失败，没有可复制的内容" };

        if (skipped > 0) SkippedChunks += skipped;
        return new ChunkClipboard
        {
            MinChunkX = minX,
            MinChunkZ = minZ,
            SizeX = maxX - minX + 1,
            SizeZ = maxZ - minZ + 1,
            YMin = alignedMin,
            YMax = alignedMax,
            FullHeight = full,
            SourceLabel = sourceLabel,
            Chunks = result,
        };
    }

    /// <summary>
    /// 粘贴：以目标区块为左上角，把剪贴板里的区块写回去。
    /// 整列剪贴板整块覆盖；部分 Y 段剪贴板只替换目标区块对应 section，其余方块不动。
    /// </summary>
    public EditResult Paste(ChunkClipboard clipboard, int targetChunkX, int targetChunkZ, string transform = "none")
    {
        if (!clipboard.Ok) return new EditResult(0, 0, clipboard.Error ?? "剪贴板是空的");

        // 旋转 / 镜像：先把剪贴板里的区块 NBT 变换好（不修改内存里的原始剪贴板，每次粘贴可选用不同变换）
        var mode = (transform ?? "none").Trim().ToLowerInvariant();
        if (mode.Length > 0 && mode != "none")
        {
            try { clipboard = ChunkNbt.TransformClipboard(clipboard, mode); }
            catch (Exception ex) { return new EditResult(0, 0, "粘贴变换失败：" + ex.Message); }
        }

        var slots = new List<((int X, int Z) Target, (int DX, int DZ) Relative)>();
        var regionKeys = new HashSet<(int X, int Z)>();
        foreach (var (relative, _) in clipboard.Chunks)
        {
            var x = targetChunkX + relative.DX;
            var z = targetChunkZ + relative.DZ;
            slots.Add(((x, z), relative));
            regionKeys.Add((x >> 5, z >> 5));
        }

        foreach (var key in regionKeys)
        {
            if (!EnsureRegion(key, out var ensureError))
                return new EditResult(0, 0, ensureError);
        }

        var snapshot = PrepareWrite(regionKeys, out var backupDir, out var error);
        if (snapshot is null) return new EditResult(0, 0, error);

        var refreshed = new List<(int X, int Z)>();
        var stamp = UnixNow();
        try
        {
            foreach (var (target, relative) in slots)
            {
                var region = _regions[(target.X >> 5, target.Z >> 5)];
                var index = RegionFile.IndexOf(target.X, target.Z);
                var source = clipboard.Chunks[relative];

                byte[] merged;
                if (clipboard.FullHeight)
                {
                    merged = ChunkNbt.WithPosition(source, target.X, target.Z);
                }
                else
                {
                    var destination = region.HasChunk(index) ? region.ReadNbt(index) : null;
                    merged = ChunkNbt.Merge(destination, source, clipboard.YMin, clipboard.YMax,
                        target.X, target.Z);
                }

                region.PutNbt(index, merged, stamp);
                refreshed.Add(target);
            }
        }
        catch (Exception ex)
        {
            RestoreSnapshot(snapshot);
            try { Scan(); } catch { }
            return new EditResult(0, 0, "粘贴失败，已回滚：" + ex.Message, backupDir);
        }

        var result = CommitEdit(regionKeys, snapshot, backupDir, new List<(int X, int Z)>(), refreshed);
        return result with { Removed = refreshed.Count };
    }

    private List<(int X, int Z)> Existing(IReadOnlyCollection<(int X, int Z)> chunks) =>
        chunks.Distinct().Where(c => _chunks.ContainsKey(c)).ToList();

    // ------------------------------------------------------------------ 原始 NBT 读写（筛选 / 字段修改用）

    /// <summary>读取指定区块的原始 NBT（未压缩）；不存在或读取失败返回 null。</summary>
    public byte[]? ReadNbt(int chunkX, int chunkZ)
    {
        var key = (chunkX >> 5, chunkZ >> 5);
        if (!_regions.TryGetValue(key, out var region)) return null;
        var index = RegionFile.IndexOf(chunkX, chunkZ);
        // 负坐标的区块可能属于还没有加载进 _regions 的区域文件（只在扫描时打开存在的）
        if (!region.HasChunk(index)) return null;
        return region.ReadNbt(index);
    }

    /// <summary>区块统计信息（带缓存；Scan / 任何写操作后缓存失效）。</summary>
    public ChunkTools.Facts? FactsOf((int X, int Z) chunk)
    {
        if (_facts.TryGetValue(chunk, out var f)) return f;
        var nbt = ReadNbt(chunk.X, chunk.Z);
        if (nbt is null) return null;
        try
        {
            f = ChunkTools.Extract(nbt);
            _facts[chunk] = f;
            return f;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 对选中区块逐一应用 NBT 变换并写回：写前备份、出错回滚、可撤销（与其它编辑共用同一套保护）。
    /// transform 返回 null 表示这个区块不需要改动。返回的 EditResult.Removed 是实际改动的区块数。
    /// </summary>
    public EditResult Transform(IReadOnlyCollection<(int X, int Z)> chunks,
        Func<int, int, byte[]?, byte[]?> transform)
    {
        var targets = Existing(chunks);
        if (targets.Count == 0) return new EditResult(0, 0, "选区里没有已生成的区块");

        var byRegion = GroupByRegion(targets);
        foreach (var key in byRegion.Keys)
        {
            if (!_regions.ContainsKey(key))
                return new EditResult(0, 0, "对应区域文件不在内存里，请先刷新");
        }

        var snapshot = PrepareWrite(byRegion.Keys, out var backupDir, out var error);
        if (snapshot is null) return new EditResult(0, 0, error);

        var refreshed = new List<(int X, int Z)>();
        var stamp = UnixNow();
        try
        {
            foreach (var (key, list) in byRegion)
            {
                var region = _regions[key];
                foreach (var chunk in list)
                {
                    var index = RegionFile.IndexOf(chunk.X, chunk.Z);
                    if (!region.HasChunk(index)) continue;
                    var nbt = region.ReadNbt(index);
                    if (nbt is null) { SkippedChunks++; continue; }
                    var updated = transform(chunk.X, chunk.Z, nbt);
                    if (updated is null) continue;
                    region.PutNbt(index, updated, stamp);
                    refreshed.Add(chunk);
                }
            }
        }
        catch (Exception ex)
        {
            RestoreSnapshot(snapshot);
            try { Scan(); } catch { }
            return new EditResult(0, 0, "字段修改失败，已回滚：" + ex.Message, backupDir);
        }

        if (refreshed.Count == 0) return new EditResult(0, 0, null, backupDir);
        var result = CommitEdit(byRegion.Keys, snapshot, backupDir, new List<(int X, int Z)>(), refreshed);
        return result with { Removed = refreshed.Count };
    }

    private Dictionary<(int X, int Z), List<(int X, int Z)>> GroupByRegion(
        IReadOnlyCollection<(int X, int Z)> chunks)
    {
        var byRegion = new Dictionary<(int X, int Z), List<(int X, int Z)>>();
        foreach (var chunk in chunks)
        {
            var key = (chunk.X >> 5, chunk.Z >> 5);
            if (!byRegion.TryGetValue(key, out var list))
                byRegion[key] = list = new List<(int X, int Z)>();
            list.Add(chunk);
        }
        return byRegion;
    }

    private bool EnsureRegion((int X, int Z) key, out string? error)
    {
        error = null;
        if (_regions.ContainsKey(key)) return true;

        var path = Path.Combine(RegionDir, $"r.{key.X}.{key.Z}.mca");
        try
        {
            Directory.CreateDirectory(RegionDir);
            if (File.Exists(path))
            {
                var opened = RegionFile.Open(path);
                if (opened is null)
                {
                    error = $"无法读取区域文件 {Path.GetFileName(path)}";
                    return false;
                }
                _regions[key] = opened;
            }
            else
            {
                _regions[key] = RegionFile.Create(path);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"创建区域文件 {Path.GetFileName(path)} 失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 写入前的统一准备：检查可写 → 保存撤销快照 → 备份 .mca。
    /// 只要备份失败就返回 null，调用方必须直接报错，不允许「没备份也写」。
    /// </summary>
    private Dictionary<string, byte[]?>? PrepareWrite(
        IEnumerable<(int X, int Z)> regionKeys, out string? backupDir, out string? error)
    {
        backupDir = null;
        error = null;
        var keys = regionKeys.Distinct().ToList();

        foreach (var key in keys)
        {
            if (!_regions.TryGetValue(key, out var region))
            {
                error = "对应区域文件不在内存里，请先刷新";
                return null;
            }
            if (region.HasExternalChunks)
            {
                error = $"{Path.GetFileName(region.FilePath)} 含外部 .mcc 区块，为安全起见不写入";
                return null;
            }
        }

        var snapshot = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            var path = _regions[key].FilePath;
            try
            {
                snapshot[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (Exception ex)
            {
                error = $"读取 {Path.GetFileName(path)} 失败：{ex.Message}";
                return null;
            }
        }

        backupDir = BackupRegions(keys, out error);
        return backupDir is null ? null : snapshot;
    }

    private string? BackupRegions(IReadOnlyCollection<(int X, int Z)> keys, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(WorldDir))
        {
            error = "无法确定存档目录，没有备份就不写入";
            return null;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var relative = Path.GetRelativePath(WorldDir, RegionDir);
        if (string.IsNullOrEmpty(relative) || relative.StartsWith("..", StringComparison.Ordinal))
            relative = Path.GetFileName(RegionDir);
        var root = Path.Combine(WorldDir, "backups", stamp);
        var targetDir = Path.Combine(root, relative);

        try
        {
            Directory.CreateDirectory(targetDir);
            foreach (var key in keys)
            {
                var path = _regions[key].FilePath;
                if (!File.Exists(path)) continue;
                var dest = Path.Combine(targetDir, Path.GetFileName(path));
                File.Copy(path, dest, overwrite: true);
                var sourceInfo = new FileInfo(path);
                var destInfo = new FileInfo(dest);
                if (!destInfo.Exists || destInfo.Length != sourceInfo.Length)
                {
                    error = $"备份 {Path.GetFileName(path)} 校验失败";
                    return null;
                }
            }
        }
        catch (Exception ex)
        {
            error = "备份失败：" + ex.Message;
            return null;
        }

        LastBackupDir = root;
        return root;
    }

    private EditResult CommitEdit(IReadOnlyCollection<(int X, int Z)> regionKeys,
        Dictionary<string, byte[]?> snapshot, string? backupDir,
        List<(int X, int Z)> removed, List<(int X, int Z)> refreshed)
    {
        var touched = 0;
        try
        {
            foreach (var key in regionKeys.Distinct())
            {
                _regions[key].Save();
                DropCachesFor(_regions[key].FilePath);
                touched++;
            }
        }
        catch (Exception ex)
        {
            RestoreSnapshot(snapshot);
            try { Scan(); } catch { }
            return new EditResult(0, 0, "写入失败，已回滚：" + ex.Message, backupDir);
        }

        _undo.Add(snapshot);
        _facts.Clear();   // 字段修改 / 方块替换后统计信息不再可信
        foreach (var chunk in removed) _chunks.Remove(chunk);
        foreach (var chunk in refreshed) RefreshChunk(chunk);

        return new EditResult(removed.Count, touched, null, backupDir);
    }

    private void RefreshChunk((int X, int Z) chunk)
    {
        var key = (chunk.X >> 5, chunk.Z >> 5);
        if (!_regions.TryGetValue(key, out var region))
        {
            _chunks.Remove(chunk);
            return;
        }

        var index = RegionFile.IndexOf(chunk.X, chunk.Z);
        if (!region.HasChunk(index))
        {
            _chunks.Remove(chunk);
            return;
        }

        var nbt = region.ReadNbt(index);
        if (nbt is null)
        {
            _chunks.Remove(chunk);
            SkippedChunks++;
            return;
        }

        try
        {
            _chunks[chunk] = ChunkSnapshot.Parse(nbt, chunk.X, chunk.Z);
        }
        catch
        {
            _chunks.Remove(chunk);
            SkippedChunks++;
        }
    }

    private void RestoreSnapshot(Dictionary<string, byte[]?> snapshot)
    {
        foreach (var (path, bytes) in snapshot)
        {
            try
            {
                if (bytes is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else
                {
                    File.WriteAllBytes(path, bytes);
                }
            }
            catch (Exception ex)
            {
                Log.Error("ChunkEdit", $"回滚 {Path.GetFileName(path)} 失败：{ex.Message}");
            }
            DropCachesFor(path);
        }
    }

    private static uint UnixNow() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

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
            DropCachesFor(path);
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

    /// <summary>
    /// 删掉某个 region 文件所有版本的缓存。文件刚被改写后调用：
    /// 缓存键只有「长度 + 修改时间」，Windows 的文件时间戳按系统时钟粒度更新，
    /// 同一刻内改写出的同长度文件会撞上旧键，读到上一种状态的摘要。
    /// </summary>
    private void DropCachesFor(string regionPath)
    {
        if (!Directory.Exists(_cacheDir)) return;
        try
        {
            var stem = Path.GetFileNameWithoutExtension(regionPath);
            foreach (var file in Directory.GetFiles(_cacheDir, stem + ".*.qcc"))
            {
                try { File.Delete(file); } catch { /* 删不掉就留着，下次再试 */ }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ChunkMap", "作废旧缓存失败：" + ex.Message);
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

            // 生成状态字符串表：QCC4 起按原文保存，不再压成 full / partial
            var statusCount = reader.ReadInt32();
            if (statusCount < 0 || statusCount > 4096) return null;
            var statuses = new string[statusCount];
            for (var i = 0; i < statusCount; i++)
            {
                var len = reader.ReadByte();
                statuses[i] = Encoding.UTF8.GetString(reader.ReadBytes(len));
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
                var statusIndex = reader.ReadInt32();
                var dataVersion = reader.ReadInt32();
                var entityCount = reader.ReadInt32();
                var blockEntityCount = reader.ReadInt32();
                _ = reader.ReadByte();   // flags：保留位（QCC3 的完整 / 未完成标记）

                list.Add(new ChunkSnapshot
                {
                    X = x,
                    Z = z,
                    SurfaceArgb = argb,
                    InhabitedTime = inhabited,
                    LastUpdate = lastUpdate,
                    SurfaceBlock = blockIndex >= 0 && blockIndex < table.Length ? table[blockIndex] : "",
                    Status = statusIndex >= 0 && statusIndex < statuses.Length ? statuses[statusIndex] : "",
                    DataVersion = dataVersion,
                    EntityCount = entityCount,
                    BlockEntityCount = blockEntityCount,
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

            // 生成状态表：按原文字符串保存（超长异常值不进表，读回时为空字符串）
            var statusTable = new List<string>();
            var statusIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var chunk in chunks)
            {
                var status = chunk.Status ?? "";
                if (statusIndex.ContainsKey(status)) continue;
                if (Encoding.UTF8.GetByteCount(status) > 255) continue;
                statusIndex[status] = statusTable.Count;
                statusTable.Add(status);
            }
            writer.Write(statusTable.Count);
            foreach (var status in statusTable)
            {
                var utf8 = Encoding.UTF8.GetBytes(status);
                writer.Write((byte)utf8.Length);
                writer.Write(utf8);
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
                writer.Write(statusIndex.TryGetValue(chunk.Status ?? "", out var si) ? si : -1);
                writer.Write(chunk.DataVersion);
                writer.Write(chunk.EntityCount);
                writer.Write(chunk.BlockEntityCount);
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

public readonly record struct EditResult(int Removed, int RegionsTouched, string? Error, string? BackupPath = null)
{
    public bool Ok => Error is null;
}
