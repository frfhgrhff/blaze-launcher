using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.WebShell;

namespace Quartzcraft.Services;

/// <summary>
/// 启动参数展开的 Rust / C# 对照自检（`--args-selftest`，无界面）。
/// 同一组输入分别走 breeze_expand_arguments（Rust 核心）与 C# 回退实现（QC_NO_RUST_CORE=1 强制走 C#），
/// 逐项比较展开结果必须完全一致；同时确认原生路径确实返回了结果（不是悄悄回退）。
/// </summary>
public static class ArgsNativeSelfTest
{
    private static JsonArgument Str(string v) => new() { Value = v };

    private static Dictionary<string, string> BaseTokens() => new()
    {
        ["natives_directory"] = "E:/mc/versions/1.21.11/natives",
        ["launcher_name"] = "BreezeLauncher",
        ["launcher_version"] = "5.4.0",
        ["classpath"] = "a.jar;b.jar;c.jar",
        ["classpath_separator"] = ";",
        ["library_directory"] = "E:/mc/libraries",
        ["auth_player_name"] = "Steve",
        ["version_name"] = "1.21.11-Fabric 0.19.3",
        ["game_directory"] = "E:/mc/versions/1.21.11-Fabric",
        ["assets_root"] = "E:/mc/assets",
        ["assets_index_name"] = "19",
        ["auth_uuid"] = "00000000000000000000000000000000",
        ["auth_access_token"] = "token",
        ["clientid"] = "0",
        ["auth_xuid"] = "0",
        ["user_type"] = "msa",
        ["version_type"] = "release",
        ["resolution_width"] = "",
        ["resolution_height"] = "480",
    };

    private static JsonArgument Obj(string? value, string[]? values, params Rule[] rules) => new()
    {
        Value = value,
        Values = values?.ToList(),
        Rules = rules.Length == 0 ? null : rules.ToList(),
    };

    private static Rule Allow(string? osName = null, string? osArch = null, Dictionary<string, bool?>? features = null, string action = "allow") => new()
    {
        Action = action,
        Os = osName is null && osArch is null ? null : new OsRule { Name = osName, Arch = osArch },
        Features = features,
    };

    private static List<(string Name, List<JsonArgument> Args, Dictionary<string, string> Tokens)> BuildCases()
    {
        var cases = new List<(string, List<JsonArgument>, Dictionary<string, string>)>();

        // 1. 典型 JVM 参数：OS 分派 + 占位符（取自 Mojang 版本 JSON 的常见写法）
        cases.Add(("典型 JVM 参数（OS 规则 + 占位符）", new List<JsonArgument>
        {
            Str("-Djava.library.path=${natives_directory}"),
            Str("-Djna.tmpdir=${natives_directory}"),
            Obj("-XstartOnFirstThread", null, Allow("osx")),
            Obj("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump", null, Allow("windows")),
            Obj("-Dos.name=Windows 10", null, Allow("windows")),
            Obj("-Dos.version=10.0", null, Allow("windows")),
            Obj(null, new[] { "-DlibraryDirectory=${library_directory}", "-p", "${library_directory}/a.jar:${library_directory}/b.jar" }, Allow()),
            Str("-cp"), Str("${classpath}"),
            Str("-Dlauncher_name=${launcher_name}"), Str("-Dlauncher_version=${launcher_version}"),
            Str("-Xmx2048M"),
        }, BaseTokens()));

        // 2. 经典游戏参数：demo / 自定义分辨率按 features 过滤，值为数组的对象
        cases.Add(("典型游戏参数（features 规则 + values 数组）", new List<JsonArgument>
        {
            Str("--username"), Str("${auth_player_name}"),
            Str("--version"), Str("${version_name}"),
            Str("--gameDir"), Str("${game_directory}"),
            Str("--assetsDir"), Str("${assets_root}"),
            Str("--assetIndex"), Str("${assets_index_name}"),
            Str("--uuid"), Str("${auth_uuid}"),
            Str("--accessToken"), Str("${auth_access_token}"),
            Str("--clientId"), Str("${clientid}"),
            Str("--xuid"), Str("${auth_xuid}"),
            Str("--userType"), Str("${user_type}"),
            Str("--versionType"), Str("${version_type}"),
            Obj("--demo", null, Allow(features: new() { ["is_demo_user"] = true })),
            Obj("--quickPlayPath", null, Allow(features: new() { ["has_quick_plays_support"] = true })),
            Obj("--quickPlaySingleplayer", null, Allow(features: new() { ["is_quick_play_singleplayer"] = true })),
            Obj("--quickPlayRealms", null, Allow(features: new() { ["is_quick_play_realms"] = null })),
            Obj(null, new[] { "--width", "${resolution_width}", "--height", "${resolution_height}" },
                Allow(features: new() { ["has_custom_resolution"] = true })),
            Obj(null, new[] { "--userProperties", "{}" }),
        }, BaseTokens()));

        // 3. 占位符边界：缺失 / 默认值 / 空串 + 默认值 / 非法 key / 未闭合 / 嵌套 / 一个串里多个
        {
            var t = new Dictionary<string, string>
            {
                ["a"] = "A", ["b"] = "", ["empty"] = "", ["with space"] = "no", ["a-b"] = "no",
                ["路径"] = "no", ["_under_1"] = "U", ["ClassPath"] = "C",
            };
            cases.Add(("占位符边界", new List<JsonArgument>
            {
                Str("${a}"), Str("${a:-fb}"), Str("${b:-fb}"), Str("${b}"), Str("${c:-fb}"), Str("${c}"),
                Str("${c:-}"), Str("${}"), Str("${a-b}"), Str("${a"), Str("$a"), Str("${a b}"),
                Str("${b:-${a}}"), Str("${c:-${a}}"), Str("x${a}y${a:-zz}w"), Str("前缀${c}后缀"),
                Str("${_under_1}"), Str("${ClassPath}"), Str("${classpath}"), Str(""), Str("$${a}"),
                Str("${a}${a}${a}"), Str("--flag=${empty}"), Str("--flag=${empty:-default}"),
            }, t));
        }

        // 4. 规则边界：disallow 覆盖 / arch / 空规则 / 仅 feature=false / 大小写混写
        cases.Add(("规则边界（disallow 覆盖 + arch）", new List<JsonArgument>
        {
            Obj("all", null, Allow()),
            Obj("win", null, Allow(osName: "windows")),
            Obj("win-cap", null, Allow(osName: "Windows")),
            Obj("linux", null, Allow(osName: "linux")),
            Obj("mac", null, Allow(osName: "osx")),
            Obj("mac-x86", null, Allow(osName: "osx", osArch: "x86")),
            Obj("win-x86", null, Allow(osName: "windows", osArch: "x86")),
            Obj("win-x64", null, Allow(osName: "windows", osArch: "x64")),
            Obj("x86-only", null, Allow(osArch: "x86")),
            Obj("not-win", null, Allow(), Allow(osName: "windows", action: "disallow")),
            Obj("not-osx", null, Allow(), Allow(osName: "osx", action: "disallow")),
            Obj("feature-false", null, Allow(features: new() { ["is_demo_user"] = false, ["x"] = null })),
            Obj("feature-true", null, Allow(features: new() { ["is_demo_user"] = true })),
            Obj("feature-mixed", null, Allow(features: new() { ["a"] = false, ["b"] = true })),
            new JsonArgument { Values = new List<string> { "v1", "${a}", "v3" }, Rules = new List<Rule> { Allow(osName: "windows") } },
            new JsonArgument { Value = "value-wins", Values = new List<string> { "ignored" } },
            new JsonArgument { Rules = new List<Rule> { Allow() } },
        }, new Dictionary<string, string> { ["a"] = "A" }));

        // 5. 空列表 / 全是被规则挡掉的参数
        cases.Add(("空参数列表", new List<JsonArgument>(), BaseTokens()));
        cases.Add(("全部被规则挡掉", new List<JsonArgument>
        {
            Obj("--demo", null, Allow(features: new() { ["is_demo_user"] = true })),
            Obj("--mac", null, Allow(osName: "osx")),
            Obj("--linux", null, Allow(osName: "linux")),
        }, BaseTokens()));

        return cases;
    }

    /// <summary>强制走 C# 回退实现（临时设置 QC_NO_RUST_CORE=1）并恢复原值。</summary>
    private static List<string> ExpandCs(List<JsonArgument> args, Dictionary<string, string> tokens)
    {
        var old = Environment.GetEnvironmentVariable("QC_NO_RUST_CORE");
        try
        {
            Environment.SetEnvironmentVariable("QC_NO_RUST_CORE", "1");
            return LaunchService.ExpandArguments(args, tokens);
        }
        finally
        {
            Environment.SetEnvironmentVariable("QC_NO_RUST_CORE", old);
        }
    }

    /// <summary>强制走 Rust 原生核心（清掉 QC_NO_RUST_CORE）。</summary>
    private static List<string>? ExpandNative(List<JsonArgument> args, Dictionary<string, string> tokens)
    {
        var old = Environment.GetEnvironmentVariable("QC_NO_RUST_CORE");
        try
        {
            Environment.SetEnvironmentVariable("QC_NO_RUST_CORE", null);
            return BreezeCore.TryExpandArguments(
                JsonSerializer.Serialize(args, Json.Compact),
                JsonSerializer.Serialize(tokens, Json.Compact),
                GameService.PlatformName,
                GameService.PlatformArch);
        }
        finally
        {
            Environment.SetEnvironmentVariable("QC_NO_RUST_CORE", old);
        }
    }

    public static int Run()
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 没有控制台句柄（WinExe 双击）时忽略 */ }
        if (!BreezeCore.Available)
        {
            Console.WriteLine("breeze_core 原生核心不可用（breeze_core.dll 缺失或无法加载）");
            return 2;
        }
        Console.WriteLine($"原生核心：{BreezeCore.Version}；平台 {GameService.PlatformName}/{GameService.PlatformArch}");

        var pass = 0;
        var fail = 0;
        foreach (var (name, args, tokens) in BuildCases())
        {
            var expect = ExpandCs(args, tokens);
            var native = ExpandNative(args, tokens);
            var ok = native is not null && native.SequenceEqual(expect, StringComparer.Ordinal);
            if (ok) pass++; else fail++;
            if (ok)
            {
                var preview = expect.Count == 0 ? "（空）" : string.Join(" | ", expect.Take(6)) + (expect.Count > 6 ? $" | …（共 {expect.Count} 项）" : "");
                Console.WriteLine($"[PASS] {name}：Rust 与 C# 一致，{expect.Count} 项 → {preview}");
            }
            else
            {
                Console.WriteLine($"[FAIL] {name}：C# {expect.Count} 项 {string.Join(" | ", expect)}");
                Console.WriteLine($"       Rust {(native is null ? "返回 null（回退/调用失败）" : native.Count + " 项 " + string.Join(" | ", native))}");
            }
        }
        Console.WriteLine($"启动参数展开对照：{pass} 通过 / {fail} 失败");
        return fail == 0 ? 0 : 1;
    }
}
