using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 实例「启动配方」：一份可分享的轻量 JSON，只包含让这个实例跑起来所需的配置，
/// **不含 jar 本体**。
///
/// 与现有「导出实例」（zip，可含 mods）的区别：
///   · 导出实例：完整备份，文件大，适合自己搬机器或存档；
///   · 启动配方：几 KB 的 JSON，适合在群里发一句「照这个配」，
///     朋友导入后启动器会自动下载对应版本、加载器与内存/参数设置。
///
/// 包含内容：版本号、加载器及版本、内存、Java 要求、JVM/游戏参数、窗口标题、
/// 是否隔离、模组清单（文件名 + 大小，用于提示对方「你还缺哪些模组」）。
/// 不含：存档、账号、绝对路径、任何 jar 内容。
/// </summary>
public static class LaunchRecipe
{
    public const string FileSuffix = ".breeze-recipe.json";

    /// <summary>配方内容。字段刻意保持扁平、可读，方便用户直接看。</summary>
    public sealed class Recipe
    {
        public string Format { get; set; } = "breeze-recipe/1";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string McVersion { get; set; } = "";

        /// <summary>加载器，例如 ["Fabric 0.19.3"]。</summary>
        public List<string> Loaders { get; set; } = new();

        public int? MemoryMb { get; set; }
        public string? JavaPath { get; set; }
        /// <summary>建议的 Java 主版本（从版本 JSON 的 javaVersion 来）。</summary>
        public int? JavaMajor { get; set; }

        public List<string> JvmArgs { get; set; } = new();
        public List<string> GameArgs { get; set; } = new();
        public string? WindowTitle { get; set; }
        public string? ServerAddress { get; set; }
        public bool Isolated { get; set; }

        /// <summary>模组清单：只记文件名与大小，供导入方核对。</summary>
        public List<ModEntry> Mods { get; set; } = new();

        public DateTime CreatedAt { get; set; } = DateTime.Now;
        /// <summary>生成这个配方的启动器版本，方便排查兼容性。</summary>
        public string LauncherVersion { get; set; } = "2.9.0";
    }

    public sealed class ModEntry
    {
        public string FileName { get; set; } = "";
        public long Size { get; set; }
    }

    /// <summary>从实例生成配方。</summary>
    public static Recipe FromInstance(McInstance instance, int? javaMajor = null)
    {
        var recipe = new Recipe
        {
            Name = instance.DisplayName ?? instance.Name,
            Description = instance.Description,
            McVersion = instance.VersionId ?? "",
            Loaders = new List<string>(instance.Loaders),
            MemoryMb = instance.MemoryMb,
            JavaPath = instance.JavaPath,
            JavaMajor = javaMajor,
            JvmArgs = new List<string>(instance.JvmArgsOverride),
            GameArgs = new List<string>(instance.GameArgsOverride),
            WindowTitle = instance.WindowTitle,
            ServerAddress = instance.ServerAddress,
            Isolated = instance.Isolated,
        };

        // 只列 mods 目录下的 jar（含 .disabled），不读内容
        try
        {
            var dir = DependencyInstaller.ModsDir(instance);
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.EnumerateFiles(dir)
                             .Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                                      || f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    recipe.Mods.Add(new ModEntry
                    {
                        FileName = Path.GetFileName(f),
                        Size = new FileInfo(f).Length,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug("Recipe", "收集模组清单失败：" + ex.Message);
        }

        return recipe;
    }

    /// <summary>保存配方到文件。</summary>
    public static async Task<bool> SaveAsync(Recipe recipe, string path, CancellationToken ct = default)
    {
        try
        {
            var json = JsonSerializer.Serialize(recipe, JsonOptions);
            await File.WriteAllTextAsync(path, json, ct).ConfigureAwait(false);
            Log.Info("Recipe", $"已导出启动配方 → {path}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Recipe", "导出配方失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>从文件读取配方。</summary>
    public static async Task<Recipe?> LoadAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var recipe = JsonSerializer.Deserialize<Recipe>(json, JsonOptions);
            if (recipe is null || string.IsNullOrWhiteSpace(recipe.McVersion))
            {
                Log.Warn("Recipe", "配方缺少 Minecraft 版本，无法导入");
                return null;
            }
            return recipe;
        }
        catch (Exception ex)
        {
            Log.Error("Recipe", "读取配方失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把配方应用到实例上（导入）。
    ///
    /// 只覆盖「配置类」字段，不动存档、账号、图标。
    /// 返回值说明哪些字段被改了，界面可以据此提示。
    /// </summary>
    public static List<string> ApplyTo(Recipe recipe, McInstance instance)
    {
        var changed = new List<string>();

        if (recipe.MemoryMb is > 0)
        {
            instance.MemoryMb = recipe.MemoryMb;
            changed.Add($"内存 {recipe.MemoryMb} MB");
        }
        if (recipe.JvmArgs.Count > 0)
        {
            instance.JvmArgsOverride = new List<string>(recipe.JvmArgs);
            changed.Add($"{recipe.JvmArgs.Count} 个 JVM 参数");
        }
        if (recipe.GameArgs.Count > 0)
        {
            instance.GameArgsOverride = new List<string>(recipe.GameArgs);
            changed.Add($"{recipe.GameArgs.Count} 个游戏参数");
        }
        if (!string.IsNullOrWhiteSpace(recipe.WindowTitle))
        {
            instance.WindowTitle = recipe.WindowTitle;
            changed.Add("窗口标题");
        }
        if (!string.IsNullOrWhiteSpace(recipe.ServerAddress))
        {
            instance.ServerAddress = recipe.ServerAddress;
            changed.Add("默认服务器");
        }
        if (!string.IsNullOrWhiteSpace(recipe.JavaPath))
        {
            instance.JavaPath = recipe.JavaPath;
            changed.Add("Java 路径");
        }
        if (recipe.Isolated != instance.Isolated)
        {
            instance.Isolated = recipe.Isolated;
            changed.Add(recipe.Isolated ? "开启隔离模式" : "关闭隔离模式");
        }

        return changed;
    }

    /// <summary>
    /// 对比配方里的模组清单与本地 mods 目录，返回「对方有、你没有」的文件名。
    /// 用于导入后提示还缺哪些模组（只比文件名，不比内容——避免误判）。
    /// </summary>
    public static List<string> MissingMods(Recipe recipe, McInstance instance)
    {
        var missing = new List<string>();
        try
        {
            var dir = DependencyInstaller.ModsDir(instance);
            var existing = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir).Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var mod in recipe.Mods)
            {
                if (string.IsNullOrWhiteSpace(mod.FileName)) continue;
                if (!existing.Contains(mod.FileName)) missing.Add(mod.FileName);
            }
        }
        catch (Exception ex)
        {
            Log.Debug("Recipe", "比对模组失败：" + ex.Message);
        }
        return missing;
    }

    /// <summary>配方的可读摘要（界面预览用）。</summary>
    public static string Summarize(Recipe recipe)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"名称：{recipe.Name}");
        sb.AppendLine($"Minecraft：{recipe.McVersion}");
        if (recipe.Loaders.Count > 0) sb.AppendLine($"加载器：{string.Join(", ", recipe.Loaders)}");
        if (recipe.MemoryMb is > 0) sb.AppendLine($"内存：{recipe.MemoryMb} MB");
        if (recipe.JavaMajor is { } jm) sb.AppendLine($"建议 Java：{jm}");
        if (recipe.JvmArgs.Count > 0) sb.AppendLine($"JVM 参数：{recipe.JvmArgs.Count} 个");
        sb.AppendLine($"模组：{recipe.Mods.Count} 个");
        sb.AppendLine($"生成时间：{recipe.CreatedAt:yyyy-MM-dd HH:mm}");
        return sb.ToString().TrimEnd();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // 中文不转成 \uXXXX，导出的文件用户能直接看懂
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}