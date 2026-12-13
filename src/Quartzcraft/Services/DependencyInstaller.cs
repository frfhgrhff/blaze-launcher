using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 前置模组（Fabric API 这一类）自动安装。
///
/// 起因很实际：Fabric 生态里几乎每个模组都依赖 Fabric API，但模组本身不会把它带上。
/// 用户装完 Sodium + Iris，进游戏崩在 NoClassDefFoundError，报错一屏英文，根本看不出「少装了前置」。
/// 所以启动器要能：
///   1. 认得当前实例的加载器，知道该装哪个前置（Fabric → fabric-api，Quilt → qsl，NeoForge → 不同）
///   2. 直接从 Modrinth 按 slug 装最新兼容版本，不依赖用户自己去搜
///   3. 判断「已装过」，不重复下载，也不把用户自己换过的版本覆盖掉
///   4. 装完复核一遍，把结果如实报出来，不含糊其辞
///
/// 这里只做真实发生的动作，不猜测模组内部的依赖树（那需要解析 jar 里的 fabric.mod.json，
/// 见 <see cref="InspectJarDependenciesAsync"/> 的解释）。
/// </summary>
public sealed class DependencyInstaller
{
    private readonly AppServices _app;

    public DependencyInstaller(AppServices app) => _app = app;

    /// <summary>一个已知前置模组的定义。</summary>
    public sealed record DependencyDef(
        string Slug,
        string DisplayName,
        string Description,
        string[] AppliesToLoaders,
        string[] FileNameMarkers);

    /// <summary>
    /// 内置的常见前置清单。
    ///
    /// Slug 都是 Modrinth 的真实 slug（modrinth.com/mod/&lt;slug&gt;），
    /// FileNameMarkers 用来判断「本地是不是已经装过」——不只看文件名以 slug 开头，
    /// 因为发布的 jar 常常叫 fabric-api-0.92.2+1.20.1.jar 这种。
    /// </summary>
    public static readonly DependencyDef[] KnownDependencies =
    {
        new("fabric-api", "Fabric API", "Fabric 生态最基础的前置，绝大多数 Fabric 模组都依赖它",
            new[] { "Fabric" },
            new[] { "fabric-api", "fabric_api", "fabricapi" }),

        new("qsl", "Quilted Standard Library (QSL)", "Quilt 的标准库，等价于 Fabric 的 Fabric API",
            new[] { "Quilt" },
            new[] { "qsl", "quilted-standard-library" }),

        new("architectury-api", "Architectury API", "跨加载器模组框架的前置，很多 Create / REI 附属模组依赖",
            new[] { "Fabric", "Forge", "NeoForge", "Quilt" },
            new[] { "architectury" }),

        new("cloth-config", "Cloth Config API", "提供模组配置界面，大量模组的可选或必需前置",
            new[] { "Fabric", "Forge", "NeoForge", "Quilt" },
            new[] { "cloth-config", "cloth_config", "clothconfig" }),

        new("indium", "Indium", "Fabric 上 Sodium 的渲染 API 兼容层，使用自定义渲染的模组常需要",
            new[] { "Fabric" },
            new[] { "indium" }),

        new("balm", "Balm", "Blay 系模组的公共库前置",
            new[] { "Fabric", "Forge", "NeoForge" },
            new[] { "balm" }),

        new("bookshelf", "Bookshelf", "Darkhax 系模组的公共库前置",
            new[] { "Fabric", "Forge", "NeoForge" },
            new[] { "bookshelf" }),

        new("kotlin-for-forge", "Kotlin for Forge", "用 Kotlin 写的 Forge / NeoForge 模组需要它",
            new[] { "Forge", "NeoForge" },
            new[] { "kotlin-for-forge", "kotlinforforge" }),

        new("fabric-language-kotlin", "Fabric Language Kotlin", "用 Kotlin 写的 Fabric 模组需要它",
            new[] { "Fabric", "Quilt" },
            new[] { "fabric-language-kotlin", "fabriclanguagekotlin" }),

        new("geckolib", "GeckoLib", "生物动画库，很多带自定义实体的模组依赖",
            new[] { "Fabric", "Forge", "NeoForge" },
            new[] { "geckolib" }),
    };

    /// <summary>当前实例的加载器名（"Fabric" / "Quilt" / "Forge" / "NeoForge" / null=原版）。</summary>
    public static string? PrimaryLoader(McInstance instance) =>
        instance.Loaders.FirstOrDefault(l =>
            l.Equals("Fabric", StringComparison.OrdinalIgnoreCase) ||
            l.Equals("Quilt", StringComparison.OrdinalIgnoreCase) ||
            l.Equals("NeoForge", StringComparison.OrdinalIgnoreCase) ||
            l.Equals("Forge", StringComparison.OrdinalIgnoreCase));

    public static bool IsFabricFamily(McInstance instance)
    {
        var loader = PrimaryLoader(instance);
        return loader is not null &&
               (loader.Equals("Fabric", StringComparison.OrdinalIgnoreCase) || loader.Equals("Quilt", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>这个实例应该装哪些前置（按加载器过滤内置清单）。</summary>
    public static List<DependencyDef> RecommendedFor(McInstance instance)
    {
        var loader = PrimaryLoader(instance);
        if (loader is null) return new List<DependencyDef>();
        return KnownDependencies
            .Where(d => d.AppliesToLoaders.Any(l => l.Equals(loader, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public static string ModsDir(McInstance instance) => Path.Combine(instance.ContentRoot, "mods");

    /// <summary>本地是否已装过某个前置（按文件名标记匹配，含 .disabled）。</summary>
    /// <summary>
    /// 找出这个实例**实际缺少**的前置。
    ///
    /// 和 RecommendedFor 的区别（这是本次修复的核心）：
    ///   · RecommendedFor 返回的是「这类加载器的常见前置」—— 一份固定清单，
    ///     不管用户装了什么模组，都会把清单里没装的项目列为「未安装」。
    ///     于是用户明明只装了几个不需要 Fabric API 的模组，也会被提示缺前置。
    ///   · MissingFor 扫描 mods 目录里每个 jar 的 depends，只把**真的被声明、
    ///     且确实缺失**的依赖返回。没被任何模组需要的库，不会出现在这里。
    ///
    /// 返回值仍然映射成 DependencyDef（这样能复用已有的「一键安装」按钮），
    /// 但对不上已知清单的缺失项会生成一个临时 def，保证信息不丢。
    /// </summary>
    public static List<DependencyDef> MissingFor(McInstance instance)
    {
        var result = new List<DependencyDef>();
        var dir = ModsDir(instance);
        if (!Directory.Exists(dir)) return result;

        // 收集已提供的 id（顶层模组 + 内嵌 jar）
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var jar in Directory.EnumerateFiles(dir, "*.jar*"))
        {
            var lower = Path.GetFileName(jar).ToLowerInvariant();
            if (!lower.EndsWith(".jar") && !lower.EndsWith(".jar.disabled")) continue;

            try
            {
                using var zip = ZipFile.OpenRead(jar);
                var entry = zip.GetEntry("fabric.mod.json");
                if (entry is not null)
                {
                    using var stream = entry.Open();
                    using var doc = JsonDocument.Parse(stream);
                    var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id)) provided.Add(id);
                }

                // 内嵌 jar 也算已提供
                foreach (var e in zip.Entries)
                {
                    if (!e.FullName.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var inner = e.Open();
                        using var buf = new MemoryStream();
                        inner.CopyTo(buf);
                        buf.Position = 0;
                        using var iz = new ZipArchive(buf, ZipArchiveMode.Read);
                        var me = iz.GetEntry("fabric.mod.json");
                        if (me is null) continue;
                        using var s2 = me.Open();
                        using var d2 = JsonDocument.Parse(s2);
                        var iid = d2.RootElement.TryGetProperty("id", out var ie) ? ie.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(iid)) provided.Add(iid);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 收集所有被声明但缺失的依赖 id
        var missingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var jar in Directory.EnumerateFiles(dir, "*.jar*"))
        {
            var lower = Path.GetFileName(jar).ToLowerInvariant();
            if (!lower.EndsWith(".jar") && !lower.EndsWith(".jar.disabled")) continue;

            try
            {
                using var zip = ZipFile.OpenRead(jar);
                var entry = zip.GetEntry("fabric.mod.json");
                if (entry is null) continue;

                using var stream = entry.Open();
                using var doc = JsonDocument.Parse(stream);
                if (!doc.RootElement.TryGetProperty("depends", out var deps)) continue;
                if (deps.ValueKind != JsonValueKind.Object) continue;

                foreach (var p in deps.EnumerateObject())
                {
                    var id = p.Name;
                    if (IsLoaderBuiltin(id)) continue;
                    if (provided.Contains(id)) continue;
                    // Fabric API 的子模块由 fabric-api 统一提供
                    if (id.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase)
                        && id.Contains("-api-", StringComparison.OrdinalIgnoreCase)
                        && provided.Contains("fabric-api")) continue;
                    // 模糊匹配（有些模组写 fabric-api，实际 id 是 fabric）
                    if (provided.Any(k => k.Contains(id, StringComparison.OrdinalIgnoreCase)
                                          || id.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
                    missingIds.Add(id);
                }
            }
            catch { }
        }

        // 映射成 DependencyDef
        foreach (var id in missingIds)
        {
            var known = KnownDependencies.FirstOrDefault(d =>
                d.Slug.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                d.FileNameMarkers.Any(m => id.Contains(m, StringComparison.OrdinalIgnoreCase)));

            if (known is not null)
            {
                if (!result.Any(r => r.Slug == known.Slug)) result.Add(known);
            }
            else
            {
                // 不在已知清单里：生成临时 def，至少把 id 显示出来
                result.Add(new DependencyDef(
                    id, id, "由已安装的模组声明为必需依赖",
                    Array.Empty<string>(), new[] { id }));
            }
        }

        return result;
    }

    private static bool IsLoaderBuiltin(string id) =>
        id.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("java", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("neoforge", StringComparison.OrdinalIgnoreCase);

    public static bool IsInstalled(McInstance instance, DependencyDef def)
    {
        var dir = ModsDir(instance);
        if (!Directory.Exists(dir)) return false;
        foreach (var file in Directory.EnumerateFiles(dir, "*.jar*"))
        {
            var name = Path.GetFileName(file).ToLowerInvariant();
            if (!name.EndsWith(".jar") && !name.EndsWith(".jar.disabled")) continue;
            if (def.FileNameMarkers.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>已装的前置文件名（给界面显示用）。</summary>
    public static string? InstalledFileName(McInstance instance, DependencyDef def)
    {
        var dir = ModsDir(instance);
        if (!Directory.Exists(dir)) return null;
        foreach (var file in Directory.EnumerateFiles(dir, "*.jar*"))
        {
            var name = Path.GetFileName(file);
            var lower = name.ToLowerInvariant();
            if (!lower.EndsWith(".jar") && !lower.EndsWith(".jar.disabled")) continue;
            if (def.FileNameMarkers.Any(m => lower.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return name;
        }
        return null;
    }

    public sealed class InstallOutcome
    {
        public string DisplayName { get; init; } = "";
        public bool Ok { get; init; }
        public bool Skipped { get; init; }
        public string? FileName { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// 安装单个前置。已经装过就直接跳过（除非 force）。
    /// 失败时返回 Ok=false 并带上人话原因，绝不静默吞掉。
    /// </summary>
    public async Task<InstallOutcome> InstallAsync(McInstance instance, DependencyDef def, bool force = false,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (!IsFabricFamily(instance) && primaryLoaderIsVanilla(instance))
        {
            return new InstallOutcome
            {
                DisplayName = def.DisplayName,
                Ok = false,
                Message = "这个实例是原版，没有加载器读取不了模组。先建一个 Fabric / Quilt / Forge 实例。",
            };
        }

        if (!force)
        {
            var existing = InstalledFileName(instance, def);
            if (existing is not null)
            {
                return new InstallOutcome
                {
                    DisplayName = def.DisplayName,
                    Ok = true,
                    Skipped = true,
                    FileName = existing,
                    Message = $"已装过（{existing}），跳过",
                };
            }
        }

        log?.Invoke($"正在查找 {def.DisplayName}…");
        try
        {
            // 1) 用 slug 精确找项目，比拿「Fabric API」当关键字搜更稳（搜索会命中一堆附属模组）
            var projectJson = await DownloadService.Http.GetStringAsync(
                $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(def.Slug)}", ct);

            var hit = new ModrinthService.Hit { ProjectType = "mod" };
            using (var doc = JsonDocument.Parse(projectJson))
            {
                var root = doc.RootElement;
                hit.Id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                hit.Slug = root.TryGetProperty("slug", out var slugEl) ? slugEl.GetString() ?? def.Slug : def.Slug;
                hit.Title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? def.DisplayName : def.DisplayName;
                hit.Description = root.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? def.Description : def.Description;
                hit.IconUrl = root.TryGetProperty("icon_url", out var iEl) ? iEl.GetString() : null;
            }
            if (string.IsNullOrEmpty(hit.Id))
                return new InstallOutcome { DisplayName = def.DisplayName, Ok = false, Message = "Modrinth 上没有找到这个项目" };

            // 2) 按实例的加载器与游戏版本找兼容文件，走统一的安装路径
            var loader = PrimaryLoader(instance);
            var ok = await _app.Modrinth.InstallAsync(_app, hit, instance, loader, instance.VersionId, log, ct);
            if (!ok)
            {
                return new InstallOutcome
                {
                    DisplayName = def.DisplayName,
                    Ok = false,
                    Message = $"{def.DisplayName} 没有同时适配 {loader} 与 {instance.VersionId} 的版本。",
                };
            }

            // 3) 复核：文件真的落到 mods 里才算成功
            var fileName = InstalledFileName(instance, def);
            return new InstallOutcome
            {
                DisplayName = def.DisplayName,
                Ok = fileName is not null,
                FileName = fileName,
                Message = fileName is not null
                    ? $"已安装 {fileName}"
                    : "下载完成了，但没在 mods 目录里找到文件，请检查权限。",
            };
        }
        catch (OperationCanceledException)
        {
            return new InstallOutcome { DisplayName = def.DisplayName, Ok = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Warn("Depends", $"{def.DisplayName} 安装失败：{ex.Message}");
            return new InstallOutcome { DisplayName = def.DisplayName, Ok = false, Message = FsGuard.Explain(ex) };
        }
    }

    private static bool primaryLoaderIsVanilla(McInstance instance) => instance.Loaders.Count == 0;

    /// <summary>
    /// 一键补齐当前实例的「基础前置」。
    ///
    /// 默认只装这个加载器绕不过去的那一个（Fabric → Fabric API，Quilt → QSL），
    /// 其余可选库（Architectury / Cloth Config 等）交给用户按需勾选，
    /// 免得一上来就往 mods 里塞十个 jar。
    /// </summary>
    public async Task<List<InstallOutcome>> InstallEssentialsAsync(McInstance instance,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var results = new List<InstallOutcome>();
        var loader = PrimaryLoader(instance);
        if (loader is null)
        {
            results.Add(new InstallOutcome
            {
                DisplayName = "基础前置",
                Ok = false,
                Message = "原版实例没有加载器，装不了模组。",
            });
            return results;
        }

        var essentials = loader.Equals("Fabric", StringComparison.OrdinalIgnoreCase) ? "fabric-api"
            : loader.Equals("Quilt", StringComparison.OrdinalIgnoreCase) ? "qsl"
            : null;

        if (essentials is null)
        {
            results.Add(new InstallOutcome
            {
                DisplayName = "基础前置",
                Ok = false,
                Message = $"{loader} 没有必需的基础前置；常见库模组请在列表里按需勾选。",
            });
            return results;
        }

        var def = KnownDependencies.First(d => d.Slug == essentials);
        results.Add(await InstallAsync(instance, def, false, log, ct));
        return results;
    }

    /// <summary>
    /// 读取一个模组 jar 里 fabric.mod.json / mods.toml 声明的依赖。
    ///
    /// 注意：这里只做「尽力而为」的解析，用于界面提示，不作为安装依据。
    /// 原因是 jar 里的依赖 ID 往往是 "minecraft"、"java" 这类抽象名，
    /// 要映射到 Modrinth 的 slug 需要一份人工维护的对照表，否则会把不相干的模组装进来。
    /// 宁可少装、让用户点一下，也不要在 mods 目录里塞错东西。
    /// </summary>
    public static async Task<List<string>> InspectJarDependenciesAsync(string jarPath)
    {
        var result = new List<string>();
        if (!File.Exists(jarPath)) return result;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(jarPath);
            var entry = zip.GetEntry("fabric.mod.json");
            if (entry is not null)
            {
                using var stream = entry.Open();
                using var doc = await JsonDocument.ParseAsync(stream);
                if (doc.RootElement.TryGetProperty("depends", out var depends) &&
                    depends.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in depends.EnumerateObject())
                    {
                        var id = prop.Name;
                        if (id is "minecraft" or "java" or "fabricloader") continue;
                        result.Add(id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug("Depends", $"解析 {Path.GetFileName(jarPath)} 失败：{ex.Message}");
        }
        return result;
    }
}
