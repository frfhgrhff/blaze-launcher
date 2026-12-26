using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Quartzcraft.Services.Projection;

/// <summary>一张 16×16 的方块纹理（动画纹理只取第一帧）。</summary>
public sealed class BlockTex
{
    public int W { get; init; }
    public int H { get; init; }
    public byte[] Rgba { get; init; } = Array.Empty<byte>();
    public byte R { get; init; }
    public byte G { get; init; }
    public byte B { get; init; }
    /// <summary>不透明像素占比 —— 用来判断是不是「镂空」方块。</summary>
    public double Coverage { get; init; } = 1.0;

    /// <summary>最近邻采样，x/y 是 0..1 的纹理坐标。</summary>
    public int Sample(double u, double v)
    {
        var x = (int)(u * W);
        var y = (int)(v * H);
        if (x < 0) x = 0; else if (x >= W) x = W - 1;
        if (y < 0) y = 0; else if (y >= H) y = H - 1;
        var i = (y * W + x) * 4;
        if (Rgba[i + 3] < 24) return 0;   // 全透明像素当空气
        return (Rgba[i + 3] << 24) | (Rgba[i] << 16) | (Rgba[i + 1] << 8) | Rgba[i + 2];
    }
}

/// <summary>
/// 从官方客户端 jar 里取方块纹理。
/// jar 本身就是个 zip，assets/minecraft/textures/block/*.png 直接可读，
/// 所以「拉取官方资源包」不需要联网，也不用让用户额外下载材质包。
/// </summary>
public sealed class BlockTextures : IDisposable
{
    private readonly ZipArchive? _zip;
    private readonly string? _dir;
    private readonly HashSet<string> _available = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按文件名缓存解码结果（null = 这张贴图确实不存在）。</summary>
    private readonly Dictionary<string, BlockTex?> _files = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>按方块名缓存三个面（侧面 / 顶面 / 底面）的结果，省掉重复的候选链查找。</summary>
    private readonly Dictionary<string, BlockTex?[]> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

    public int TextureCount => _available.Count;
    public string? SourceJar { get; }
    /// <summary>实际解码成功的方块纹理数。</summary>
    public int LoadedCount => _files.Count(kv => kv.Value is not null);
    public bool IsEmpty => _zip is null && _dir is null;
    /// <summary>没找到贴图、只能用近似色（带一点噪点）凑数的方块种类数。</summary>
    public int MissingCount => _missing.Count;
    public IReadOnlyCollection<string> MissingNames => _missing;

    private BlockTextures(ZipArchive? zip, string? jar, string? dir)
    {
        _zip = zip;
        SourceJar = jar;
        _dir = dir;

        if (zip is not null)
        {
            const string prefix = "assets/minecraft/textures/block/";
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var name = entry.FullName[prefix.Length..];
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    _available.Add(name[..^4]);
            }

            // 末地传送门的真身在 entity/ 目录（游戏里是着色器渲染的），block/ 下没有
            const string entityPrefix = "assets/minecraft/textures/entity/";
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(entityPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                var name = entry.FullName[entityPrefix.Length..];
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                    (name.StartsWith("end_portal", StringComparison.OrdinalIgnoreCase) ||
                     name.StartsWith("end_gateway", StringComparison.OrdinalIgnoreCase)))
                    _available.Add("entity/" + name[..^4]);
            }
        }

        if (dir is not null && Directory.Exists(dir))
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.png"))
                _available.Add(Path.GetFileNameWithoutExtension(f));
        }
    }

    public static BlockTextures Open(string? jarPath, string? cacheDir = null)
    {
        ZipArchive? zip = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(jarPath) && File.Exists(jarPath))
                zip = ZipFile.OpenRead(jarPath);
        }
        catch { zip = null; }

        var dir = !string.IsNullOrWhiteSpace(cacheDir) && Directory.Exists(cacheDir) ? cacheDir : null;
        return new BlockTextures(zip, zip is null ? null : jarPath, dir);
    }

    /// <summary>离线可用性：jar 或缓存目录里至少有一张方块纹理。</summary>
    public static bool HasLocalTextures(string? jarPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath)) return false;
            using var zip = ZipFile.OpenRead(jarPath);
            return zip.Entries.Any(e => e.FullName.StartsWith("assets/minecraft/textures/block/", StringComparison.OrdinalIgnoreCase)
                                        && e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>在游戏目录里找原版客户端 jar：优先版本同名的，其次体积最大的那个。</summary>
    public static string? FindClientJar(string gameDir, string? versionId)
        => FindClientJar(new[] { gameDir }, versionId);

    public static string? FindClientJar(IEnumerable<string> gameDirs, string? versionId)
    {
        foreach (var dir in gameDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var found = FindIn(dir, versionId);
            if (found is not null) return found;
        }
        return null;
    }

    private static string? FindIn(string gameDir, string? versionId)
    {
        try
        {
            var versions = Path.Combine(gameDir, "versions");
            if (!Directory.Exists(versions)) return null;

            // 只认客户端 jar：服务端 jar 里没有 assets/minecraft/textures
            static bool IsClientJar(string path)
            {
                var file = Path.GetFileName(path);
                if (file.Contains("-server", StringComparison.OrdinalIgnoreCase)) return false;
                if (file.Contains("server", StringComparison.OrdinalIgnoreCase) && !file.Contains("client", StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }

            if (!string.IsNullOrEmpty(versionId))
            {
                var exact = Path.Combine(versions, versionId, versionId + ".jar");
                if (File.Exists(exact) && HasLocalTextures(exact)) return exact;
            }

            return Directory.EnumerateFiles(versions, "*.jar", SearchOption.AllDirectories)
                .Where(IsClientJar)
                .Select(f => new FileInfo(f))
                .Where(f => f.Length > 2 * 1024 * 1024)
                .OrderByDescending(f => f.Length)
                .Select(f => f.FullName)
                .FirstOrDefault(HasLocalTextures);
        }
        catch { return null; }
    }

    /// <summary>
    /// 取方块某一面的贴图。face：2 = 顶面，3 = 底面，其余当侧面。
    /// 找不到真贴图时返回一张按名字生成的噪点色块，保证渲染出来不是死白平面。
    /// </summary>
    public BlockTex? Get(string block, int face)
    {
        if (string.IsNullOrWhiteSpace(block)) return null;

        var slot = face switch { 2 => 1, 3 => 2, _ => 0 };
        if (!_blocks.TryGetValue(block, out var slots))
        {
            slots = new BlockTex?[3];
            _blocks[block] = slots;
        }
        if (slots[slot] is { } cached) return cached;

        var tex = Resolve(block, slot switch { 1 => 2, 2 => 3, _ => 0 });
        if (tex is null)
        {
            tex = Synthetic(block);
            _missing.Add(BlockShape.BaseName(block));
        }
        slots[slot] = tex;
        return tex;
    }

    private BlockTex? Resolve(string block, int face)
    {
        foreach (var candidate in Candidates(block, face))
        {
            if (string.IsNullOrEmpty(candidate)) continue;

            if (_files.TryGetValue(candidate, out var known))
            {
                // 已经确认这张不存在：继续试下一个候选。
                // （旧实现在这里直接 return null，导致同一种方块换个面就整块退化成近似色。）
                if (known is not null) return known;
                continue;
            }

            var tex = Load(candidate);
            _files[candidate] = tex;
            if (tex is not null) return tex;
        }
        return null;
    }

    private BlockTex? Load(string name)
    {
        if (!_available.Contains(name)) return null;
        byte[]? raw = null;

        try
        {
            // "entity/xxx" 形式的候选：去 entity 目录找（末地传送门等）
            var path = name.StartsWith("entity/", StringComparison.OrdinalIgnoreCase)
                ? $"assets/minecraft/textures/{name}.png"
                : $"assets/minecraft/textures/block/{name}.png";
            var entry = _zip?.GetEntry(path);
            if (entry is not null)
            {
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                raw = ms.ToArray();
            }
        }
        catch { raw = null; }

        if (raw is null && _dir is not null)
        {
            try
            {
                var file = Path.Combine(_dir, name + ".png");
                if (File.Exists(file)) raw = File.ReadAllBytes(file);
            }
            catch { }
        }

        if (raw is null) return null;

        try
        {
            var decoded = Png.Decode(raw);
            if (decoded is null) return null;

            var (w, h, rgba) = decoded.Value;
            // 动画纹理是 16×N，只取第一帧
            var fw = Math.Min(16, w);
            var fh = Math.Min(16, h);
            var crop = new byte[fw * fh * 4];
            long rs = 0, gs = 0, bs = 0, n = 0, opaque = 0;
            for (var y = 0; y < fh; y++)
            {
                Array.Copy(rgba, (y * w) * 4, crop, (y * fw) * 4, fw * 4);
                for (var x = 0; x < fw; x++)
                {
                    var i = (y * fw + x) * 4;
                    var a = crop[i + 3];
                    if (a < 24) continue;      // 透明像素不参与平均色，否则玻璃板会算成近黑色
                    rs += crop[i]; gs += crop[i + 1]; bs += crop[i + 2]; n++;
                    if (a > 200) opaque++;
                }
            }

            return new BlockTex
            {
                W = fw,
                H = fh,
                Rgba = crop,
                R = (byte)(n == 0 ? 128 : rs / n),
                G = (byte)(n == 0 ? 128 : gs / n),
                B = (byte)(n == 0 ? 128 : bs / n),
                Coverage = (double)opaque / Math.Max(1, fw * fh),
            };
        }
        catch { return null; }
    }

    /// <summary>把方块名翻译成候选纹理名，按优先级排列。</summary>
    private IEnumerable<string> Candidates(string block, int face)
    {
        var name = BlockShape.BaseName(block);
        if (name.Length == 0) yield break;

        switch (name)
        {
            case "grass_block":
                yield return face == 2 ? "grass_block_top" : face == 3 ? "dirt" : "grass_block_side";
                yield break;
            case "water" or "flowing_water" or "bubble_column": yield return "water_still"; yield break;
            case "lava" or "flowing_lava": yield return "lava_still"; yield break;
            case "soul_fire": yield return "soul_fire_0"; yield return "soul_fire_flame"; yield break;
            case "end_portal" or "end_gateway":
                // 星空贴图在 entity/ 目录，block/ 下没有同名文件
                yield return "entity/end_portal"; yield break;
            case "redstone_torch" or "redstone_wall_torch":
                yield return block.Contains("lit=false") ? "redstone_torch_off" : "redstone_torch";
                yield break;
            case "dropper":
                yield return face == 2 || face == 3 ? "dropper_front_vertical" : "dropper_front";
                yield break;
            case "dispenser":
                yield return face == 2 || face == 3 ? "dispenser_front_vertical" : "dispenser_front";
                yield return "dispenser";
                yield break;
            case "sticky_piston":
                yield return face == 2 ? "piston_top_sticky" : "piston_side";
                yield break;
            case "piston":
                yield return face == 2 ? "piston_top" : "piston_side";
                yield break;
            case "lava_cauldron" or "water_cauldron" or "powder_snow_cauldron" or "cauldron":
                yield return face == 2 ? "cauldron_top" : "cauldron_side";
                yield break;
            case "end_stone_bricks": yield return "end_stone_bricks"; yield break;
            case "redstone_wire": yield return "redstone_dust_dot"; yield break;
            case "rail": yield return "rail"; yield return "rail_normal"; yield break;
            case "powered_rail": yield return "powered_rail"; yield return "rail"; yield return "rail_normal"; yield break;
            case "detector_rail": yield return "detector_rail"; yield return "rail"; yield return "rail_normal"; yield break;
            case "activator_rail": yield return "activator_rail"; yield return "rail"; yield return "rail_normal"; yield break;
            case "grass" or "short_grass": yield return "short_grass"; yield return "grass"; yield break;
            case "chest" or "trapped_chest" or "ender_chest": yield return "oak_planks"; yield break;
            case "oak_wall_sign" or "oak_sign" or "oak_hanging_sign": yield return "oak_planks"; yield break;
            case "repeater":
                // 中继器只有顶面是自己的贴图（红色火把条），其余面都是平滑石头
                yield return face == 2 ? (block.Contains("powered=true") ? "repeater_on" : "repeater") : "smooth_stone";
                yield break;
            case "comparator":
                yield return face == 2 ? (block.Contains("powered=true") ? "comparator_on" : "comparator") : "smooth_stone";
                yield break;
            case "piston_head":
                yield return face == 2 || face == 3 ? "piston_top" : "piston_side";
                yield break;
            case "dirt_path": yield return face == 2 ? "dirt_path_top" : "dirt_path_side"; yield break;
            case "podzol": yield return face == 2 ? "podzol_top" : "podzol_side"; yield break;
            case "mycelium": yield return face == 2 ? "mycelium_top" : "mycelium_side"; yield break;
            case "farmland": yield return face == 2 ? "farmland" : "dirt"; yield break;
            case "crimson_nylium":
            case "warped_nylium":
                yield return face == 2 ? name : "netherrack";
                yield break;
            // 新版界面用的官方方块图标（基岩 / 金块 / 命令方块 / 远古残骸）
            case "command_block":
            case "repeating_command_block":
            case "chain_command_block":
                if (face == 2) { yield return name; yield break; }
                yield return name + "_front";
                yield return name + "_side";
                yield return name;
                yield break;
            case "ancient_debris":
                yield return face == 2 ? "ancient_debris_top" : "ancient_debris_side";
                yield break;
            case "gold_block":
                yield return "gold_block";
                yield break;
        }

        // 作物按生长阶段换贴图（wheat_stage3 之类），不然只能退化成近似色
        if (name is "wheat" or "carrots" or "potatoes" or "beetroots" or "nether_wart"
            or "sweet_berry_bush" or "torchflower_crop" or "attached_pumpkin_stem" or "attached_melon_stem")
        {
            var age = BlockShape.PropInt(block, "age", 0);
            yield return $"{name}_stage{Math.Clamp(age, 0, 7)}";
            yield return name;
            yield break;
        }

        yield return name;

        // 原木 / 菌柄：顶面另有 *_top
        if (name.EndsWith("_log", StringComparison.Ordinal) || name.EndsWith("_wood", StringComparison.Ordinal)
            || name.EndsWith("_stem", StringComparison.Ordinal) || name.EndsWith("_hyphae", StringComparison.Ordinal))
        {
            if (face is 2 or 3) yield return name + "_top";
            yield return name + "_side";
            yield break;
        }

        if (name.EndsWith("_pane", StringComparison.Ordinal))
        {
            var root = name[..^5];
            yield return root;
            yield return root + "_glass";
            yield break;
        }

        if (name.EndsWith("_carpet", StringComparison.Ordinal))
        {
            var root = name[..^7];
            yield return root + "_wool";
            yield return root;
            yield break;
        }

        if (name.EndsWith("_bed", StringComparison.Ordinal))
        {
            yield return name[..^4] + "_wool";
            yield break;
        }

        if (name.EndsWith("_door", StringComparison.Ordinal))
        {
            yield return name + "_top";
            yield return name + "_bottom";
            yield break;
        }

        if (name.EndsWith("_banner", StringComparison.Ordinal))
        {
            yield return name[..^7] + "_wool";
            yield break;
        }

        if (face == 2) yield return name + "_top";
        else if (face == 3) yield return name + "_bottom";
        else yield return name + "_side";

        if (name.EndsWith("_wall", StringComparison.Ordinal))
        {
            var root = name[..^5];
            yield return root;
            yield return root + "s";          // stone_brick_wall -> stone_bricks
            yield return root + "_block";
            yield break;
        }

        // 楼梯 / 台阶 / 栅栏 / 门之类：去掉后缀，回到基础方块
        foreach (var suffix in new[] { "_stairs", "_slab", "_fence_gate", "_fence", "_trapdoor", "_button", "_pressure_plate", "_sign", "_rail" })
        {
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var root = name[..^suffix.Length];
            yield return root;
            yield return root + "s";          // stone_brick_slab -> stone_bricks
            yield return root + "_planks";
            yield return root + "_block";
            if (face == 2) yield return root + "_top";
            yield break;
        }

        if (name.EndsWith("_planks", StringComparison.Ordinal)) yield break;
        yield return name + "_planks";
    }

    /// <summary>
    /// 原版有一批方块贴图是灰度图，颜色由代码乘上去（红石粉、草、树叶、水…）。
    /// 这里返回它们的染色值，0xFFFFFF 表示不染色。
    /// </summary>
    public static uint TintOf(string block)
    {
        var name = BlockShape.BaseName(block);
        if (name.Length == 0) return 0xFFFFFF;

        switch (name)
        {
            case "redstone_wire":
                return 0xD93A32;                     // 红石粉
            case "short_grass":
            case "grass":
            case "tall_grass":
            case "fern":
            case "large_fern":
            case "vine":
            case "lily_pad":
            case "bush":
            case "wildflowers":
            case "leaf_litter":
                return 0x79C05A;                     // 平原草色
            case "water":
            case "flowing_water":
                return 0x3F76E4;
            case "oak_leaves":
            case "jungle_leaves":
            case "acacia_leaves":
            case "dark_oak_leaves":
            case "mangrove_leaves":
            case "birch_leaves":
            case "spruce_leaves":
                return 0x59AE30;
        }

        if (name.EndsWith("_leaves", StringComparison.Ordinal)
            && name is not ("cherry_leaves" or "azalea_leaves" or "flowering_azalea_leaves" or "pale_oak_leaves"))
            return 0x59AE30;

        return 0xFFFFFF;
    }

    /// <summary>没有资源包时的近似色，保证即使 jar 缺失也能看出建筑轮廓。</summary>
    public static uint FallbackColor(string block)
    {
        var name = BlockShape.BaseName(block);

        if (name.Contains("grass") || name.Contains("leaves") || name.Contains("moss")) return 0xFF5F9B3E;
        if (name.Contains("water")) return 0xFF3A6BB5;
        if (name.Contains("lava")) return 0xFFD85A1E;
        if (name.Contains("sand")) return 0xFFDCCB92;
        if (name.Contains("dirt") || name.Contains("mud")) return 0xFF8B6541;
        if (name.Contains("stone") || name.Contains("cobble") || name.Contains("deepslate")) return 0xFF8A8A8A;
        if (name.Contains("wood") || name.Contains("planks") || name.Contains("log")) return 0xFF9C7A4D;
        if (name.Contains("glass") || name.Contains("pane")) return 0xFFA8D8E8;
        if (name.Contains("brick")) return 0xFF9A5340;
        if (name.Contains("copper")) return 0xFFB26A4A;
        if (name.Contains("gold")) return 0xFFE8C24A;
        if (name.Contains("iron")) return 0xFFC8C8C8;
        if (name.Contains("diamond")) return 0xFF4AD8D0;
        if (name.Contains("emerald")) return 0xFF3FC463;
        if (name.Contains("redstone")) return 0xFFB02020;
        if (name.Contains("netherrack")) return 0xFF6E2B2B;
        if (name.Contains("quartz")) return 0xFFEDE6DD;
        if (name.Contains("wool") || name.Contains("concrete")) return 0xFFD8D8D8;

        // 其余按名字散列出一个稳定但不刺眼的颜色
        var hash = 0;
        foreach (var c in name) hash = hash * 31 + c;
        var r = 96 + Math.Abs(hash / 7) % 96;
        var g = 96 + Math.Abs(hash / 13) % 96;
        var b = 96 + Math.Abs(hash / 29) % 96;
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    /// <summary>
    /// 给缺贴图的方块合成一张 16×16 噪点色块 —— 纯色平面在斜面上看起来像个洞，
    /// 加一点颗粒感至少能看出「这是个方块」。
    /// </summary>
    private static BlockTex Synthetic(string block)
    {
        var c = FallbackColor(block);
        var baseR = (int)((c >> 16) & 0xFF);
        var baseG = (int)((c >> 8) & 0xFF);
        var baseB = (int)(c & 0xFF);

        var seed = 2166136261u;
        foreach (var ch in BlockShape.BaseName(block)) seed = (seed ^ ch) * 16777619u;
        if (seed == 0) seed = 1;

            var rgba = new byte[16 * 16 * 4];
            for (var i = 0; i < 16 * 16; i++)
            {
                seed ^= seed << 13;
                seed ^= seed >> 17;
                seed ^= seed << 5;
                // 噪点要非常轻（±4%）：噪声太重会像坏掉的电视雪花，用户看着像「解析错了」
                var k = 0.96 + (seed % 1000) / 1000.0 * 0.08;

            rgba[i * 4] = (byte)Math.Clamp(baseR * k, 0, 255);
            rgba[i * 4 + 1] = (byte)Math.Clamp(baseG * k, 0, 255);
            rgba[i * 4 + 2] = (byte)Math.Clamp(baseB * k, 0, 255);
            rgba[i * 4 + 3] = 255;
        }

        return new BlockTex
        {
            W = 16,
            H = 16,
            Rgba = rgba,
            R = (byte)baseR,
            G = (byte)baseG,
            B = (byte)baseB,
            Coverage = 1.0,
        };
    }

    public void Dispose() => _zip?.Dispose();

    // ---------------------------------------------------------------- 联网拉取官方材质

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Quartzcraft/1.3");
        return c;
    }

    /// <summary>本地没有客户端 jar 时，按版本从官方资源镜像抓方块贴图并缓存到本地。</summary>
    /// <param name="blockNames">需要贴图的方块（minecraft:xxx 形式）</param>
    /// <param name="versionId">优先尝试的版本号，失败会退到几个稳定版本</param>
    /// <param name="cacheDir">缓存目录，一般是 QuartzcraftData/textures/block</param>
    public static async Task<int> PrefetchAsync(
        IEnumerable<string> blockNames,
        string? versionId,
        string cacheDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(cacheDir);

        // 先算出所有可能用到的纹理名，别去重的时候又漏了 _top/_side
        var wanted = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in blockNames)
        {
            var name = BlockShape.BaseName(raw);
            if (string.IsNullOrWhiteSpace(name)) continue;
            wanted.Add(name);

            if (name is "grass_block") { wanted.Add("grass_block_top"); wanted.Add("grass_block_side"); wanted.Add("dirt"); continue; }
            if (name is "water" or "flowing_water") { wanted.Add("water_still"); continue; }
            if (name is "lava" or "flowing_lava") { wanted.Add("lava_still"); continue; }
            if (name is "redstone_wire") { wanted.Add("redstone_dust_dot"); continue; }
            if (name is "rail") { wanted.Add("rail_normal"); continue; }

            if (name.EndsWith("_log") || name.EndsWith("_wood") || name.EndsWith("_stem") || name.EndsWith("_hyphae"))
            {
                wanted.Add(name + "_top");
                wanted.Add(name + "_side");
            }
            wanted.Add(name + "_top");
            wanted.Add(name + "_side");

            foreach (var suffix in new[] { "_stairs", "_slab", "_wall", "_fence_gate", "_fence", "_door", "_trapdoor", "_button", "_pressure_plate", "_sign", "_carpet", "_pane", "_bed", "_banner" })
            {
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                var root = name[..^suffix.Length];
                wanted.Add(root);
                wanted.Add(root + "s");
                wanted.Add(root + "_planks");
                wanted.Add(root + "_block");
                wanted.Add(root + "_wool");
                wanted.Add(root + "_glass");
                break;
            }
        }

        // 已经缓存过的跳过
        var todo = wanted.Where(n => !File.Exists(Path.Combine(cacheDir, n + ".png"))).ToList();
        if (todo.Count == 0) return 0;

        var versions = new List<string>();
        if (!string.IsNullOrWhiteSpace(versionId)) versions.Add(versionId!);
        foreach (var v in new[] { "1.21.4", "1.21.1", "1.20.1" })
            if (!versions.Contains(v)) versions.Add(v);

        var saved = 0;
        foreach (var v in versions)
        {
            var left = new List<string>();
            foreach (var name in todo)
            {
                if (ct.IsCancellationRequested) return saved;
                var url = $"https://assets.mcasset.cloud/{v}/assets/minecraft/textures/block/{name}.png";
                try
                {
                    using var resp = await Http.GetAsync(url, ct);
                    if (!resp.IsSuccessStatusCode) { left.Add(name); continue; }
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length < 64) { left.Add(name); continue; }
                    await File.WriteAllBytesAsync(Path.Combine(cacheDir, name + ".png"), bytes, ct);
                    saved++;
                }
                catch (OperationCanceledException) { throw; }
                catch { left.Add(name); }
            }
            todo = left;
            if (todo.Count == 0) break;
            log?.Invoke($"{v} 缺 {todo.Count} 张，换下一个版本再试");
        }

        return saved;
    }
}
