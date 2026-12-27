using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services.World;

namespace Quartzcraft.WebShell;

/// <summary>
/// 区块编辑的 Java 引擎接入（native/java/qc-mca）：每个「维度 region 目录」一个持久 java 会话进程，
/// chunk.load / chunk.op / chunk.undo / chunk.filter / chunk.transform 优先走 Java；
/// Java 不可用（没装 Java、jar 缺失、QC_NO_MCA_JAVA=1、请求发出前会话已失联）时回退原有 C# ChunkMap 实现。
/// 两个引擎各自持有区块摘要与撤销栈，所以任何一方写盘后都会把另一方作废（下一轮从磁盘重新加载），
/// 只有 C# 手里还有未撤销的历史时优先让 C# 把撤销走完，避免历史丢失。
/// </summary>
public sealed partial class WebBridge
{
    private sealed class JavaClipboard
    {
        public string SessionKey = "";
        public JsonElement Info;
    }

    private readonly Dictionary<string, McaJavaSession> _mcaJava = new(StringComparer.OrdinalIgnoreCase);
    private JavaClipboard? _javaClip;

    private static object[] CoordPairs(IEnumerable<(int X, int Z)> chunks) => chunks.Select(c => new[] { c.X, c.Z }).ToArray();

    private static JsonElement? Prop(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string PropStr(JsonElement e, string name, string fallback = "")
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static int PropInt(JsonElement e, string name, int fallback = 0)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    private static bool PropBool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>C# ChunkMap 缓存作废（Java 写过盘后调用；之后若回退 C# 会重新扫描磁盘）。</summary>
    private void InvalidateCSharpChunkMap(string regionDir) => _chunkMaps.Remove(regionDir.ToLowerInvariant());

    private void DropJavaChunkSession(string regionDir)
    {
        var key = regionDir.ToLowerInvariant();
#pragma warning disable CA2000 // 所有权从字典转出后立即 Dispose
        if (_mcaJava.Remove(key, out var session)) { try { session.Dispose(); } catch { } }
#pragma warning restore CA2000
        if (_javaClip is not null && _javaClip.SessionKey == key) _javaClip = null;
    }

    private void DisposeJavaChunkSessions()
    {
        foreach (var kv in _mcaJava.ToArray()) { try { kv.Value.Dispose(); } catch { } }
        _mcaJava.Clear();
        _javaClip = null;
    }

    /// <summary>
    /// 取（或启动）某个 region 目录的 Java 会话。返回 (null, null) 表示这次请求请走 C#：
    /// Java 不可用，或者 C# 引擎手里还有未撤销的步骤（先让 C# 把撤销走完）。
    /// </summary>
    private async Task<(McaJavaSession? Session, JsonElement? Preloaded)> GetJavaChunkSessionAsync(string regionDir, string worldDir)
    {
        var key = regionDir.ToLowerInvariant();
        if (_mcaJava.TryGetValue(key, out var existing))
        {
            if (existing.Alive && string.Equals(existing.WorldDir, worldDir, StringComparison.OrdinalIgnoreCase)) return (existing, null);
            DropJavaChunkSession(regionDir);
        }
        if (_chunkMaps.TryGetValue(key, out var cached) && cached.CanUndo) return (null, null);
        var started = await McaJavaSession.TryStartAsync(regionDir, worldDir, _app.Java);
        if (started.Session is null) return (null, null);
        _mcaJava[key] = started.Session;
        if (_javaClip is not null && _javaClip.SessionKey == key) _javaClip = null;   // 新会话的剪贴板是空的
        return started;
    }

    // ================================================================ chunk.load

    private async Task<object?> ChunkLoadJavaAsync(string regionDir, string worldPath)
    {
        var (session, preloaded) = await GetJavaChunkSessionAsync(regionDir, worldPath);
        if (session is null) return null;
        InvalidateCSharpChunkMap(regionDir);   // Java 可能已改过盘，C# 缓存作废
        if (preloaded is { } pre && McaJavaSession.IsOk(pre)) return pre;
        try
        {
            var resp = await session.SendAsync(new Dictionary<string, object?> { ["cmd"] = "load" }, 120000);
            if (McaJavaSession.IsOk(resp)) return resp;
            Log.Warn("ChunkEdit", "Java 区块引擎 load 失败，回退 C# 引擎：" + McaJavaSession.ErrorOf(resp, "未知错误"));
        }
        catch (Exception ex) { Log.Warn("ChunkEdit", "Java 区块引擎 load 失败，回退 C# 引擎：" + ex.Message); }
        DropJavaChunkSession(regionDir);
        return null;
    }

    // ================================================================ chunk.op

    /// <summary>返回 null 表示「交给 C# 路径」（Java 不可用 / 剪贴板不在 Java 会话里 / 只读操作传输失败可安全重试）。</summary>
    private async Task<object?> ChunkOpJavaAsync(string regionDir, string worldPath, string worldFolder, string op,
        List<(int X, int Z)> chunks, JsonElement p, int yMin, int yMax)
    {
        if (op is not ("copy" or "cut" or "paste" or "regen" or "air")) return null;
        var key = regionDir.ToLowerInvariant();
        // 粘贴：剪贴板内容只在 Java 会话内存里
        if (op == "paste")
        {
            if (_javaClip is null) return null;   // 剪贴板在 C# 手里（或为空）：交给 C# 路径
            if (_javaClip.SessionKey != key)
                return new { ok = false, error = "剪贴板是在另一个维度 / 存档里复制的：区块剪贴板不能跨维度粘贴，请在当前维度重新复制" };
        }

        var req = new Dictionary<string, object?> { ["cmd"] = "op", ["op"] = op };
        int tx = 0, tz = 0;
        var transform = "none";
        if (op == "paste")
        {
            tx = Int(p, "targetX", int.MinValue);
            tz = Int(p, "targetZ", int.MinValue);
            if (tx == int.MinValue || tz == int.MinValue) return new { ok = false, error = "缺少粘贴目标坐标" };
            transform = Str(p, "transform", "none");
            req["targetX"] = tx; req["targetZ"] = tz; req["transform"] = transform;
        }
        else
        {
            req["chunks"] = CoordPairs(chunks);
            req["yMin"] = yMin; req["yMax"] = yMax;
            if (op is "copy" or "cut") req["source"] = worldFolder;
        }

        var (session, _) = await GetJavaChunkSessionAsync(regionDir, worldPath);
        if (session is null) return null;
        if (op == "paste" && (_javaClip is null || _javaClip.SessionKey != session.Key)) return null;

        JsonElement resp;
        try { resp = await session.SendAsync(req, 600000); }
        catch (McaJavaDeadException) { DropJavaChunkSession(regionDir); return null; }
        catch (Exception ex)
        {
            Log.Warn("ChunkEdit", $"Java 区块引擎执行 {op} 失败：{ex.Message}");
            DropJavaChunkSession(regionDir);
            if (op == "copy") return null;   // 只读，回退 C# 重做一次是安全的
            // 写操作：请求可能已经生效也可能没有，不再自动重放（避免重复写入）
            return new { ok = false, error = $"Java 区块引擎执行「{op}」时失联：{ex.Message}。请重新加载存档确认结果后再试。" };
        }

        if (!McaJavaSession.IsOk(resp))
            return new { ok = false, error = McaJavaSession.ErrorOf(resp, "操作失败") };

        var kind = PropStr(resp, "kind");
        switch (kind)
        {
            case "copy":
            {
                if (Prop(resp, "clipboard") is not { } clip) return new { ok = false, error = "Java 区块引擎没有返回剪贴板信息" };
                _clipboard = null;
                _javaClip = new JavaClipboard { SessionKey = session.Key, Info = clip };
                var copied = PropInt(resp, "copied");
                return new
                {
                    ok = true,
                    message = $"已复制 {copied} 个区块（Y {PropInt(clip, "yMin")}…{PropInt(clip, "yMax")}）",
                    clipboard = clip,
                    engine = "java",
                };
            }
            case "cut":
            {
                if (Prop(resp, "clipboard") is not { } clip) return new { ok = false, error = "Java 区块引擎没有返回剪贴板信息" };
                _clipboard = null;
                _javaClip = new JavaClipboard { SessionKey = session.Key, Info = clip };
                InvalidateCSharpChunkMap(regionDir);
                var copied = PropInt(resp, "copied");
                return new
                {
                    ok = true,
                    message = $"已剪切 {copied} 个区块并写入存档",
                    clipboard = clip,
                    chunks = Prop(resp, "chunks"),
                    canUndo = PropBool(resp, "canUndo"),
                    undoDepth = PropInt(resp, "undoDepth"),
                    backup = PropStr(resp, "backup"),
                    engine = "java",
                };
            }
            case "paste":
            {
                InvalidateCSharpChunkMap(regionDir);
                var pasted = PropInt(resp, "pasted");
                var tLabel = ChunkNbt.TransformLabel(transform);
                return new
                {
                    ok = true,
                    message = $"已粘贴 {pasted} 个区块到 ({tx}, {tz})" + (transform != "none" ? $"（{tLabel}）" : ""),
                    chunks = Prop(resp, "chunks"),
                    canUndo = PropBool(resp, "canUndo"),
                    undoDepth = PropInt(resp, "undoDepth"),
                    backup = PropStr(resp, "backup"),
                    engine = "java",
                };
            }
            case "regen":
            {
                InvalidateCSharpChunkMap(regionDir);
                var full = ChunkNbt.CoversFullHeight(yMin, yMax);
                var removed = PropInt(resp, "removed");
                return new
                {
                    ok = true,
                    message = full ? $"已移除 {removed} 个区块，下次进游戏会按种子重新生成" : $"已清空 {chunks.Count} 个区块的 Y {yMin}…{yMax} 段",
                    chunks = Prop(resp, "chunks"),
                    canUndo = PropBool(resp, "canUndo"),
                    undoDepth = PropInt(resp, "undoDepth"),
                    backup = PropStr(resp, "backup"),
                    engine = "java",
                };
            }
            case "air":
            {
                InvalidateCSharpChunkMap(regionDir);
                var airMin = Math.Min(yMin, yMax);
                var airMax = Math.Max(yMin, yMax);
                if (ChunkNbt.CoversFullHeight(airMin, airMax)) airMax = ChunkNbt.WorldMaxY - 1;
                return new
                {
                    ok = true,
                    message = $"已把 {chunks.Count} 个区块的方块替换为空气（Y {airMin}…{airMax}）",
                    chunks = Prop(resp, "chunks"),
                    canUndo = PropBool(resp, "canUndo"),
                    undoDepth = PropInt(resp, "undoDepth"),
                    backup = PropStr(resp, "backup"),
                    engine = "java",
                };
            }
            default:
                return new { ok = false, error = "Java 区块引擎返回了未知的操作结果" };
        }
    }

    // ================================================================ chunk.undo

    private async Task<object?> ChunkUndoJavaAsync(string regionDir, string worldPath)
    {
        var (session, _) = await GetJavaChunkSessionAsync(regionDir, worldPath);
        if (session is null) return null;
        JsonElement resp;
        try { resp = await session.SendAsync(new Dictionary<string, object?> { ["cmd"] = "undo" }, 180000); }
        catch (McaJavaDeadException) { DropJavaChunkSession(regionDir); return null; }
        catch (Exception ex)
        {
            Log.Warn("ChunkEdit", $"Java 区块引擎撤销失败：{ex.Message}");
            DropJavaChunkSession(regionDir);
            return new { ok = false, error = $"Java 区块引擎撤销时失联：{ex.Message}。请重新加载存档确认结果后再试。" };
        }
        if (Prop(resp, "chunks") is not null) InvalidateCSharpChunkMap(regionDir);
        var ok = McaJavaSession.IsOk(resp);
        var msg = PropStr(resp, "message", ok ? "已撤销上一步" : "没有可撤销的操作");
        return new
        {
            ok,
            message = msg,
            chunks = Prop(resp, "chunks"),
            canUndo = PropBool(resp, "canUndo"),
            undoDepth = PropInt(resp, "undoDepth"),
            engine = "java",
        };
    }

    // ================================================================ chunk.filter

    private async Task<object?> ChunkFilterJavaAsync(string regionDir, string worldPath, bool matchAll,
        List<(string Type, string Op, string Value)> criteria, List<(int X, int Z)>? scope)
    {
        var (session, _) = await GetJavaChunkSessionAsync(regionDir, worldPath);
        if (session is null) return null;
        var req = new Dictionary<string, object?>
        {
            ["cmd"] = "filter",
            ["match"] = matchAll ? "all" : "any",
            ["criteria"] = criteria.Select(c => new Dictionary<string, object?> { ["type"] = c.Type, ["op"] = c.Op, ["value"] = c.Value }).ToArray(),
        };
        if (scope is not null) req["scope"] = CoordPairs(scope);
        JsonElement resp;
        try { resp = await session.SendAsync(req, 300000); }
        catch (McaJavaDeadException) { DropJavaChunkSession(regionDir); return null; }
        catch (Exception ex)
        {
            Log.Warn("ChunkEdit", "Java 区块引擎筛选失败，回退 C# 引擎：" + ex.Message);
            DropJavaChunkSession(regionDir);
            return null;
        }
        if (!McaJavaSession.IsOk(resp))
            return new { ok = false, error = McaJavaSession.ErrorOf(resp, "筛选失败") };
        return resp;   // { ok, chunks:[[x,z]…], count, scanned, failed, elapsedMs, engine:"java" }
    }

    // ================================================================ chunk.transform

    private async Task<object?> ChunkTransformJavaAsync(string regionDir, string worldPath, string worldFolder, int dim,
        string field, string label, string value, string fromId, string toId, int yMin, int yMax, List<(int X, int Z)> chunks)
    {
        var (session, _) = await GetJavaChunkSessionAsync(regionDir, worldPath);
        if (session is null) return null;
        var req = new Dictionary<string, object?>
        {
            ["cmd"] = "transform",
            ["chunks"] = CoordPairs(chunks),
            ["field"] = field, ["value"] = value, ["from"] = fromId, ["to"] = toId,
            ["yMin"] = yMin, ["yMax"] = yMax,
        };
        JsonElement resp;
        try { resp = await session.SendAsync(req, 600000); }
        catch (McaJavaDeadException) { DropJavaChunkSession(regionDir); return null; }
        catch (Exception ex)
        {
            Log.Warn("ChunkEdit", $"Java 区块引擎修改字段 {field} 失败：{ex.Message}");
            DropJavaChunkSession(regionDir);
            return new { ok = false, error = $"Java 区块引擎修改字段时失联：{ex.Message}。请重新加载存档确认结果后再试。" };
        }
        // 没有 changed 字段 = 参数校验失败 / 引擎内部报错（没动盘）
        if (Prop(resp, "changed") is null)
            return new { ok = false, error = McaJavaSession.ErrorOf(resp, "修改失败") };

        var ok = McaJavaSession.IsOk(resp);
        if (ok) InvalidateCSharpChunkMap(regionDir);
        var msg = PropStr(resp, "message", ok ? "已修改" : "修改失败");
        var elapsed = PropInt(resp, "elapsedMs");
        Log.Info("ChunkEdit", $"{msg}（{worldFolder} dim={dim}, {elapsed}ms, engine=java）");
        return new
        {
            ok,
            error = ok ? null : PropStr(resp, "error", msg),
            message = msg,
            changed = PropInt(resp, "changed"),
            chunks = Prop(resp, "chunks"),
            canUndo = PropBool(resp, "canUndo"),
            undoDepth = PropInt(resp, "undoDepth"),
            backup = PropStr(resp, "backup"),
            elapsedMs = elapsed,
            engine = "java",
        };
    }
}
