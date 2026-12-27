using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Quartzcraft.WebShell;

/// <summary>
/// 原生核心 breeze_core（Rust，源码 native/breeze-core）的 P/Invoke 包装。
///
/// 区块编辑器「分析选区」的方块级统计（矿石 / 容器 / 战利品 / 实体）优先走这里：
/// Rust 直接读 region/*.mca、解压区块 NBT、解码 section 调色板并返回 JSON，
/// 比 C# 逐区块解释快、分配少。DLL 缺失或调用失败时由调用方回退到 C# 实现。
/// </summary>
internal static class BreezeCore
{
    private const string Dll = "breeze_core";

    [DllImport(Dll, EntryPoint = "breeze_area_analyze", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr AreaAnalyzeNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string regionDir,
        [In] int[] chunks,
        nuint count,
        out nuint outLen);

    [DllImport(Dll, EntryPoint = "breeze_projection_load", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ProjectionLoadNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Dll, EntryPoint = "breeze_server_ping", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ServerPingNative([MarshalAs(UnmanagedType.LPUTF8Str)] string address);

    [DllImport(Dll, EntryPoint = "breeze_expand_arguments", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ExpandArgumentsNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string argsJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string tokensJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string platform,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string arch);

    [DllImport(Dll, EntryPoint = "breeze_scan_worlds", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ScanWorldsNative([MarshalAs(UnmanagedType.LPUTF8Str)] string savesDir);

    [DllImport(Dll, EntryPoint = "breeze_read_servers", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ReadServersNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Dll, EntryPoint = "breeze_scan_mods", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ScanModsNative([MarshalAs(UnmanagedType.LPUTF8Str)] string modsDir);

    [DllImport(Dll, EntryPoint = "breeze_free_string", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeString(IntPtr p);

    [DllImport(Dll, EntryPoint = "breeze_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr VersionNative();

    private static readonly Lazy<string?> _version = new(Probe);

    /// <summary>breeze_core.dll 是否可用（加载成功且版本接口可调用）。</summary>
    public static bool Available => _version.Value is not null;

    /// <summary>原生核心版本串；不可用时返回 "C#"。</summary>
    public static string Version => _version.Value ?? "C#";

    private static string? Probe()
    {
        try
        {
            var p = VersionNative();
            return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 调用 Rust 核心解析投影 / 原理图（.litematic / .schem / .nbt / .schematic）。
    /// 只有成功（ok:true）才返回 JSON；原生不可用 / 调用失败 / 解析失败返回 null，
    /// 调用方回退到 C# ProjectionLoader（错误文案与行为保持不变）。
    /// </summary>
    public static JsonElement? TryProjectionLoad(string path)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrEmpty(path)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ProjectionLoadNative(path);
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone();
            return root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True ? root : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { FreeString(ptr); } catch { }
            }
        }
    }

    /// <summary>
    /// 调用 Rust 核心展开启动参数：规则求值（os.name / os.arch / features）+ 占位符 ${key} / ${key:-默认值}。
    /// 成功返回展开后的参数列表；原生不可用 / 调用失败 / 返回非法 JSON 返回 null，调用方回退 C# 实现。
    /// </summary>
    public static List<string>? TryExpandArguments(string argsJson, string tokensJson, string platform, string arch)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrEmpty(argsJson) || string.IsNullOrEmpty(tokensJson)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ExpandArgumentsNative(argsJson, tokensJson, platform ?? "", arch ?? "");
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { FreeString(ptr); } catch { }
            }
        }
    }

    /// <summary>
    /// 调用 Rust 核心探测 Minecraft 服务器（DNS SRV 查询 _minecraft._tcp.域名 + SLP 握手）。
    /// 返回原生 JSON（ok=true 成功 / ok=false 带 error）；原生不可用 / 调用失败返回 null，
    /// 调用方回退到 C# 直连探测（不做 SRV）。
    /// </summary>
    public static JsonElement? TryServerPing(string address)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrWhiteSpace(address)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ServerPingNative(address.Trim());
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { FreeString(ptr); } catch { }
            }
        }
    }

    /// <summary>
    /// 调用 Rust 核心扫描 saves 目录（level.dat 解压 + NBT 解析 + 存档大小统计）。
    /// 成功返回 {"ok":true,"worlds":[…]}；原生不可用 / 调用失败返回 null，调用方回退 C# 扫描。
    /// </summary>
    public static JsonElement? TryScanWorlds(string savesDir)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrWhiteSpace(savesDir)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ScanWorldsNative(savesDir);
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { FreeString(ptr); } catch { }
            }
        }
    }

    /// <summary>调用 Rust 核心解析 servers.dat：成功返回 {"ok":true,"servers":[…]}；失败 / 原生不可用返回 null（回退 C#）。</summary>
    public static JsonElement? TryReadServers(string path)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrWhiteSpace(path)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ReadServersNative(path);
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch { return null; }
        finally
        {
            if (ptr != IntPtr.Zero) { try { FreeString(ptr); } catch { } }
        }
    }

    /// <summary>调用 Rust 核心扫描 mods 目录（Fabric / Quilt / Forge / NeoForge / mcmod.info 元数据）；失败 / 原生不可用返回 null。</summary>
    public static JsonElement? TryScanMods(string modsDir)
    {
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrWhiteSpace(modsDir)) return null;
        var ptr = IntPtr.Zero;
        try
        {
            ptr = ScanModsNative(modsDir);
            if (ptr == IntPtr.Zero) return null;
            var json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch { return null; }
        finally
        {
            if (ptr != IntPtr.Zero) { try { FreeString(ptr); } catch { } }
        }
    }

    /// <summary>
    /// 调用 Rust 核心分析选区；返回解析后的 JSON。原生不可用 / 参数不合法 / 调用失败返回 null，
    /// 调用方应回退到原有 C# 选区分析。
    /// </summary>
    public static JsonElement? TryAreaAnalyze(string regionDir, IReadOnlyList<(int X, int Z)> chunks)
    {
        // QC_NO_RUST_CORE=1：强制走 C# 回退实现，便于对比两边结果 / 排查原生库问题
        if (Environment.GetEnvironmentVariable("QC_NO_RUST_CORE") == "1") return null;
        if (!Available || string.IsNullOrEmpty(regionDir) || chunks.Count == 0 || chunks.Count > 4096) return null;

        var flat = new int[chunks.Count * 2];
        for (var i = 0; i < chunks.Count; i++)
        {
            flat[i * 2] = chunks[i].X;
            flat[i * 2 + 1] = chunks[i].Z;
        }

        var ptr = IntPtr.Zero;
        try
        {
            ptr = AreaAnalyzeNative(regionDir, flat, (nuint)chunks.Count, out var len);
            if (ptr == IntPtr.Zero || len == 0 || len > 64 * 1024 * 1024) return null;
            var json = Marshal.PtrToStringUTF8(ptr, (int)len);
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { FreeString(ptr); } catch { }
            }
        }
    }
}
