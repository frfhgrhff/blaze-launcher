using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>负责扫描 instances、合并继承链、解析规则、生成本地版本 JSON / 实例元数据。</summary>
public sealed class GameService
{
    private readonly DownloadService _download;

    public GameService(DownloadService download) => _download = download;

    public static string PlatformName => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
    public static string PlatformArch => System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    // ---------------------------------------------------------------- 扫描

    public List<McInstance> ScanInstances(string gameDir)
    {
        var result = new List<McInstance>();
        var versionsDir = Path.Combine(gameDir, "versions");
        if (!Directory.Exists(versionsDir)) return result;

        foreach (var dir in Directory.EnumerateDirectories(versionsDir))
        {
            try
            {
                var instance = BuildInstance(gameDir, dir);
                if (instance is not null) result.Add(instance);
            }
            catch (Exception ex)
            {
                Log.Warn("Scan", $"跳过损坏版本 {dir}：{ex.Message}");
            }
        }

        return result.OrderByDescending(i => i.ReleaseTime ?? DateTime.MinValue).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 从一个版本文件夹（versions/&lt;name&gt;/，内含 &lt;name&gt;.json）构建实例对象。
    /// 供常规扫描与「引用原位置」的外部版本扫描共用；目录不合法返回 null。
    /// </summary>
    public McInstance? BuildInstance(string gameDir, string dir, bool computeSize = true)
    {
        var name = Path.GetFileName(dir);
        var jsonPath = Path.Combine(dir, name + ".json");
        if (!File.Exists(jsonPath)) return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;

        var instance = new McInstance
        {
            Name = name,
            GameDir = gameDir,
            VersionId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? name : name,
            Type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "release" : "release",
            InheritsFrom = root.TryGetProperty("inheritsFrom", out var inhEl) ? inhEl.GetString() : null,
            ReleaseTime = root.TryGetProperty("releaseTime", out var rtEl) && rtEl.TryGetDateTime(out var rt) ? rt : null,
            LastModified = File.GetLastWriteTime(jsonPath),
            JavaVersion = root.TryGetProperty("javaVersion", out var jvEl) && jvEl.TryGetProperty("majorVersion", out var mjEl) && mjEl.TryGetInt32(out var mj)
                ? $"Java {mj}" : null,
            SizeBytes = computeSize ? TryDirectorySize(dir) : 0,
        };

        DetectLoaders(root, instance);

        // 关键：VersionId 必须是「真正的 Minecraft 版本」（1.21.1），而不是实例自己的名字。
        // 实例名（fabric-loader-0.20.1-1.21.1、fabric-probe 这些）在 Modrinth 上不是游戏版本，
        // 拿它当 game_versions 过滤会一条都匹配不到，最后装回一个和实例完全不兼容的模组。
        // 沿 inheritsFrom 一路向上找，最底层的那个 id 才是游戏版本。
        instance.VersionId = ResolveGameVersion(gameDir, instance.VersionId, instance.InheritsFrom) ?? instance.VersionId;

        var metaPath = instance.InstanceFile;
        var fallbackMetaPath = Paths.ExternalMetaFile(dir);
        if (!File.Exists(metaPath))
        {
            // 共享实例在原目录不可写时，元数据存在数据目录；优先读那里，原目录保持干净
            if (File.Exists(fallbackMetaPath)) metaPath = fallbackMetaPath;
        }
        if (File.Exists(metaPath))
        {
            var meta = Json.Load<InstanceMetadata>(metaPath);
            // 原目录里那份可能是别人写的空壳 / 只读的旧文件：读出来没有效内容就换备用那份
            if ((meta is null || string.IsNullOrWhiteSpace(meta.DisplayName)) &&
                !string.Equals(metaPath, fallbackMetaPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(fallbackMetaPath))
            {
                var alt = Json.Load<InstanceMetadata>(fallbackMetaPath);
                if (alt is not null && !string.IsNullOrWhiteSpace(alt.DisplayName)) meta = alt;
            }
            if (meta is not null)
            {
                instance.DisplayName = meta.DisplayName;
                instance.Description = meta.Description;
                instance.Group = string.IsNullOrWhiteSpace(meta.Group) ? null : meta.Group.Trim();
                instance.IconPath = string.IsNullOrEmpty(meta.Icon) ? null : Path.Combine(dir, meta.Icon);
                instance.BackgroundImage = string.IsNullOrEmpty(meta.Background) ? null : Path.Combine(dir, meta.Background);
                instance.JavaPath = meta.JavaPath;
                instance.MemoryMb = meta.MemoryMb;
                instance.ServerAddress = meta.ServerAddress;
                instance.Isolated = meta.Isolated;
                instance.WindowTitle = meta.WindowTitle;
                instance.JvmArgsOverride = meta.JvmArgs ?? new();
                instance.GameArgsOverride = meta.GameArgs ?? new();
                if (meta.LastLaunched is not null) instance.LastModified = meta.LastLaunched;
            }
        }

        if (instance.IconPath is null && File.Exists(instance.AutoIconPath))
            instance.IconPath = instance.AutoIconPath;

        instance.ModEnabled = LoadModStates(instance);
        return instance;
    }

    /// <summary>扫描一个外部版本文件夹（引用原位置导入），推断其游戏根目录并构建实例。</summary>
    public McInstance? ScanExternalVersion(string versionDir)
    {
        // versionDir 形如 <游戏根>/versions/<name>；有的版本直接放在根目录下没有 versions 一层
        var parentName = Path.GetFileName(Path.GetDirectoryName(versionDir)) ?? "";
        var gameDir = parentName.Equals("versions", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Path.GetDirectoryName(versionDir))!
            : Path.GetDirectoryName(versionDir)!;
        return BuildInstance(gameDir, versionDir);
    }

    private static void DetectLoaders(JsonElement root, McInstance instance)
    {
        var text = root.GetRawText();
        var loaders = new List<string>();

        if (root.TryGetProperty("inheritsFrom", out var inh) && inh.GetString() is { Length: > 0 } parent)
        {
            var idLower = parent.ToLowerInvariant();
            if (idLower.Contains("fabric")) loaders.Add("Fabric");
            else if (idLower.Contains("quilt")) loaders.Add("Quilt");
            else if (idLower.Contains("neoforge")) loaders.Add("NeoForge");
            else if (idLower.Contains("forge")) loaders.Add("Forge");
            else if (idLower.Contains("optifine")) loaders.Add("OptiFine");
        }

        if (loaders.Count == 0)
        {
            if (text.Contains("net.fabricmc.loader", StringComparison.Ordinal) || text.Contains("net.fabricmc.loader.impl.launch.knot.KnotClient", StringComparison.Ordinal)) loaders.Add("Fabric");
            if (text.Contains("org.quiltmc", StringComparison.Ordinal)) loaders.Add("Quilt");
            if (text.Contains("cpw.mods.modlauncher", StringComparison.Ordinal) || text.Contains("net.minecraftforge", StringComparison.Ordinal)) loaders.Add("Forge");
            if (text.Contains("net.neoforged.fml", StringComparison.Ordinal) || text.Contains("net.neoforged.bootstrap", StringComparison.Ordinal)) loaders.Add("NeoForge");
            if (text.Contains("optifine.OptiFine", StringComparison.Ordinal)) loaders.Add("OptiFine");
        }

        instance.Loaders = loaders.Distinct().ToList();
    }

    /// <summary>
    /// 沿 inheritsFrom 链找到真正的 Minecraft 游戏版本号。
    /// 例：fabric-probe → fabric-loader-0.20.1-1.21.1 → 1.21.1（返回 1.21.1）。
    /// 找不到时返回 null，调用方保留原值。
    /// </summary>
    private static string? ResolveGameVersion(string gameDir, string versionId, string? inheritsFrom)
    {
        var current = inheritsFrom;
        var last = inheritsFrom;
        var guard = 0;
        while (!string.IsNullOrEmpty(current) && guard++ < 16)
        {
            last = current;
            var jsonPath = Path.Combine(gameDir, "versions", current!, current + ".json");
            if (!File.Exists(jsonPath)) break;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                current = doc.RootElement.TryGetProperty("inheritsFrom", out var next) ? next.GetString() : null;
            }
            catch { break; }
        }

        // 有继承链时，最底层那个 id 就是游戏版本
        if (!string.IsNullOrWhiteSpace(last) && VersionClassifier.LooksLikeMinecraftVersion(last!))
            return last;

        // 没有继承链（自包含的 Fabric / Quilt 版本很常见）：
        // 这时 id 往往是「1.21.11-Fabric 0.19.3」这种自定义名，直接拿去查 Modrinth 一条都匹配不上。
        // 退一步：先从该版本的 libraries 里找 net.fabricmc:intermediary 这种带真实版本的坐标。
        var fromLibs = TryGetVersionFromLibraries(Path.Combine(gameDir, "versions", versionId, versionId + ".json"));
        if (fromLibs is not null) return fromLibs;

        // 最后从名字里解析（1.21.11-Fabric / fabric-1.21.11 / 1.21.11 都能认出来）
        return VersionClassifier.ExtractMinecraftVersion(versionId)
               ?? VersionClassifier.ExtractMinecraftVersion(last ?? "")
               ?? versionId;
    }

    /// <summary>
    /// 从版本 JSON 的 libraries 里推断真实 Minecraft 版本。
    ///
    /// Fabric / Quilt 的版本 JSON 一定会带 <c>net.fabricmc:intermediary:&lt;mc版本&gt;</c>
    /// （Quilt 是 <c>org.quiltmc:quilt-mappings</c> 或 hash 形式的 hashed-mojmap），
    /// 这是最可靠的版本来源——比解析实例名靠谱得多，遇到「1.21.11-Fabric 0.19.3」这类
    /// 自定义实例名时尤其重要。
    /// </summary>
    private static string? TryGetVersionFromLibraries(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (!doc.RootElement.TryGetProperty("libraries", out var libs) ||
                libs.ValueKind != JsonValueKind.Array) return null;

            foreach (var lib in libs.EnumerateArray())
            {
                if (!lib.TryGetProperty("name", out var nameEl)) continue;
                var name = nameEl.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;

                // group:artifact:version
                var parts = name.Split(':');
                if (parts.Length < 3) continue;
                var artifact = parts[1];
                var version = parts[2];

                if (artifact.Equals("intermediary", StringComparison.OrdinalIgnoreCase) ||
                    artifact.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
                    artifact.Equals("client", StringComparison.OrdinalIgnoreCase))
                {
                    if (VersionClassifier.LooksLikeMinecraftVersion(version)) return version;
                }
            }
        }
        catch { }
        return null;
    }

    private static long TryDirectorySize(string dir)
    {
        try
        {
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return total;
        }
        catch { return 0; }
    }

    private static Dictionary<string, bool> LoadModStates(McInstance instance)
    {
        var dict = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var modsDir = Path.Combine(instance.Dir, "mods");
            if (!Directory.Exists(modsDir)) return dict;
            foreach (var f in Directory.EnumerateFiles(modsDir))
            {
                var name = Path.GetFileName(f);
                if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                    dict[name[..name.LastIndexOf(".disabled", StringComparison.Ordinal)]] = false;
                else if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    dict[name] = true;
            }
        }
        catch { }
        return dict;
    }

    // ---------------------------------------------------------------- 合并

    public async Task<ResolvedVersion> ResolveAsync(McInstance instance, CancellationToken ct = default)
    {
        var chain = new List<McVersionJson>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = instance.Name;
        McVersionJson? top = null;

        while (!string.IsNullOrEmpty(current))
        {
            if (!seen.Add(current)) throw new InvalidDataException($"版本继承链存在循环：{current}");
            var jsonPath = Path.Combine(instance.GameDir, "versions", current, current + ".json");
            if (!File.Exists(jsonPath)) throw new FileNotFoundException($"缺少依赖版本：{current}（{jsonPath}）");
            // 必须 await using：DeserializeAsync 不会替你关流，继承链每解析一次就漏一个文件句柄
            await using var fs = File.OpenRead(jsonPath);
            var json = await JsonSerializer.DeserializeAsync<McVersionJson>(fs, Json.Options, ct)
                       ?? throw new InvalidDataException($"版本 JSON 解析失败：{jsonPath}");
            top ??= json;
            chain.Add(json);
            current = json.InheritsFrom;
        }

        var jarVersion = chain[^1].Id;
        var resolved = new ResolvedVersion
        {
            Id = instance.Name,
            JarVersion = jarVersion,
            BaseGameDir = instance.GameDir,
            Raw = top,
            JavaMajorVersion = chain.Where(c => c.JavaVersion is not null).Select(c => c.JavaVersion!.MajorVersion).DefaultIfEmpty(0).FirstOrDefault(),
        };

        var mergedJvm = new List<JsonArgument>();
        var mergedGame = new List<JsonArgument>();
        var legacyArgs = new List<string>();
        var libs = new List<MinecraftLibrary>();
        var libKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var json in chain)
        {
            if (!string.IsNullOrEmpty(json.MainClass)) resolved.MainClass = json.MainClass;
            if (json.AssetIndex is not null) resolved.AssetIndex = json.AssetIndex;
            if (json.Assets is not null) resolved.Assets = json.Assets;
            var client = json.Downloads is not null && json.Downloads.TryGetValue("client", out var c) ? c : null;
            resolved.ClientDownloads ??= client is null ? null : new Dictionary<string, McVersionJson.DownloadItemInfo> { ["client"] = client };

            if (json.Libraries is not null)
            {
                foreach (var lib in json.Libraries)
                {
                    if (!libKeys.Add(LibraryKey(lib))) continue;
                    libs.Add(lib);
                }
            }

            if (!string.IsNullOrEmpty(json.MinecraftArguments))
                legacyArgs = TokenizeArguments(json.MinecraftArguments);

            if (json.Arguments is not null)
            {
                if (json.Arguments.Jvm is not null) mergedJvm.AddRange(ParseArguments(json.Arguments.Jvm));
                if (json.Arguments.Game is not null) mergedGame.AddRange(ParseArguments(json.Arguments.Game));
            }
        }

        resolved.Libraries.AddRange(libs.Where(l => MatchesRules(l.Rules)));
        resolved.JvmArguments.AddRange(mergedJvm);
        resolved.GameArguments.AddRange(mergedGame);
        if (resolved.GameArguments.Count == 0 && legacyArgs.Count > 0)
            resolved.GameArguments.AddRange(legacyArgs.Select(a => new JsonArgument { Value = a }));

        if (resolved.JavaMajorVersion <= 0)
            resolved.JavaMajorVersion = GuessJavaVersion(jarVersion);

        if (string.IsNullOrEmpty(resolved.MainClass))
        {
            // Fabric 之类的老格式可能只有 mainClass；再兜底
            resolved.MainClass = "net.minecraft.client.main.Main";
        }

        return resolved;
    }

    private static string LibraryKey(MinecraftLibrary lib)
    {
        var parts = lib.Name.Split(':');
        if (parts.Length >= 4) return parts[0] + ":" + parts[1] + ":" + parts[3];
        return lib.Name;
    }

    public static bool MatchesRules(List<Rule>? rules)
    {
        if (rules is null || rules.Count == 0) return true;
        var allowed = false;
        foreach (var rule in rules)
        {
            if (!RuleMatches(rule)) continue;
            allowed = rule.IsAllow;
        }
        return allowed;
    }

    public static bool RuleMatches(Rule rule)
    {
        if (rule.Os is not null)
        {
            if (!string.IsNullOrEmpty(rule.Os.Name))
            {
                if (!string.Equals(rule.Os.Name, PlatformName, StringComparison.OrdinalIgnoreCase)) return false;
            }
            if (!string.IsNullOrEmpty(rule.Os.Arch))
            {
                var arch = PlatformArch;
                var want = rule.Os.Arch;
                if (rule.Os.Name == "osx" && want == "x86") want = "x64";
                if (!arch.Equals(want, StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        if (rule.Features is not null)
        {
            // 语义：features 里写成 true 表示「只有开启该特性时这条规则才成立」。
            // 本启动器不开启任何特性（不带 --demo、不带快速进入），
            // 所以只要出现 true 就直接判定不匹配；null / false 视为无约束。
            foreach (var feature in rule.Features)
                if (feature.Value == true) return false;
        }
        return true;
    }

    public static List<JsonArgument> ParseArguments(List<object> raw)
    {
        var list = new List<JsonArgument>();
        foreach (var item in raw)
        {
            switch (item)
            {
                case string s:
                    list.Add(new JsonArgument { Value = s });
                    break;
                case JsonElement { ValueKind: JsonValueKind.String } el:
                    list.Add(new JsonArgument { Value = el.GetString() });
                    break;
                case JsonElement { ValueKind: JsonValueKind.Object } obj:
                {
                    var arg = new JsonArgument();
                    if (obj.TryGetProperty("value", out var v))
                    {
                        if (v.ValueKind == JsonValueKind.String) arg.Value = v.GetString();
                        else if (v.ValueKind == JsonValueKind.Array) arg.Values = v.EnumerateArray().Select(x => x.GetString()).Where(x => x is not null).Select(x => x!).ToList();
                    }
                    if (obj.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array)
                        arg.Rules = JsonSerializer.Deserialize<List<Rule>>(r.GetRawText(), Json.Options);
                    list.Add(arg);
                    break;
                }
                case Dictionary<string, object> dict:
                {
                    var arg = new JsonArgument();
                    if (dict.TryGetValue("value", out var v))
                    {
                        if (v is string sv) arg.Value = sv;
                        else if (v is IEnumerable<object> arr) arg.Values = arr.OfType<string>().ToList();
                    }
                    if (dict.TryGetValue("rules", out var r) && r is JsonElement re)
                        arg.Rules = JsonSerializer.Deserialize<List<Rule>>(re.GetRawText(), Json.Options);
                    list.Add(arg);
                    break;
                }
            }
        }
        return list;
    }

    public static List<string> TokenizeArguments(string? args) =>
        string.IsNullOrWhiteSpace(args) ? new List<string>() : args.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    public static int GuessJavaVersion(string? mcVersion)
    {
        if (string.IsNullOrEmpty(mcVersion)) return 21;
        var core = mcVersion.Split('-')[0].Split('+')[0];
        if (!Version.TryParse(core, out var v))
            return 21;
        if (v.Major > 1) return 21;
        var minor = v.Minor;
        var patch = v.Build;
        if (minor > 20 || (minor == 20 && patch >= 5)) return 21;
        if (minor >= 18 || (minor == 17 && patch >= 1)) return 17;
        if (minor == 17 && patch == 0) return 16;
        if (minor >= 16) return 16;
        return 8;
    }

    // ---------------------------------------------------------------- 写回

    public bool SaveInstanceMetadata(McInstance instance)
    {
        var dir = instance.Dir;
        // 共享实例的原目录可能是只读的（别的启动器建的），建目录失败不该让整个保存挂掉
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { Log.Info("Instances", $"建实例目录失败（{ex.GetType().Name}），继续尝试写元数据"); }
        var meta = new InstanceMetadata
        {
            DisplayName = instance.DisplayName,
            Description = instance.Description,
            Group = instance.Group,
            Icon = instance.IconPath is not null && Paths.IsSubPath(dir, instance.IconPath) ? Path.GetRelativePath(dir, instance.IconPath) : null,
            Background = instance.BackgroundImage is not null && Paths.IsSubPath(dir, instance.BackgroundImage) ? Path.GetRelativePath(dir, instance.BackgroundImage) : null,
            JavaPath = instance.JavaPath,
            MemoryMb = instance.MemoryMb,
            ServerAddress = instance.ServerAddress,
            Isolated = instance.Isolated,
            WindowTitle = instance.WindowTitle,
            JvmArgs = instance.JvmArgsOverride,
            GameArgs = instance.GameArgsOverride,
            LastLaunched = instance.LastModified,
        };
        var saved = Json.Save(instance.InstanceFile, meta);
        if (saved) return true;
        // 共享实例：原目录可能被别的启动器占着 / 设成只读，quartzcraft.json 写不进去。
        // 这时把元数据存到数据目录，界面上的设置照样能保存，原目录也保持干净。
        if (!instance.IsExternal) return false;
        Log.Warn("Instances", $"原目录不可写，实例元数据改存数据目录：{dir}");
        try { Directory.CreateDirectory(Paths.ExternalMetaDir); } catch { }
        return Json.Save(Paths.ExternalMetaFile(dir), meta);
    }

    public static void SetModEnabled(McInstance instance, string fileName, bool enabled)
    {
        var modsDir = Path.Combine(instance.Dir, "mods");
        var enabledPath = Path.Combine(modsDir, fileName);
        var disabledPath = enabledPath + ".disabled";
        try
        {
            if (enabled)
            {
                if (File.Exists(disabledPath)) File.Move(disabledPath, enabledPath, true);
            }
            else
            {
                if (File.Exists(enabledPath)) File.Move(enabledPath, disabledPath, true);
            }
            instance.ModEnabled[fileName] = enabled;
        }
        catch (Exception ex)
        {
            Log.Warn("Mods", $"切换模组状态失败：{ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 额外：版本清单

    public async Task<VersionManifest> LoadManifestAsync(bool force = false, CancellationToken ct = default)
    {
        var cacheFile = Path.Combine(Paths.CacheDir, "version_manifest_v2.json");
        if (!force && File.Exists(cacheFile) && DateTime.Now - File.GetLastWriteTime(cacheFile) < TimeSpan.FromHours(3))
        {
            try
            {
                var cached = System.Text.Json.JsonSerializer.Deserialize<VersionManifest>(File.ReadAllText(cacheFile), Json.Options);
                if (cached?.Versions?.Count > 0) return cached;
            }
            catch { }
        }

        var text = await _download.GetStringAsync(VersionManifest.DefaultUrl, ct);
        var manifest = System.Text.Json.JsonSerializer.Deserialize<VersionManifest>(text, Json.Options)
                       ?? throw new InvalidDataException("版本清单解析失败");
        try { File.WriteAllText(cacheFile, text); } catch { }
        return manifest;
    }
}
