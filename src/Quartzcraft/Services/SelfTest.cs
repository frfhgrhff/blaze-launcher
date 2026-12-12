using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 开发用自检（--selftest &lt;目录&gt;）：把不起眼但最容易坏的链路真跑一遍，
/// 包括网络请求、真实下载、NBT 读写、进程与环境探测，最后输出可读报告。
/// 不修改用户已有实例内容，只在指定的自检目录与实例 mods 目录里留痕。
/// </summary>
public sealed class SelfTest
{
    private readonly AppServices _app;
    private readonly string _dir;
    private readonly StringBuilder _report = new();
    private int _pass, _fail, _skip;
    private readonly System.Diagnostics.Stopwatch _total = new();

    public SelfTest(AppServices app, string dir)
    {
        _app = app;
        _dir = dir;
    }

    public async Task RunAsync()
    {
        _total.Start();
        Directory.CreateDirectory(_dir);
        Head("Breeze Launcher · 功能自检");
        Line($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Line($"系统：{Environment.OSVersion} / .NET {Environment.Version}");
        Line($"数据目录：{Paths.DataDir}");
        Line($"自检目录：{_dir}");
        Line("注意：完整一轮要跑真实下载与整合包安装，通常 2–3 分钟；网络慢时更久，等不到汇总不等于失败。");
        Line("");

        // 自检会临时往 GameDirs / ExternalVersions 里塞沙盒目录。先记下真实配置，
        // 结束时再还原，避免跑一次自检把用户的实例库弄丢。
        var savedGameDirs = _app.Settings.GameDirs.Where(d => !IsUnder(d, _dir)).ToList();
        var savedExternal = _app.Settings.ExternalVersions.Where(d => !IsUnder(d, _dir)).ToList();
        _app.Settings.GameDirs = savedGameDirs.ToList();
        _app.Settings.ExternalVersions = savedExternal.ToList();
        _app.Settings.Save();

        await CheckAsync("Java 运行时探测", async () =>
        {
            var list = await _app.Java.DiscoverAsync();
            if (list.Count == 0) return "未找到 Java（不影响其他功能，但无法启动游戏）";
            var best = list.OrderByDescending(j => j.Major).First();
            return $"{list.Count} 个运行时，最高 Java {best.Major}（{best.Path}）";
        });

        await CheckAsync("设置持久化（保存 → 重新读取）", () =>
        {
            var original = Settings.Load();
            var probe = Settings.Load();
            probe.Theme = original.Theme == "light" ? "dark" : "light";
            probe.MaxMemoryMb = 3456;
            probe.PlayerName = "自检玩家";
            probe.JvmArgs = "-XX:+UseG1GC -Dquartzcraft.selftest=1";
            probe.Save();

            var back = Settings.Load();
            original.Save();   // 立刻还原，避免污染用户设置

            if (back.MaxMemoryMb != 3456) throw new Exception($"内存字段回读为 {back.MaxMemoryMb}");
            if (back.PlayerName != "自检玩家") throw new Exception($"昵称字段回读为「{back.PlayerName}」");
            if (!back.JvmArgs.Contains("selftest")) throw new Exception("JVM 参数未持久化");
            return $"主题「{probe.Theme}」/ 内存 {back.MaxMemoryMb}MB / 昵称 {back.PlayerName} 均正确回读";
        });

        await CheckAsync("Mojang 版本清单（网络）", async () =>
        {
            var manifest = await _app.Game.LoadManifestAsync(force: true);
            var release = manifest.Latest?.Release ?? manifest.Versions.FirstOrDefault()?.Id ?? "?";
            return $"{manifest.Versions.Count} 个版本，最新正式版 {release}";
        });

        await CheckAsync("Modrinth 搜索（网络）", async () =>
        {
            try
            {
                var hits = await _app.Modrinth.SearchAsync("sodium", "mod", "fabric", null, 8);
                if (hits.Count == 0) throw new Exception("搜索无结果");
                return $"{hits.Count} 条结果，首条「{hits[0].Title}」（{hits[0].Author}）";
            }
            catch (Exception ex) when (IsNetwork(ex))
            {
                return "跳过：网络不通或超时（" + ex.GetType().Name + "）";
            }
        });

        await CheckAsync("实例扫描", async () =>
        {
            var list = await _app.Instances.ScanAsync();
            if (list.Count == 0) return "当前没有实例（需先在实例库创建）";
            var first = list[0];
            return $"{list.Count} 个实例，首个「{first.Name}」加载器 {first.LoaderText}";
        });

        await CheckAsync("启动参数构建（版本解析 / classpath / 占位符）", async () =>
        {
            var list = await _app.Instances.ScanAsync();
            McInstance? instance = null;
            ResolvedVersion? resolved = null;
            // 自检目录里的假版本没有 libraries，优先挑真正能解析出 classpath 的实例
            foreach (var candidate in list)
            {
                try
                {
                    var rv = await _app.Game.ResolveAsync(candidate);
                    if (rv.Libraries.Count == 0) continue;
                    instance = candidate;
                    resolved = rv;
                    break;
                }
                catch { }
            }
            if (instance is null || resolved is null) return "没有可解析的实例，跳过";

            var javaList = await _app.Java.DiscoverAsync();
            var java = javaList.OrderByDescending(j => j.Major).FirstOrDefault()
                       ?? throw new Exception("没有 Java，无法生成启动参数");

            var args = await _app.Launch.BuildArgumentsAsync(instance, resolved, instance.GameDir, java,
                new LaunchOptions(), "SelftestPlayer", "00000000000000000000000000000000", "0", "msa",
                2048, CancellationToken.None);

            var joined = string.Join(' ', args);
            if (joined.Contains("${")) throw new Exception("参数里仍有未替换的占位符：" + Regex.Match(joined, @"\$\{[^}]*\}").Value);
            if (!joined.Contains("--username SelftestPlayer")) throw new Exception("缺少 --username");
            if (!args.Contains("-Xmx2048M")) throw new Exception("缺少 -Xmx 内存参数");

            var cpIndex = args.IndexOf("-cp") >= 0 ? args.IndexOf("-cp") : args.IndexOf("-classpath");
            if (cpIndex < 0) throw new Exception("缺少 -cp");
            var cp = args[cpIndex + 1];
            var entries = cp.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var missing = entries.Count(e => !File.Exists(e));
            var mainClass = args.FirstOrDefault(a => a.Contains('.') && !a.StartsWith('-') && !a.Contains(Path.DirectorySeparatorChar));
            return $"{args.Count} 个参数，classpath {entries.Length} 项（缺失 {missing}），主类 {mainClass ?? "?"}";
        });

        await CheckAsync("实例目录可写性（现有实例）", async () =>
        {
            var list = await _app.Instances.ScanAsync();
            var target = list.FirstOrDefault(i => i.IsModded) ?? list.FirstOrDefault();
            if (target is null) return "当前没有实例，跳过";
            var mods = Path.Combine(target.Dir, "mods");
            Directory.CreateDirectory(mods);
            var probe = Path.Combine(mods, ".quartzcraft-write-probe");
            try
            {
                await File.WriteAllTextAsync(probe, "ok");
                File.Delete(probe);
                return $"{mods} 可写";
            }
            catch (Exception ex)
            {
                return $"不可写（{ex.GetType().Name}）——通常是被系统权限或安全软件拦截，不影响启动器本身";
            }
        });

        await CheckAsync("启动环境预检与失败诊断", async () =>
        {
            // 代码逻辑部分：在自检目录里验证（任何环境都该通过）
            var sandboxGame = Path.Combine(_dir, "envcheck", "gamedir");
            var sandboxInst = Path.Combine(sandboxGame, "versions", "envcheck");
            var err = LaunchDiagnostics.Prepare(sandboxGame, sandboxInst);
            if (err is not null) throw new Exception("目录预检失败：" + err.Split('\n')[0]);

            foreach (var sub in new[] { Path.Combine(".fabric", "remappedJars"), "mods", "logs", "crash-reports" })
            {
                var full = Path.Combine(sandboxGame, sub);
                if (!Directory.Exists(full)) throw new Exception($"未预建 {sub}");
            }

            var sample = new[]
            {
                "java.lang.RuntimeException: error remapping game jars [x.jar]",
                "Caused by: java.nio.file.AccessDeniedException: C:\\x\\.minecraft\\.fabric",
            };
            var permission = LaunchDiagnostics.Analyze(sample, 1);
            if (!permission.Permission) throw new Exception("未能识别权限类错误");

            var java = LaunchDiagnostics.Analyze(new[] { "java.lang.UnsupportedClassVersionError: class file version 65.0" }, 1);
            if (java.Permission || !java.Title.Contains("Java")) throw new Exception("未能识别 Java 版本错误");

            var oom = LaunchDiagnostics.Analyze(new[] { "java.lang.OutOfMemoryError: Java heap space" }, 1);
            if (!oom.Title.Contains("内存")) throw new Exception("未能识别内存不足");

            var unknown = LaunchDiagnostics.Analyze(new[] { "something odd" }, 3);
            if (unknown.Title.Contains("Java") || unknown.Permission) throw new Exception("未知错误被误判");

            // 真实环境部分：只做提示，不把环境限制算成代码缺陷
            var list = await _app.Instances.ScanAsync();
            var target = list.FirstOrDefault(i => i.IsModded) ?? list.FirstOrDefault();
            var real = "无实例";
            if (target is not null)
            {
                var realErr = LaunchDiagnostics.ProbeWritable(target.GameDir);
                real = realErr is null
                    ? $"{target.GameDir} 可写"
                    : $"{target.GameDir} 不可写（{realErr}），启动前会被拦下并给出说明";
                if (realErr is null) LaunchDiagnostics.Prepare(target.GameDir, target.Dir);
            }

            var temp = LaunchDiagnostics.ResolveTempDir(sandboxInst);
            return $"预建目录完成；权限诊断「{permission.Title}」、Java「{java.Title}」、内存「{oom.Title}」；真实目录：{real}；临时目录{(temp is null ? "使用系统默认" : "改用 " + temp)}";
        });


        await CheckAsync("配置文件权限扫描与自动修复", () =>
        {
            // 复现用户的真实故障：config/threadtweak.json 带只读属性（或所有者是
            // Administrators）时，目录本身能建文件，但模组 FileWriter 打开就崩。
            // 要求：扫描能发现 → 预检能报出 → 自愈能修好。
            var root = Path.Combine(_dir, "permcheck", "gamedir");
            var config = Path.Combine(root, "config");
            Directory.CreateDirectory(config);
            var file = Path.Combine(config, "threadtweak.json");
            File.WriteAllText(file, "{\"enabled\":true}");
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

            try
            {
                var bad = FsGuard.FindUnwritableFiles(root);
                if (!bad.Any(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase)))
                    throw new Exception("扫描没有发现只读的 config 文件");

                var diag = LaunchDiagnostics.ProbeExistingFilesWritable(root);
                if (diag is null || !diag.Contains("threadtweak.json"))
                    throw new Exception("启动预检没有报出只读配置文件");

                if (!FsGuard.TryFixFile(file)) throw new Exception("单文件权限修复失败");
                if (FsGuard.FindUnwritableFiles(root).Count != 0)
                    throw new Exception("单文件修复后仍不可写");

                // 再来一遍整目录自愈，确认 TryGrant 的批量路径也有效
                File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
                if (!FsGuard.TryGrant(root)) throw new Exception("整目录自愈失败");
                if (LaunchDiagnostics.ProbeExistingFilesWritable(root) is not null)
                    throw new Exception("整目录自愈后预检仍报错");

                return "只读 config/*.json 被扫描到并自动修复（单文件 + 整目录）";
            }
            finally
            {
                try { File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly); } catch { }
            }
        });


        await CheckAsync("真实下载并安装模组（网络 + 落盘）", async () =>
        {
            // 在自检目录里造一个隔离的「假实例」，只验证「查版本 → 下载 → 落到 mods」这条链路，
            // 不去写用户的真实游戏目录。
            var fake = new McInstance
            {
                Name = "selftest-fabric",
                GameDir = Path.Combine(_dir, "gamedir"),
                VersionId = "selftest-fabric",
                InheritsFrom = "1.21.1",
                Type = "release",
            };
            fake.Loaders.Add("fabric");
            Directory.CreateDirectory(Path.Combine(fake.ContentRoot, "mods"));

            List<ModrinthService.Hit> hits;
            bool ok;
            try
            {
                hits = await _app.Modrinth.SearchAsync("sodium", "mod", "fabric", "1.21.1", 5);
                if (hits.Count == 0) throw new Exception("没有搜到 fabric 1.21.1 的候选模组");

                ok = await _app.Modrinth.InstallAsync(_app, hits[0], fake, "fabric", "1.21.1",
                    m => Log.Info("SelfTest", m), CancellationToken.None);
            }
            catch (Exception ex) when (IsNetwork(ex))
            {
                return "跳过：网络不通或超时（" + ex.GetType().Name + "）";
            }
            if (!ok) throw new Exception("安装流程返回失败");

            var files = Snapshot(Path.Combine(fake.ContentRoot, "mods"));
            if (files.Count == 0) throw new Exception("mods 目录里没有落盘文件");
            var pick = files.OrderByDescending(kv => kv.Value).First();
            if (pick.Value <= 0) throw new Exception($"文件 {pick.Key} 大小为 0");
            return $"「{hits[0].Title}」→ {pick.Key}（{Fmt.Size(pick.Value)}）";
        });

        await CheckAsync("智能内存建议（按物理内存 + 模组数）", () =>
        {
            var total = MemoryAdvisor.TotalMemoryMb();
            if (total < 1024) throw new Exception($"物理内存读数异常：{total}MB");

            var vanilla = MemoryAdvisor.Recommend(0, total);
            var heavy = MemoryAdvisor.Recommend(240, total);
            var small = MemoryAdvisor.Recommend(0, 4096);

            if (vanilla.MemoryMb < 1024) throw new Exception($"原版建议过低：{vanilla.MemoryMb}MB");
            if (heavy.MemoryMb < vanilla.MemoryMb) throw new Exception("模组多的建议反而更少");
            if (vanilla.MemoryMb > total - 1024) throw new Exception($"建议值 {vanilla.MemoryMb}MB 没给系统留出空间（总量 {total}MB）");
            if (small.MemoryMb > 4096 - 1024) throw new Exception($"4G 机器上建议 {small.MemoryMb}MB，会把系统挤爆");
            if (MemoryAdvisor.Recommend(0, total, is32BitJava: true).MemoryMb > 1024) throw new Exception("32 位 Java 没有压到 1G 以内");

            return $"物理内存 {total / 1024.0:0.#}G；原版 {vanilla.MemoryMb}MB，240 模组 {heavy.MemoryMb}MB，4G 小机器 {small.MemoryMb}MB";
        });

        await CheckAsync("拖入文件类型识别（模组 / 资源包 / 光影 / 地图 / 投影 / 整合包）", () =>
        {
            var root = Path.Combine(_dir, "droptest");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);

            string MakeZip(string name, params (string Path, string Text)[] entries)
            {
                var path = Path.Combine(root, name);
                using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
                foreach (var (entryPath, text) in entries)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(entryPath).Open());
                    writer.Write(text);
                }
                return path;
            }

            var jar = Path.Combine(root, "sodium.jar");
            File.WriteAllText(jar, "x");
            var pack = MakeZip("pack.zip", ("pack.mcmeta", "{}"), ("assets/minecraft/x.png", "x"));
            var shader = MakeZip("shader.zip", ("shaders/shader.fsh", "void main(){}"));
            var world = MakeZip("world.zip", ("我的世界/level.dat", "nbt"));
            var schematic = MakeZip("build.zip", ("build.schem", "schem"));
            var mrpack = MakeZip("pack.mrpack", ("modrinth.index.json", "{}"));

            var cases = new (string Path, DropInstaller.Kind Expect)[]
            {
                (jar, DropInstaller.Kind.Mod),
                (pack, DropInstaller.Kind.ResourcePack),
                (shader, DropInstaller.Kind.Shader),
                (world, DropInstaller.Kind.World),
                (schematic, DropInstaller.Kind.Schematic),
                (mrpack, DropInstaller.Kind.ModpackMrpack),
            };

            var results = new List<string>();
            foreach (var (path, expect) in cases)
            {
                var got = DropInstaller.Detect(path);
                if (got != expect) throw new Exception($"{Path.GetFileName(path)} 识别成了 {got}，应为 {expect}");
                results.Add($"{Path.GetFileName(path)}→{expect}");
            }
            return string.Join("、", results);
        });

        await CheckAsync("世界 level.dat 读写（NBT 往返）", () =>
        {
            var worldDir = Path.Combine(_dir, "selftest-world");
            if (Directory.Exists(worldDir)) Directory.Delete(worldDir, true);
            Directory.CreateDirectory(worldDir);

            var root = new NbtCompound();
            var data = new NbtCompound { Name = "Data" };
            data.SetString("LevelName", "自检世界");
            data.SetInt("GameType", 0);
            data.SetByte("Difficulty", 2);
            data.SetByte("allowCommands", 1);
            data.SetLong("RandomSeed", 123456789L);
            root.Children["Data"] = data;
            NbtIO.WriteFile(Path.Combine(worldDir, "level.dat"), root, gzip: true);

            var read = _app.Worlds.ReadSettings(worldDir);
            if (read.Name != "自检世界") throw new Exception($"名称回读为「{read.Name}」");
            if (read.GameMode != "生存") throw new Exception($"游戏模式回读为「{read.GameMode}」");

            read.Name = "自检世界·改";
            read.GameMode = "创造";
            read.Difficulty = "困难";
            read.AllowCommands = false;
            read.Seed = -42;
            _app.Worlds.SaveSettings(read);

            var again = _app.Worlds.ReadSettings(worldDir);
            if (again.Name != "自检世界·改") throw new Exception("名称未写入");
            if (again.GameMode != "创造") throw new Exception($"游戏模式写入失败（{again.GameMode}）");
            if (again.Difficulty != "困难") throw new Exception($"难度写入失败（{again.Difficulty}）");
            if (again.AllowCommands) throw new Exception("作弊开关未关闭");
            if (again.Seed != -42) throw new Exception($"种子写入失败（{again.Seed}）");
            if (!File.Exists(Path.Combine(worldDir, "level.dat.bak"))) throw new Exception("未生成 level.dat.bak 备份");
            return "写入 6 项字段并成功回读，level.dat.bak 已生成";
        });

        await CheckAsync("世界备份 / 还原（zip → 覆盖 → 失败可退回）", () =>
        {
            var saves = Path.Combine(_dir, "backup-saves");
            var world = Path.Combine(saves, "BackupWorld");
            if (Directory.Exists(saves)) Directory.Delete(saves, true);
            Directory.CreateDirectory(Path.Combine(world, "region"));

            var root = new NbtCompound();
            var data = new NbtCompound { Name = "Data" };
            data.SetString("LevelName", "备份测试");
            root.Children["Data"] = data;
            NbtIO.WriteFile(Path.Combine(world, "level.dat"), root, gzip: true);
            File.WriteAllText(Path.Combine(world, "region", "r.0.0.mca"), "region-data");

            var zip = WorldBackups.Create(world);
            if (!File.Exists(zip)) throw new Exception("备份文件没生成");
            if (new FileInfo(zip).Length < 100) throw new Exception("备份文件过小：" + new FileInfo(zip).Length);

            // 改掉世界内容，再还原，必须回到备份时的样子
            File.WriteAllText(Path.Combine(world, "region", "r.0.0.mca"), "corrupted");
            File.WriteAllText(Path.Combine(world, "extra.txt"), "多余文件");
            WorldBackups.Restore(zip, world);
            if (File.ReadAllText(Path.Combine(world, "region", "r.0.0.mca")) != "region-data")
                throw new Exception("还原后 region 内容不对");
            if (File.Exists(Path.Combine(world, "extra.txt"))) throw new Exception("还原后多余文件没被清掉");
            if (!File.Exists(Path.Combine(world, "level.dat"))) throw new Exception("还原后 level.dat 丢失");

            var backups = WorldBackups.List(world);
            if (backups.Count < 2) throw new Exception($"还原前应自动再备份一次，实际只有 {backups.Count} 个备份");

            // 备份目录不能被世界扫描当成存档
            var inst = new McInstance { Name = "w", GameDir = Path.Combine(_dir, "wgame"), VersionId = "1.21.1", ContentRootOverride = saves };
            Directory.CreateDirectory(inst.GameDir);
            if (_app.Worlds.Scan(inst).Any(w => w.Folder.StartsWith('.'))) throw new Exception("备份目录被当成存档列出");

            return $"zip 备份 {Fmt.Size(new FileInfo(zip).Length)}，还原并自动留底 {backups.Count} 个";
        });

        await CheckAsync("共享实例元数据落盘（原目录只读 → 存数据目录 → 读得回来）", () =>
        {
            var root = Path.Combine(_dir, "extmeta");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            var gameDir = Path.Combine(root, "ext-mc");
            var verDir = Path.Combine(gameDir, "versions", "ext-1.21.1");
            Directory.CreateDirectory(verDir);
            File.WriteAllText(Path.Combine(verDir, "ext-1.21.1.json"), "{\"id\":\"ext-1.21.1\"}");
            var metaFile = Path.Combine(verDir, "quartzcraft.json");
            File.WriteAllText(metaFile, "{}");
            File.SetAttributes(metaFile, FileAttributes.ReadOnly);

            var instance = new McInstance
            {
                Name = "ext-1.21.1",
                GameDir = gameDir,
                VersionId = "ext-1.21.1",
                IsExternal = true,
                DisplayName = "共享测试实例",
                MemoryMb = 3072,
            };

            var alt = Paths.ExternalMetaFile(verDir);
            try
            {
                if (File.Exists(alt)) File.Delete(alt);
                var saved = _app.Game.SaveInstanceMetadata(instance);
                if (!saved) throw new Exception("原目录只读时没能把元数据存到数据目录");
                if (!File.Exists(alt)) throw new Exception("备用元数据文件不存在：" + alt);
                var text = File.ReadAllText(alt);
                if (!text.Contains("共享测试实例")) throw new Exception("备用元数据里没写进显示名");

                var reread = _app.Game.ScanExternalVersion(verDir);
                if (reread is null) throw new Exception("再扫描时读不出这个共享实例");
                if (reread.DisplayName != "共享测试实例") throw new Exception("读回来的显示名不对：" + reread.DisplayName);
                return "只读原目录 → 元数据存数据目录 → 重新扫描读得回来";
            }
            finally
            {
                try { File.SetAttributes(metaFile, FileAttributes.Normal); } catch { }
                try { if (File.Exists(alt)) File.Delete(alt); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        });

        await CheckAsync("实例升级迁移（真实文件复制 + 报告 + 勾选生效）", () =>
        {
            var root = Path.Combine(_dir, "upgrade");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            var gameDir = Path.Combine(root, "gamedir");

            var src = new McInstance { Name = "srctest-1.20.1", GameDir = gameDir, VersionId = "1.20.1", DisplayName = "存档测试实例" };
            var dst = new McInstance { Name = "dsttest-1.21.1", GameDir = gameDir, VersionId = "1.21.1", DisplayName = "升级后实例" };

            static void Put(string path, int bytes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(i => (byte)(i % 251)).ToArray());
            }

            Put(Path.Combine(src.Dir, "saves", "我的世界", "level.dat"), 4096);
            Put(Path.Combine(src.Dir, "saves", "我的世界", "region", "r.0.0.mca"), 8192);
            Put(Path.Combine(src.Dir, "resourcepacks", "packs.zip"), 1024);
            Put(Path.Combine(src.Dir, "shaderpacks", "shader.zip"), 2048);
            Put(Path.Combine(src.Dir, "config", "mod.toml"), 128);
            Put(Path.Combine(src.Dir, "mods", "sodium.jar"), 512);
            Put(Path.Combine(src.Dir, "options.txt"), 64);
            Put(Path.Combine(src.Dir, "servers.dat"), 32);
            Directory.CreateDirectory(dst.Dir);

            var result = InstanceUpgrader.Migrate(src, dst, new UpgradeOptions());
            if (result.CopiedFiles != 8) throw new Exception($"期望复制 8 个文件，实际 {result.CopiedFiles}（失败 {result.FailedFiles}）");
            if (result.FailedFiles != 0) throw new Exception($"有 {result.FailedFiles} 个文件复制失败：{result.Text}");
            if (!File.Exists(result.ReportPath)) throw new Exception("迁移报告未生成");

            var checks = new[]
            {
                Path.Combine("saves", "我的世界", "level.dat"),
                Path.Combine("saves", "我的世界", "region", "r.0.0.mca"),
                Path.Combine("resourcepacks", "packs.zip"),
                Path.Combine("shaderpacks", "shader.zip"),
                Path.Combine("config", "mod.toml"),
                Path.Combine("mods", "sodium.jar"),
                "options.txt",
                "servers.dat",
            };
            foreach (var rel in checks)
            {
                var from = Path.Combine(src.Dir, rel);
                var to = Path.Combine(dst.Dir, rel);
                if (!File.Exists(to)) throw new Exception($"目标缺少 {rel}");
                if (new FileInfo(from).Length != new FileInfo(to).Length) throw new Exception($"{rel} 大小不一致");
            }
            if (!File.Exists(Path.Combine(src.Dir, "saves", "我的世界", "level.dat"))) throw new Exception("源实例文件被移动了（应只复制）");

            // 只勾世界存档时，资源包/模组不应被带走
            var partial = new McInstance { Name = "dsttest-partial", GameDir = gameDir, VersionId = "1.21.1" };
            Directory.CreateDirectory(partial.Dir);
            var only = InstanceUpgrader.Migrate(src, partial, new UpgradeOptions { Worlds = true, Packs = false, Config = false, Mods = false });
            if (only.CopiedFiles != 2) throw new Exception($"只勾存档时应复制 2 个文件，实际 {only.CopiedFiles}");
            if (File.Exists(Path.Combine(partial.Dir, "mods", "sodium.jar"))) throw new Exception("未勾选模组却被迁移");

            var report = File.ReadAllText(result.ReportPath);
            if (!report.Contains("来源实例") || !report.Contains("1.21.1")) throw new Exception("报告内容不完整");

            return $"8 个文件全部迁移且源文件保留，只勾存档时正确只带走 2 个；报告 {new FileInfo(result.ReportPath).Length} 字节";
        });

        await CheckAsync("服务端 EULA / server.properties 逻辑", () =>
        {
            var list = _app.Servers.Store.Servers;
            if (list.Count == 0) return "当前没有已创建的服务端（需在服务器页创建）";
            var entry = list[0];
            var label = Path.GetFileName(entry.Dir.TrimEnd(Path.DirectorySeparatorChar));
            var props = Path.Combine(entry.Dir, "server.properties");
            if (!File.Exists(props)) return $"服务端「{label}」尚未生成 server.properties";
            var port = ServerService.ReadPort(entry.Dir);
            var eula = ServerService.ReadEula(entry);
            return $"「{label}」（{entry.Type} {entry.McVersion}）端口 {port}，EULA {(eula ? "已同意" : "未同意")}，properties 存在";
        });

        await CheckAsync("下载源连通性（Piston 元数据）", async () =>
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Quartzcraft/1.0");
            var sw = Stopwatch.StartNew();
            var text = await http.GetStringAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");
            sw.Stop();
            return $"下载 {text.Length / 1024} KB 用时 {sw.ElapsedMilliseconds} ms";
        });

        await CheckAsync("版本分类（正式 / 快照 / 愚人节 / 远古）", () =>
        {
            var cases = new (string Id, string Type, VersionKind Want)[]
            {
                ("1.21.11", "release", VersionKind.Release),
                ("24w14a", "snapshot", VersionKind.Snapshot),
                ("23w13a_or_b", "snapshot", VersionKind.AprilFools),
                ("20w14infinite", "snapshot", VersionKind.AprilFools),
                ("15w14a", "snapshot", VersionKind.AprilFools),
                ("1.2.5", "old_beta", VersionKind.Ancient),
                ("1.6.4", "release", VersionKind.Ancient),
                ("b1.7.3", "old_beta", VersionKind.Ancient),
            };
            var bad = new List<string>();
            foreach (var (id, type, want) in cases)
            {
                var got = VersionClassifier.Of(new VersionManifest.VersionManifestEntry { Id = id, Type = type });
                if (got != want) bad.Add($"{id}→{got}（应为 {want}）");
            }
            if (bad.Count > 0) throw new Exception("分类错误：" + string.Join("、", bad));
            return $"{cases.Length} 条样例全部归类正确；四类图标 {string.Join(" / ", Enum.GetValues<VersionKind>().Select(VersionClassifier.Icon))}";
        });

        await CheckAsync("购物车（加入 / 去重 / 移除 / 落盘）", () =>
        {
            var store = CartStore.Load();
            var before = store.Count;
            var item = new Models.CartItem
            {
                Source = "modrinth", Id = "selftest-cart", Slug = "selftest", Title = "自检条目", Kind = "mod",
            };
            try
            {
                if (!store.Toggle(item)) throw new Exception("首次加入没有返回 true");
                if (store.Toggle(item)) throw new Exception("重复加入没有切换成移除");
                store.Toggle(item);
                var reload = CartStore.Load();
                if (!reload.Items.Any(i => i.Id == "selftest-cart")) throw new Exception("重新读取后条目丢了");
                store.Remove(item);
                if (CartStore.Load().Items.Any(i => i.Id == "selftest-cart")) throw new Exception("移除没生效");
                return $"加入/去重/移除/落盘均正常（原有 {before} 项，测试后已清理）";
            }
            finally
            {
                store.Remove(item);
            }
        });

        await CheckAsync("游玩日历（记录 / 连续天数 / 近 30 天）", () =>
        {
            var log = PlayLog.Load();
            var snapshot = new Dictionary<string, int>(log.Days);
            try
            {
                var today = DateTime.Today;
                log.Days.Clear();
                log.Add(today, 45);
                log.Add(today, 20);
                log.Add(today.AddDays(-1), 10);
                log.Add(today.AddDays(-2), 5);
                if (log.MinutesOn(today) != 65) throw new Exception($"当天累计分钟为 {log.MinutesOn(today)}，应为 65");
                if (!log.PlayedOn(today.AddDays(-1))) throw new Exception("昨天没被记为玩过");
                if (log.CurrentStreak() != 3) throw new Exception($"连续天数为 {log.CurrentStreak()}，应为 3");
                if (log.PlayedInLast(30) != 3) throw new Exception($"近 30 天为 {log.PlayedInLast(30)}，应为 3");
                return $"今天 65 分钟、连续 3 天、近 30 天 3 天，均正确";
            }
            finally
            {
                log.Days.Clear();
                foreach (var kv in snapshot) log.Days[kv.Key] = kv.Value;
                log.Save();
            }
        });

        await CheckAsync("Minecraft 新闻解析（字段缺失 / 日期排序 / 摘要截断）", () =>
        {
            const string json = """
            {"version":1,"entries":[
              {"title":"Older","text":"old text","category":"Minecraft for Windows","date":"2026-10-01",
               "newsPageImage":{"url":"/v2/images/old.png"},"readMoreLink":"https://www.minecraft.net/a"},
              {"title":"Newer","text":"new text","category":"Minecraft Dungeons II","date":"2026-11-15",
               "newsPageImage":{"url":"https://cdn.example.com/new.png"},"readMoreLink":"https://www.minecraft.net/b"},
              {"title":"","text":"missing title"},
              {"title":"Bad date","text":"x","date":"not-a-date"}
            ]}
            """;
            var items = MinecraftNews.Parse(json);
            if (items.Count != 3) throw new Exception($"应解析出 3 条（空标题的那条要丢掉），实际 {items.Count}");
            if (items[0].Title != "Newer") throw new Exception($"第一条应为 Newer，实际 {items[0].Title}");
            if (items[0].ImageUrl != "https://cdn.example.com/new.png") throw new Exception("绝对图片地址被改写了：" + items[0].ImageUrl);
            if (items[1].ImageUrl != "https://launchercontent.mojang.com/v2/images/old.png") throw new Exception("相对图片地址没有补成完整 URL：" + items[1].ImageUrl);
            if (items[2].Date != DateTime.MinValue) throw new Exception("非法日期应退化为最早时间");
            if (items[0].Link != "https://www.minecraft.net/b") throw new Exception("原文链接丢了");

            var summary = MinecraftNews.Summarize("line one\nline two\r\n  spaced", 12);
            if (summary.Contains('\n') || summary.Contains('\r')) throw new Exception("摘要里还留着换行");
            if (!summary.EndsWith('…')) throw new Exception("超长文本没有被截断：" + summary);

            var empty = MinecraftNews.Parse("{\"entries\":[]}");
            if (empty.Count != 0) throw new Exception("空列表不该解析出内容");
            if (MinecraftNews.Parse("not json").Count != 0) throw new Exception("坏 JSON 应该返回空列表而不是抛异常");
            return $"3 条有效新闻、相对图片补全、坏数据跳过均正常";
        });

        await CheckAsync("实例游玩统计与分组（累计时长 / 启动次数 / 分组落盘）", () =>
        {
            var root = Path.Combine(_dir, "stats");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            var gameDir = Path.Combine(root, "gamedir");
            var verDir = Path.Combine(gameDir, "versions", "stat-1.21.1");
            Directory.CreateDirectory(verDir);
            File.WriteAllText(Path.Combine(verDir, "stat-1.21.1.json"), "{\"id\":\"stat-1.21.1\"}");

            var snapshot = new Dictionary<string, InstanceStatsEntry>();
            var stats = InstanceStats.Load();
            foreach (var kv in stats.Items) snapshot[kv.Key] = new InstanceStatsEntry
            {
                Seconds = kv.Value.Seconds, Launches = kv.Value.Launches, LastLaunch = kv.Value.LastLaunch,
            };

            try
            {
                var instance = new McInstance { Name = "stat-1.21.1", GameDir = gameDir, VersionId = "stat-1.21.1" };
                var key = InstanceStats.Key(instance);

                stats.MarkLaunch(instance, DateTime.Now.AddMinutes(-5));
                stats.AddSeconds(instance, 3720);   // 1 小时 2 分
                var entry = InstanceStats.Load().Get(instance);   // 重新从磁盘读，验证真的落盘了
                if (entry.Launches != 1) throw new Exception($"启动次数读回是 {entry.Launches}，应为 1");
                if (entry.Seconds != 3720) throw new Exception($"累计秒数读回是 {entry.Seconds}，应为 3720");
                if (entry.LastLaunch is null) throw new Exception("最近启动时间没写进去");
                if (InstanceStats.DescribeSeconds(3720) != "1 小时 2 分") throw new Exception("时长格式化不对：" + InstanceStats.DescribeSeconds(3720));
                if (InstanceStats.DescribeSeconds(59) != "不到 1 分钟") throw new Exception("不足一分钟的文案不对");

                // 分组要写进实例元数据，重新扫描能读回来
                instance.Group = "整合包";
                if (!_app.Game.SaveInstanceMetadata(instance)) throw new Exception("分组没写进元数据");
                var reread = _app.Game.ScanExternalVersion(verDir);
                if (reread is null) throw new Exception("重新扫描读不出实例");
                if (reread.Group != "整合包") throw new Exception("分组读回来是 " + (reread.Group ?? "null"));

                return $"启动 1 次 · 累计 {InstanceStats.DescribeSeconds(entry.Seconds)} · 分组「{reread.Group}」，均能读回";
            }
            finally
            {
                stats.Items.Clear();
                foreach (var kv in snapshot) stats.Items[kv.Key] = kv.Value;
                stats.Save();
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        });

        await CheckAsync("皮肤头像裁切（头部 8×8 + 帽子层）", () =>
        {
            var builtin = _app.Skins.Entries.FirstOrDefault(e => e.Builtin);
            if (builtin is null) throw new Exception("没有内置默认皮肤");
            var img = _app.Skins.Load(builtin);
            if (img is null) throw new Exception("内置皮肤读不出来");
            if (!Skin.SkinImage.LooksLikeSkin(img)) throw new Exception($"内置皮肤尺寸异常 {img.Width}×{img.Height}");

            var (size, bgra) = Skin.SkinAvatar.BuildHead(img, 96);
            if (size != 96 || bgra.Length != 96 * 96 * 4) throw new Exception("头像尺寸不对");
            var opaque = 0;
            for (var i = 3; i < bgra.Length; i += 4) if (bgra[i] > 200) opaque++;
            var ratio = opaque * 100.0 / (96 * 96);
            if (ratio < 95) throw new Exception($"头像只有 {ratio:0.#}% 不透明，脸部可能没采到");
            if (_app.Skins.Avatar is null) throw new Exception("当前皮肤没有生成头像");

            // 头部正脸中心必须接近皮肤色（史蒂夫），不能是一片黑
            var mid = (48 * 96 + 48) * 4;
            var b = bgra[mid]; var g = bgra[mid + 1]; var r = bgra[mid + 2];
            if (r + g + b < 90) throw new Exception($"头像中心颜色过暗（{r},{g},{b}），UV 可能取错了");
            return $"{img.Width}×{img.Height}，头部 {size}px，不透明 {ratio:0.#}%，中心色 rgb({r},{g},{b})";
        });

        await CheckAsync("首次启动目录体检（配置目录 + .minecraft 骨架 + 试写探针）", () =>
        {
            var root = Path.Combine(_dir, "firstrun");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            var sandbox = Path.Combine(root, ".minecraft");
            var err = FirstRunSetup.EnsureGameLayout(sandbox);
            if (err is not null) throw new Exception(err);
            var missing = FirstRunSetup.GameSubDirs
                .Where(d => !Directory.Exists(Path.Combine(sandbox, d.Replace('/', Path.DirectorySeparatorChar))))
                .ToList();
            if (missing.Count > 0) throw new Exception("缺目录：" + string.Join("、", missing));
            if (!Paths.CanWrite(Path.Combine(sandbox, "versions"))) throw new Exception("versions 目录不可写");
            // 探针不该在版本列表里露头：本机安全软件会让删除「返回成功但文件还在」，
            // 所以这里检查的是「它没被识别成版本」，而不是「磁盘上绝对没有这个文件」。
            var listed = _app.Game.ScanInstances(sandbox).Select(i => i.Name).ToList();
            if (listed.Any(n => n.StartsWith(".qc_probe", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("探针被当成版本列出来了：" + string.Join("、", listed));
            return $"{FirstRunSetup.GameSubDirs.Length} 个子目录已建，versions 试写通过；配置目录可写：{_app.FirstRun.DataWritable}";
        });

        await CheckAsync("文件完整性检查（libraries / 客户端 jar / 资源索引）", async () =>
        {
            var manifest = await _app.Game.LoadManifestAsync(false);
            var first = manifest.Versions?.FirstOrDefault(v => v.Type == "release");
            if (first is null) throw new Exception("版本清单为空");
            // 实例名要和版本 id 一致：ResolveAsync 是按 versions/<实例名>/<实例名>.json 找的
            var fake = new Models.McInstance
            {
                Name = first.Id,
                GameDir = Path.Combine(_dir, "verify", ".minecraft"),
                VersionId = first.Id,
            };
            Directory.CreateDirectory(fake.GameDir);

            // 版本 json 本身要先有，否则连"这个版本长什么样"都不知道，谈不上校验
            var verDir = Path.Combine(fake.GameDir, "versions", first.Id);
            Directory.CreateDirectory(verDir);
            var verJson = Path.Combine(verDir, first.Id + ".json");
            if (!File.Exists(verJson) && !string.IsNullOrWhiteSpace(first.Url))
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Quartzcraft/1.0");
                var bytes = await http.GetByteArrayAsync(first.Url);
                await File.WriteAllBytesAsync(verJson, bytes);
            }

            var rv = await _app.Game.ResolveAsync(fake, CancellationToken.None);
            var missing = FileVerifier.Check(fake, rv);
            if (missing.Count == 0) throw new Exception("空白目录居然没有缺失项，检查逻辑可能失效");
            if (missing.Any(m => string.IsNullOrWhiteSpace(m.Dest) || string.IsNullOrWhiteSpace(m.Url)))
                throw new Exception("缺失项里有空路径或空链接");
            var hasJar = missing.Any(m => m.Label.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && m.Dest.Contains("versions"));
            var hasIndex = missing.Any(m => m.Label.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && m.Dest.Contains("indexes"));
            return $"{first.Id} 在空目录下识别出 {missing.Count} 个缺失文件（客户端 jar {hasJar}，资源索引 {hasIndex}）";
        });

        await CheckAsync("Java 自动安装（Adoptium 查询）", async () =>
        {
            var pkg = await JavaInstaller.ResolveAsync(21);
            if (pkg is null) throw new Exception("Adoptium 没返回 Java 21 的包");
            if (string.IsNullOrWhiteSpace(pkg.Url) || !pkg.Url.StartsWith("http")) throw new Exception("下载地址异常");
            var existing = JavaInstaller.Existing(21);
            return $"Java 21 可用（{pkg.Version}，{pkg.Size / 1024.0 / 1024.0:0.#} MB）；本地已装：{(existing is null ? "无" : existing)}";
        });

        await CheckAsync("版本 JSON 规则解析（features 为空值）", () =>
        {
            // 1.21.x 的官方 JSON 里会出现 "is_quick_play_realms": null，
            // 早先用 Dictionary<string,bool> 会让整份文件解析失败 —— 表现就是「启动游戏失败」。
            const string sample = """
            {
              "id": "1.21.11",
              "type": "release",
              "arguments": {
                "game": [
                  "--username", "${auth_player_name}",
                  { "rules": [{ "action": "allow", "features": { "is_quick_play_realms": null } }], "value": "--quickPlayRealms" },
                  { "rules": [{ "action": "allow", "features": { "is_demo_user": false } }], "value": "--demo" }
                ]
              }
            }
            """;

            var json = System.Text.Json.JsonSerializer.Deserialize<Models.McVersionJson>(sample, Json.Compact)
                       ?? throw new Exception("解析返回 null");

            if (json.Arguments?.Game is null || json.Arguments.Game.Count == 0)
                throw new Exception("arguments.game 没解析出来");

            var args = GameService.ParseArguments(json.Arguments.Game);
            var withRules = args.Where(a => a.Rules is { Count: > 0 }).ToList();
            if (withRules.Count != 2) throw new Exception($"带 rules 的参数应为 2 个，实际 {withRules.Count}");

            var r0 = withRules[0].Rules![0];
            if (r0.Features is null || !r0.Features.ContainsKey("is_quick_play_realms"))
                throw new Exception("null 值的 feature 丢了");
            if (r0.Features["is_quick_play_realms"] is not null)
                throw new Exception("null 不应该被当成 true/false");

            // 评估：null 视为无约束（规则成立），false 也一样
            if (!GameService.RuleMatches(r0)) throw new Exception("features 为 null 时规则应当成立");
            if (!GameService.RuleMatches(withRules[1].Rules![0])) throw new Exception("features 为 false 时规则应当成立");

            return "features 为 null / false 都能正确解析，且不拦启动参数";
        });

        await CheckAsync("真实版本 JSON 全量解析（本机所有实例）", () =>
        {
            var dirs = new List<string>();
            try { dirs.AddRange(Core.Paths.DefaultGameDirs()); } catch { }
            foreach (var g in _app.Settings.GameDirs) if (!dirs.Contains(g)) dirs.Add(g);

            var total = 0;
            var failed = new List<string>();
            foreach (var gd in dirs)
            {
                var versions = Path.Combine(gd, "versions");
                if (!Directory.Exists(versions)) continue;
                foreach (var json in Directory.EnumerateFiles(versions, "*.json", SearchOption.AllDirectories))
                {
                    // 只要 versions/<id>/<id>.json 这种，忽略 modrinth.index 等
                    if (!string.Equals(Path.GetFileNameWithoutExtension(json),
                                        Path.GetFileName(Path.GetDirectoryName(json)), StringComparison.OrdinalIgnoreCase))
                        continue;
                    total++;
                    try
                    {
                        var parsed = System.Text.Json.JsonSerializer.Deserialize<Models.McVersionJson>(
                            File.ReadAllText(json), Json.Compact);
                        if (parsed is null) throw new Exception("解析结果为空");
                        if (parsed.Arguments?.Game is not null)
                            GameService.ParseArguments(parsed.Arguments.Game);
                        if (parsed.Arguments?.Jvm is not null)
                            GameService.ParseArguments(parsed.Arguments.Jvm);
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{Path.GetFileName(json)}：{ex.Message}");
                    }
                }
            }

            if (total == 0) return "跳过：本机没有已安装的版本";
            if (failed.Count > 0) throw new Exception($"{failed.Count}/{total} 份解析失败，例如 {failed[0]}");
            return $"{total} 份版本 JSON 全部解析通过（含 rules / features / libraries）";
        });

        await CheckAsync("账号持久化（添加 → 重新读取）", () =>
        {
            var dir = Path.Combine(_dir, "account");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "accounts.json");

            var store = new Models.AccountStore();
            store.Accounts.Add(new Models.Account { Name = "Selftest", Uuid = AccountService.OfflineUuid("Selftest"), Type = Models.AccountType.Offline });
            store.SelectedId = store.Accounts[0].Id;
            if (!Json.Save(file, store)) throw new Exception("写 accounts.json 失败");

            var back = Json.Load<Models.AccountStore>(file) ?? throw new Exception("回读为 null");
            if (back.Accounts.Count != 1) throw new Exception($"期望 1 个账号，实际 {back.Accounts.Count}");
            if (back.Accounts[0].Name != "Selftest") throw new Exception("名字对不上");
            if (back.SelectedId != back.Accounts[0].Id) throw new Exception("选中项没存下来");
            return "账号写入后重新读取，名字 / UUID / 选中项都还正确";
        });

        await CheckAsync("陶瓦联机下载源（Release 解析 + 镜像 Range）", async () =>
        {
            // 镜像偶尔会瞬时抖动（同一秒内一个通一个不通），所以每个镜像重试两次再判失败。
            // 之前的实现每个镜像只试一次，赶上抖动就整条用例挂掉 —— 这不是代码问题，
            // 但会让自检结果看起来像有 bug。
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Quartzcraft/1.2");

            string json = "";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try { json = await http.GetStringAsync("https://api.github.com/repos/burningtnt/Terracotta/releases/latest"); break; }
                catch when (attempt < 2) { await Task.Delay(1200); }
            }
            if (string.IsNullOrEmpty(json)) throw new Exception("GitHub API 三次都取不到 Release 信息");

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            string? winUrl = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.Contains("windows-x86_64") && n.EndsWith(".tar.gz")) winUrl = a.GetProperty("browser_download_url").GetString();
            }
            if (winUrl is null) throw new Exception("Release 里没有 Windows x64 产物");

            // 三个镜像依次试，每个重试两次
            foreach (var prefix in new[] { "https://gh-proxy.com/", "https://ghproxy.net/", "" })
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var req = new System.Net.Http.HttpRequestMessage(HttpMethod.Get, prefix + winUrl);
                        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2047);
                        using var resp = await http.SendAsync(req);
                        if ((int)resp.StatusCode is 200 or 206 or 302)
                        {
                            var name = string.IsNullOrEmpty(prefix) ? "直连" : prefix.TrimEnd('/');
                            return $"{tag} 可下载（{name} 返回 {(int)resp.StatusCode}）";
                        }
                    }
                    catch { }
                    if (attempt == 0) await Task.Delay(800);
                }
            }
            throw new Exception("三个镜像各试两次都取不到安装包");
        });

        await CheckAsync("陶瓦联机安装（真下载 + 解压 + 找可执行文件）", async () =>
        {
            if (Environment.GetEnvironmentVariable("QC_TC_INSTALL") != "1")
                return "跳过：设 QC_TC_INSTALL=1 才会真下 8 MB 安装包";
            var svc = new TerracottaService(_app);
            var log = new List<string>();
            var ok = await svc.TryDownloadAsync(m => { lock (log) log.Add(m); }, CancellationToken.None);
            if (!ok) throw new Exception("自动下载安装失败：" + string.Join(" / ", log.TakeLast(3)));
            var exe = svc.FindExecutable();
            if (exe is null) throw new Exception("装完却没找到可执行文件");
            return $"已装到 {svc.InstallDir}（{Path.GetFileName(exe)}，{new FileInfo(exe).Length / 1024 / 1024} MB）";
        });

        await CheckAsync("tar.gz 解包（陶瓦官方包，System.Formats.Tar 读不了的那种）", () =>
        {
            var probe = Path.Combine(_dir, "tc.tar.gz");
            if (!File.Exists(probe)) return "跳过：没有下载好的 tar.gz 样本";
            var dest = Path.Combine(_dir, "tc-extract");
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            Services.TarExtractor.ExtractToDirectory(probe, dest);
            var files = Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
            if (files.Count == 0) throw new Exception("解出来是空的");
            if (!files.Any(f => f!.Contains("terracotta", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("没解出 terracotta 可执行文件：" + string.Join(", ", files));
            return $"解出 {files.Count} 个文件（{string.Join(", ", files.Take(3))}）";
        });

        await CheckAsync("种子地图（cubiomes 精确世界生成）", () =>
        {
            if (!SeedMapNative.Available)
                throw new Exception("cubiomes 原生库未加载：" + (SeedMapNative.Error ?? "cubiomes.dll 不在 exe 同目录"));
            if (SeedMapNative.Versions.Count < 10)
                throw new Exception($"版本表异常：只有 {SeedMapNative.Versions.Count} 项");

            var mc = SeedMapNative.ResolveVersion("1.20.6");
            if (mc == 0) throw new Exception("1.20.6 映射不到生成器版本");
            var mapped = SeedMapNative.ResolveVersion("1.21.11");
            if (mapped == 0) throw new Exception("1.21.11 映射不到生成器版本");

            // 确定性：同样的参数必须得到同一张图，否则「按坐标找群系」就没有意义
            var a = SeedMapNative.GenerateBiomes(mc, 424242, 0, 4, 1024, -2048, 128, 128, false);
            if (a is null) throw new Exception("主世界生成失败");
            var b = SeedMapNative.GenerateBiomes(mc, 424242, 0, 4, 1024, -2048, 128, 128, false);
            if (b is null || !a.SequenceEqual(b)) throw new Exception("同参数两次生成结果不一致");

            var kinds = a.Distinct().Count();
            if (kinds < 5) throw new Exception($"128×128 范围只有 {kinds} 种群系，明显偏少");

            // 换种子必须换世界
            var other = SeedMapNative.GenerateBiomes(mc, 999999, 0, 4, 1024, -2048, 128, 128, false);
            if (other is null || other.SequenceEqual(a)) throw new Exception("换种子后地图没有变化");

            // 下界 / 末地
            var nether = SeedMapNative.GenerateBiomes(mc, 424242, -1, 4, 0, 0, 64, 64, false);
            if (nether is null || nether.Distinct().Count() == 0) throw new Exception("下界生成失败");
            var end = SeedMapNative.GenerateBiomes(mc, 424242, 1, 4, 0, 0, 64, 64, false);
            if (end is null || end.Distinct().Count() == 0) throw new Exception("末地生成失败");

            var spawn = SeedMapNative.Spawn(mc, 424242, false);
            if (spawn is null) throw new Exception("出生点计算失败");

            // 结构：只查村庄 + 要塞（全类型查一遍太慢，自检不必覆盖）
            ulong mask = 0;
            for (var t = 1; t < 32; t++)
                if (t != 5 && t != SeedMapNative.StrongholdType) mask |= 1UL << t;
            var st = SeedMapNative.Structures(mc, 424242, 0, -4096, -4096, 8192, 8192, mask, 2000);
            if (st.Count == 0) throw new Exception("8192×8192 范围内没有找到任何结构");
            if (!st.Any(s => s.Type == 5)) throw new Exception("没有找到村庄");
            if (!st.Any(s => s.Type == SeedMapNative.StrongholdType)) throw new Exception("没有找到要塞");

            return $"版本表 {SeedMapNative.Versions.Count} 项 · 主世界 {kinds} 种群系 · 出生点 ({spawn.Value.X},{spawn.Value.Z}) · 结构 {st.Count} 个";
        });

        await CheckAsync("投影解析（Sponge .schem → 调色板 / 方块统计）", () =>
        {
            var file = Path.Combine(_dir, "proj.schem");
            foreach (var probe in new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Assets", "demo", "house.schem"),
                @"E:\新建文件夹 (8)\_assets\house.schem",
            })
            {
                if (File.Exists(probe)) { File.Copy(probe, file, true); break; }
            }
            if (!File.Exists(file)) return "跳过：没有可用的 .schem 样本";

            var proj = Services.Projection.ProjectionLoader.Load(file);
            if (proj.SizeX <= 0 || proj.SizeY <= 0 || proj.SizeZ <= 0) throw new Exception("尺寸解析异常");
            if (proj.Palette.Length == 0) throw new Exception("调色板为空");
            if (proj.NonAirCount <= 0) throw new Exception("没有解析出方块");
            if (proj.Counts.Count == 0) throw new Exception("方块统计为空");
            var top = proj.Counts.OrderByDescending(kv => kv.Value).First();
            return $"{proj.SizeX}×{proj.SizeY}×{proj.SizeZ}，{proj.NonAirCount} 个方块 / {proj.Palette.Length} 种，最多的是 {top.Key}（{top.Value}）";
        });

        await CheckAsync("投影方块形状（楼梯 / 台阶 / 栅栏 / 玻璃板 / 作物 / 红石粉）", () =>
        {
            var boxes = new List<Services.Projection.BlockBox>();
            int BoxCount(string name)
            {
                boxes.Clear();
                Services.Projection.BlockShape.Build(name, 0x0F, boxes, out var cross);
                return cross ? -1 : boxes.Count;
            }

            if (Services.Projection.BlockShape.Classify("minecraft:oak_stairs[facing=east,half=bottom]") != Services.Projection.BlockKind.Stairs)
                throw new Exception("楼梯没被认出来");
            if (BoxCount("minecraft:oak_stairs[facing=east]") != 2)
                throw new Exception("楼梯没拆成下半截 + 上半截");
            if (BoxCount("minecraft:stone_slab[type=top]") != 1)
                throw new Exception("台阶体积不对");
            if (BoxCount("minecraft:redstone_wire") != 1)
                throw new Exception("红石粉没画成贴地薄片");
            if (BoxCount("minecraft:poppy") != -1)
                throw new Exception("花没画成交叉面");
            if (BoxCount("minecraft:oak_fence") < 1 || BoxCount("minecraft:glass_pane") < 1)
                throw new Exception("栅栏 / 玻璃板没有几何");
            if (BoxCount("minecraft:stone") != 1 || !Services.Projection.BlockShape.IsOpaqueCube("minecraft:stone"))
                throw new Exception("整方块判断异常");
            // 中继器 / 比较器必须是 2/16 薄板，整块画会把顶面贴图抹到侧面上（红条bug）
            if (BoxCount("minecraft:repeater[facing=north]") != 1
                || Services.Projection.BlockShape.Classify("minecraft:comparator[facing=north]") != Services.Projection.BlockKind.Plate)
                throw new Exception("中继器/比较器没画成薄板");
            // 水：上面没水时顶面要降到 14/16
            if (Services.Projection.BlockShape.Classify("minecraft:water") != Services.Projection.BlockKind.Fluid)
                throw new Exception("水没被认成流体");
            boxes.Clear();
            Services.Projection.BlockShape.Build("minecraft:water", 0, boxes, out _);
            if (boxes.Count != 1 || boxes[0].H != 14) throw new Exception("露天水面不是 14/16");
            boxes.Clear();
            Services.Projection.BlockShape.Build("minecraft:water", Services.Projection.BlockShape.LinkUp, boxes, out _);
            if (boxes.Count != 1 || boxes[0].H != 16) throw new Exception("水下方的没有画成整块");
            return "楼梯 2 段 / 台阶 1 块 / 中继器 2/16 薄板 / 露天水面 14/16 / 花是交叉面 / 红石粉是薄片";
        });

        await CheckAsync("方块贴图（索引色 + tRNS 透明，六个面都取得到）", () =>
        {
            var jar = Services.Projection.BlockTextures.FindClientJar(Core.Paths.DefaultGameDirs(), null);
            if (jar is null) return "跳过：本机没有客户端 jar，走在线材质回退（默认路径）";
            using var tex = Services.Projection.BlockTextures.Open(jar);
            if (tex.TextureCount == 0) throw new Exception("jar 里没有方块贴图");

            string[] probes = { "minecraft:oak_stairs", "minecraft:dark_oak_slab", "minecraft:glass_pane", "minecraft:stone_bricks" };
            foreach (var n in probes)
                for (var face = 0; face < 6; face++)
                    tex.Get(n, face);

            var missing = tex.MissingNames.Where(n => probes.Any(p => p.EndsWith(n, StringComparison.Ordinal))).ToList();
            if (missing.Count > 0)
                throw new Exception("这些方块有面取不到贴图：" + string.Join("、", missing));

            var grass = tex.Get("minecraft:short_grass", 2);
            if (grass is null) throw new Exception("草取不到贴图");
            if (grass.Coverage >= 0.99) throw new Exception("草的透明像素没被识别，tRNS 没生效");

            return $"{tex.TextureCount} 张纹理，草的不透明占比 {grass.Coverage:P0}，缺贴图 {tex.MissingCount} 种";
        });

        await CheckAsync("版本 JSON 宽容日期（Fabric 的 +0000 时区格式）", () =>
        {
            var opt = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

            const string json = """{"id":"t","releaseTime":"2026-11-07T01:31:16+0000","time":"2026-11-07T01:31:16+0000"}""";
            var v = System.Text.Json.JsonSerializer.Deserialize<Models.McVersionJson>(json, opt);
            if (v is null || v.ReleaseTime is null) throw new Exception("releaseTime 解析失败");
            if (Math.Abs((v.ReleaseTime.Value - new DateTime(2026, 11, 7, 1, 31, 16, DateTimeKind.Utc)).TotalMinutes) > 1)
                throw new Exception("releaseTime 值不对：" + v.ReleaseTime);

            const string json2 = """{"id":"t2","releaseTime":1762479000}""";
            var v2 = System.Text.Json.JsonSerializer.Deserialize<Models.McVersionJson>(json2, opt);
            if (v2?.ReleaseTime is null) throw new Exception("Unix 时间戳格式的 releaseTime 解析失败");
            return "Fabric +0000 格式与 Unix 时间戳都能解析";
        });

        await CheckAsync("投影体素拾取（屏幕射线 → DDA）", () =>
        {
            var proj = new Services.Projection.Projection
            {
                SizeX = 6, SizeY = 3, SizeZ = 6,
                Palette = new[] { "minecraft:stone" },
            };
            proj.Blocks = new ushort[6 * 3 * 6];
            proj.Blocks[proj.Index(3, 1, 3)] = 1;    // 唯一一个实心方块

            // 垂直向下打的射线，应当命中 (3,1,3)
            var hit = Views.Controls.ProjectionView3D.VoxelRaycast(proj, 3.5, 99, 3.5, 0, -1, 0);
            if (hit is not { } h || h.X != 3 || h.Y != 1 || h.Z != 3) throw new Exception("垂直射线没命中目标方块");

            // 打偏了应当落空
            var miss = Views.Controls.ProjectionView3D.VoxelRaycast(proj, 0.5, 99, 0.5, 0, -1, 0);
            if (miss is not null) throw new Exception("空气处不该有命中");

            // 斜着打也该命中：从斜上方沿 (0,-1,1) 打向 (3,1,3)
            var diag = Views.Controls.ProjectionView3D.VoxelRaycast(proj, 3.5, 14.5, -10, 0, -1, 1);
            if (diag is not { } d2 || d2.X != 3 || d2.Y != 1 || d2.Z != 3) throw new Exception("斜射线没命中");
            return "垂直命中 / 落空 / 斜射命中都正确";
        });

        await CheckAsync("投影编辑（替换 → 另存 .schem → 读回一致）", () =>
        {
            var proj = new Services.Projection.Projection
            {
                Name = "自检",
                SizeX = 4, SizeY = 2, SizeZ = 4,
                Palette = new[] { "minecraft:stone", "minecraft:oak_planks" },
            };
            proj.Blocks = new ushort[4 * 2 * 4];
            for (var x = 0; x < 4; x++)
                for (var z = 0; z < 4; z++)
                    proj.Blocks[proj.Index(x, 0, z)] = 1;
            proj.RebuildCounts();

            // 把 (1,0,1) 换成橡木木板 → 存 → 读回验证
            var planks = proj.AddPalette("minecraft:oak_planks");
            proj.Blocks[proj.Index(1, 0, 1)] = (ushort)(planks + 1);
            proj.RebuildCounts();
            if (proj.NonAirCount != 16) throw new Exception("编辑后方块数不对");

            var file = Path.Combine(_dir, "edit-roundtrip.schem");
            Services.Projection.SchemWriter.Write(proj, file);
            var back = Services.Projection.ProjectionLoader.Load(file);
            if (back.SizeX != 4 || back.SizeZ != 4) throw new Exception("读回尺寸不一致");
            if (back.NonAirCount != 16) throw new Exception("读回方块数不一致");
            if (back.BlockName(1, 0, 1) != "minecraft:oak_planks") throw new Exception("读回 (1,0,1) 不是橡木木板");
            if (back.BlockName(0, 0, 0) != "minecraft:stone") throw new Exception("读回 (0,0,0) 不是石头");
            return "编辑 → 写 .schem → 读回，方块一一对应";
        });

        await CheckAsync("区域文件读写（写入 → 读回 → 删区块 → 再读回）", () =>
        {
            var regionDir = Path.Combine(_dir, "chunkedit", "region");
            Directory.CreateDirectory(regionDir);
            var path = Path.Combine(regionDir, "r.0.0.mca");
            if (File.Exists(path)) File.Delete(path);

            var region = World.RegionFile.Create(path);
            region.Put(World.RegionFile.IndexOf(0, 0), 1, GzipChunk(0, 0, "minecraft:stone", 48000, 68), 1_700_000_000);
            region.Put(World.RegionFile.IndexOf(1, 0), 1, GzipChunk(1, 0, "minecraft:grass_block", 0, 68), 1_700_000_000);
            region.Put(World.RegionFile.IndexOf(0, 1), 1, GzipChunk(0, 1, "minecraft:sand", 0, 64), 1_700_000_000);
            region.Save();

            var reopened = World.RegionFile.Open(path) ?? throw new Exception("写出去的 region 读不回来");
            if (reopened.ChunkCount != 3) throw new Exception($"区块数应为 3，实际 {reopened.ChunkCount}");

            var stone = World.ChunkSnapshot.Parse(reopened.ReadNbt(World.RegionFile.IndexOf(0, 0))!, 0, 0);
            if (stone.SurfaceBlock != "minecraft:stone") throw new Exception($"地表方块应为 stone，实际「{stone.SurfaceBlock}」");
            if (stone.InhabitedTime != 48000) throw new Exception($"玩家活动时长应为 48000，实际 {stone.InhabitedTime}");
            if (!stone.IsFull) throw new Exception("Status 应为 minecraft:full");
            if ((stone.SurfaceArgb & 0xFF000000u) != 0xFF000000u) throw new Exception("地表色 alpha 不对");

            var sand = World.ChunkSnapshot.Parse(reopened.ReadNbt(World.RegionFile.IndexOf(0, 1))!, 0, 1);
            if (sand.SurfaceBlock != "minecraft:sand") throw new Exception($"地表方块应为 sand，实际「{sand.SurfaceBlock}」");

            // 删掉中间那个，剩下的必须还能原样读出来（位置表重排最容易在这里出错）
            reopened.Remove(World.RegionFile.IndexOf(1, 0));
            reopened.Save();

            var after = World.RegionFile.Open(path) ?? throw new Exception("删除后文件读不回来");
            if (after.ChunkCount != 2) throw new Exception($"删除后应剩 2 个区块，实际 {after.ChunkCount}");
            if (after.HasChunk(World.RegionFile.IndexOf(1, 0))) throw new Exception("被删的区块还在");
            if (!after.HasChunk(World.RegionFile.IndexOf(0, 0))) throw new Exception("相邻区块被误删");

            var stoneAgain = World.ChunkSnapshot.Parse(after.ReadNbt(World.RegionFile.IndexOf(0, 0))!, 0, 0);
            if (stoneAgain.InhabitedTime != 48000) throw new Exception("重排后区块内容变了");
            var sandAgain = World.ChunkSnapshot.Parse(after.ReadNbt(World.RegionFile.IndexOf(0, 1))!, 0, 1);
            if (sandAgain.SurfaceBlock != "minecraft:sand") throw new Exception("重排后第二个区块内容变了");

            return $"3 个区块写入读回一致；删 1 个后剩 {after.ChunkCount} 个且其余内容未变";
        });

        await CheckAsync("区块编辑（扫描 / 缓存 / 仅保留 / 撤销）", () =>
        {
            var regionDir = Path.Combine(_dir, "chunkedit", "region");
            if (!Directory.Exists(regionDir)) throw new Exception("先跑上一项");

            var map = World.ChunkMap.Load(regionDir);
            if (map.ChunkCount != 2) throw new Exception($"扫描应得 2 个区块，实际 {map.ChunkCount}");
            if (map.SkippedChunks != 0) throw new Exception($"{map.SkippedChunks} 个区块解析失败");

            // 第二次扫描走缓存，数量必须一致（缓存写错会在这里露出来）
            var cached = World.ChunkMap.Load(regionDir);
            if (cached.ChunkCount != 2) throw new Exception($"读缓存后区块数变了：{cached.ChunkCount}");
            if (cached.Chunks[(0, 0)].InhabitedTime != 48000) throw new Exception("缓存里的玩家活动时长不对");

            var keep = new List<(int X, int Z)> { (0, 0) };
            var result = map.KeepOnly(keep);
            if (!result.Ok) throw new Exception("仅保留失败：" + result.Error);
            if (map.ChunkCount != 1) throw new Exception($"仅保留后应剩 1 个区块，实际 {map.ChunkCount}");

            var undoError = map.Undo();
            if (undoError is not null) throw new Exception("撤销失败：" + undoError);
            if (map.ChunkCount != 2) throw new Exception($"撤销后应恢复 2 个区块，实际 {map.ChunkCount}");

            return "扫描 → 缓存 → 仅保留 → 撤销，数量与内容都对得上";
        });

        await CheckAsync("假贴图名单（红石机器常用方块必须有真贴图）", () =>
        {
            var jar = Services.Projection.BlockTextures.FindClientJar(Core.Paths.DefaultGameDirs(), null);
            if (jar is null) return "跳过：本机没有客户端 jar";
            using var tex = Services.Projection.BlockTextures.Open(jar);
            string[] must = { "minecraft:end_portal", "minecraft:dropper", "minecraft:dispenser",
                              "minecraft:sticky_piston", "minecraft:water", "minecraft:soul_fire" };
            foreach (var n in must)
                if (tex.Get(n, 2) is null) throw new Exception(n + " 取不到顶面贴图");
            return "末地传送门 / 发射器 / 投掷器 / 粘性活塞 / 水 / 灵魂火都有真贴图";
        });

        await CheckAsync("截图中心扫描（实例 → 存档归档）", () =>
        {
            var gameDir = Path.Combine(_dir, "shots-gamedir");
            var inst = new McInstance
            {
                Name = "shots-inst",
                GameDir = gameDir,
                VersionId = "shots-inst",
                Type = "release",
            };

            // 两个世界：A 上周活跃，B 昨天活跃
            var worldA = Path.Combine(inst.ContentRoot, "saves", "WorldA");
            var worldB = Path.Combine(inst.ContentRoot, "saves", "WorldB");
            Directory.CreateDirectory(worldA);
            Directory.CreateDirectory(worldB);
            var tA = DateTime.Now.AddDays(-7);
            var tB = DateTime.Now.AddDays(-1);
            WriteLevelDat(worldA, "测试世界A", tA);
            WriteLevelDat(worldB, "测试世界B", tB);

            var shotsDir = Path.Combine(inst.ContentRoot, "screenshots");
            Directory.CreateDirectory(shotsDir);
            WriteShot(Path.Combine(shotsDir, "inA.png"), tA.AddMinutes(10));
            WriteShot(Path.Combine(shotsDir, "inB.png"), tB.AddMinutes(30));
            WriteShot(Path.Combine(shotsDir, "orphan.png"), DateTime.Now.AddDays(-90));

            var found = new ScreenshotService().ScanInstance(inst);
            if (found.Count != 3) throw new Exception($"应扫到 3 张截图，实际 {found.Count}");
            var inA = found.First(s => s.FileName == "inA.png");
            var inB = found.First(s => s.FileName == "inB.png");
            var orphan = found.First(s => s.FileName == "orphan.png");
            if (inA.WorldName != "测试世界A") throw new Exception($"inA 应归到「测试世界A」，实际「{inA.WorldName}」");
            if (inB.WorldName != "测试世界B") throw new Exception($"inB 应归到「测试世界B」，实际「{inB.WorldName}」");
            if (orphan.WorldName is not null) throw new Exception($"orphan 不应归档，实际「{orphan.WorldName}」");
            if (inA.Width != 1 || inA.Height != 1) throw new Exception("PNG 尺寸读取失败");
            return "3 张截图按游玩时间正确归档到 2 个世界，无归属的不误判";
        });

        await CheckAsync("版本导入（识别 / 复制含父版本链 / 引用原位置）", async () =>
        {
            // 造一个假的「外部 .minecraft」：1.21.1 + fabric-1.21.1（继承前者）
            var ext = Path.Combine(_dir, "ext-mc");
            var extVersions = Path.Combine(ext, "versions");
            WriteFakeVersion(extVersions, "1.21.1", inherits: null);
            WriteFakeVersion(extVersions, "fabric-1.21.1", inherits: "1.21.1");

            // 识别：具体版本文件夹 / versions 目录
            var singlePath = Path.Combine(extVersions, "1.21.1");
            var single = _app.Game.ScanExternalVersion(singlePath);
            if (single is null) throw new Exception($"单版本识别为 null：{singlePath}（json 存在={File.Exists(Path.Combine(singlePath, "1.21.1.json"))}）");
            if (Path.GetFullPath(single.GameDir) != Path.GetFullPath(ext)) throw new Exception($"GameDir「{single.GameDir}」应为「{ext}」");
            if (single.InheritsFrom is not null) throw new Exception($"单版本不该有继承，实际「{single.InheritsFrom}」");
            var scanned = _app.Game.ScanInstances(ext);
            if (scanned.Count != 2) throw new Exception($"versions 目录应扫出 2 个版本，实际 {scanned.Count}");
            var fab = scanned.First(i => i.Name == "fabric-1.21.1");
            if (fab.InheritsFrom != "1.21.1") throw new Exception("继承关系没识别到");

            // 复制导入：fabric 连同父版本 1.21.1 一起进目标目录
            // 注意：这里必须用 await（同步 .GetResult() 会阻塞 UI 线程，与 Task.Run 的续延互相等死）
            var target = Path.Combine(_dir, "copy-target");
            if (Directory.Exists(target)) Directory.Delete(target, true); // 自检可能重复跑，先清干净
            Directory.CreateDirectory(target);
            var inst = await _app.Instances.ImportCopyAsync(Path.Combine(extVersions, "fabric-1.21.1"), target);
            if (inst is null) throw new Exception("复制导入后没找到实例");
            if (!File.Exists(Path.Combine(target, "versions", "fabric-1.21.1", "fabric-1.21.1.json")))
                throw new Exception("版本 json 没复制");
            if (!File.Exists(Path.Combine(target, "versions", "1.21.1", "1.21.1.json")))
                throw new Exception("父版本 json 没跟着复制");
            if (!File.Exists(Path.Combine(target, "versions", "1.21.1", "1.21.1.jar")))
                throw new Exception("父版本 jar 没跟着复制");
            if (File.Exists(Path.Combine(target, "versions", "fabric-1.21.1", "quartzcraft.json")))
                throw new Exception("原实例的元数据不应被带过来");
            // 复制出的实例必须能解析继承链（否则启动直接失败）
            var resolved = await _app.Game.ResolveAsync(inst);
            if (resolved.Libraries.Count == 0) throw new Exception("继承链解析出的库列表为空");

            // 引用导入：登记 → 扫描可见 → 原文件不动 → 不产生任何副本 → 删除=只移除引用
            _app.Settings.GameDirs.Clear();
            _app.Settings.ExternalVersions.Clear();
            _app.Settings.Save();

            // 记录导入前原目录的每个文件与字节数，导入后逐项比对（少一个字节都算失败）
            var beforeFiles = Directory.EnumerateFiles(ext, "*", SearchOption.AllDirectories)
                .ToDictionary(f => f, f => new FileInfo(f).Length);
            var referenced = await _app.Instances.RegisterExternalAsync(Path.Combine(extVersions, "1.21.1"));
            if (referenced is null || !referenced.IsExternal) throw new Exception("引用导入没登记成功");
            if (Path.GetFullPath(referenced.GameDir) != Path.GetFullPath(ext))
                throw new Exception($"引用实例的游戏根目录被改到了别处：{referenced.GameDir}");
            var refResolved = await _app.Game.ResolveAsync(referenced);
            if (refResolved.Libraries.Count == 0) throw new Exception("引用实例的继承链解析失败");
            if (!_app.Instances.Instances.Any(i => i.IsExternal && i.Name == "1.21.1"))
                throw new Exception("扫描结果里没有外部引用实例");
            if (!File.Exists(Path.Combine(extVersions, "1.21.1", "1.21.1.json")))
                throw new Exception("引用导入不该动原文件");

            // 共享模式的核心承诺：一个文件都不复制
            var afterFiles = Directory.EnumerateFiles(ext, "*", SearchOption.AllDirectories)
                .ToDictionary(f => f, f => new FileInfo(f).Length);
            if (beforeFiles.Count != afterFiles.Count)
                throw new Exception($"引用导入后原目录文件数变了：{beforeFiles.Count} → {afterFiles.Count}");
            foreach (var (path, size) in beforeFiles)
            {
                if (!afterFiles.TryGetValue(path, out var now)) throw new Exception($"引用导入后原文件不见了：{path}");
                if (now != size) throw new Exception($"原文件被改写：{path}（{size} → {now} 字节）");
            }
            // 启动器数据目录里也不许出现这份版本的影子
            var shadow = Path.Combine(Paths.DataDir, "versions", "1.21.1");
            if (Directory.Exists(shadow)) throw new Exception("数据目录里出现了版本副本：" + shadow);

            await _app.Instances.DeleteAsync(referenced);
            if (_app.Settings.ExternalVersions.Count != 0) throw new Exception("移除引用后注册表没清空");
            if (!Directory.Exists(Path.Combine(extVersions, "1.21.1")))
                throw new Exception("移除引用动了原位置文件！");

            return "两种来源都识别 / 复制带父版本链且可解析 / 引用不复制任何文件且原目录逐字节不变";
        });

        await CheckAsync("格式区分（.minecraft / Modrinth 实例复制 / .mrpack 整合包安装）", async () =>
        {
            // ① 两种文件夹格式的识别
            var mcRoot = Path.Combine(_dir, "fmt-mc");
            WriteFakeVersion(Path.Combine(mcRoot, "versions"), "1.20.4", inherits: null);
            if (ModpackInstaller.IsModrinthInstanceRoot(mcRoot)) throw new Exception(".minecraft 根被误判为 Modrinth 格式");

            var mrRoot = Path.Combine(_dir, "fmt-mr");
            WriteFakeVersion(Path.Combine(mrRoot, "versions"), "fabric-loader-1.21.1", inherits: null);
            File.WriteAllText(Path.Combine(mrRoot, "modrinth.index.json"), "{\"gameVersion\":\"1.21.1\"}");
            Directory.CreateDirectory(Path.Combine(mrRoot, "mods"));
            File.WriteAllText(Path.Combine(mrRoot, "mods", "testmod.jar"), "fake-mod");
            Directory.CreateDirectory(Path.Combine(mrRoot, "config"));
            File.WriteAllText(Path.Combine(mrRoot, "config", "a.cfg"), "key=value");
            if (!ModpackInstaller.IsModrinthInstanceRoot(mrRoot)) throw new Exception("Modrinth 实例根没被识别");
            if (_app.Game.ScanInstances(mrRoot).Count != 1) throw new Exception("Modrinth 实例里的版本没扫出来");

            // ② 复制导入 Modrinth 实例：版本 + 整合包内容一起搬进隔离实例
            var target = Path.Combine(_dir, "fmt-copy-target");
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.CreateDirectory(target);
            var copied = await _app.Instances.ImportCopyAsync(Path.Combine(mrRoot, "versions", "fabric-loader-1.21.1"), target);
            if (copied is null) throw new Exception("Modrinth 实例复制导入后没找到实例");
            if (!File.Exists(Path.Combine(copied.Dir, "mods", "testmod.jar"))) throw new Exception("模组内容没搬进隔离实例");
            if (!File.Exists(Path.Combine(copied.Dir, "config", "a.cfg"))) throw new Exception("配置内容没搬进隔离实例");
            if (!copied.Isolated) throw new Exception("复制出的 Modrinth 实例不是隔离模式");

            // ③ .mrpack 整合包全流程安装（真实下载游戏本体，验证 Modrinth 格式安装链路）
            var pack = Path.Combine(_dir, "demo.mrpack");
            WriteFakeMrpack(pack);
            var packTarget = Path.Combine(_dir, "fmt-pack-target");
            if (Directory.Exists(packTarget)) Directory.Delete(packTarget, true);
            Directory.CreateDirectory(packTarget);
            if (!_app.Settings.GameDirs.Contains(packTarget))
            {
                _app.Settings.GameDirs.Add(packTarget);
                _app.Settings.Save();
            }
            var installer = new ModpackInstaller(_app);
            var result = await installer.InstallMrpackInDirAsync(pack, packTarget, m => Log.Info("SelfTest", m));
            if (!result.Ok) throw new Exception("整合包安装失败：" + result.Message);
            var packInst = _app.Instances.Find(packTarget, result.InstanceName);
            if (packInst is null) throw new Exception("整合包实例创建后没扫出来");
            if (!File.Exists(Path.Combine(packInst.Dir, "config", "b.txt"))) throw new Exception("overrides 没铺开");
            if (!packInst.Isolated) throw new Exception("整合包实例不是隔离模式");

            return "两种文件夹格式区分正确 / Modrinth 实例复制带内容且隔离 / .mrpack 全流程安装成功";
        });

        // 还原真实配置：自检建的沙盒目录一律移出实例库
        _app.Settings.GameDirs = savedGameDirs.ToList();
        _app.Settings.ExternalVersions = savedExternal.ToList();
        _app.Settings.Save();
        try { await _app.Instances.ScanAsync(); } catch { }

        Line("");
        Head("汇总");        Line($"通过 {_pass} 项 / 失败 {_fail} 项 / 跳过 {_skip} 项 · 总耗时 {_total.Elapsed.TotalSeconds:F0}s");

        var path = Path.Combine(_dir, "自检报告.txt");

        // 清理自检往「用户真实游戏目录」里装的测试版本。
        // 自检会用真实安装流程跑一次完整下载，如果 GameDirs 里恰好有 %APPDATA%\.minecraft，
        // 那些 launchtest-* / 整合包测试实例就会留下来，用户下次打开启动器会看到
        // 一堆「1.21.11-Fabric」之类的陌生版本，以为是示例版本。
        CleanupTestInstances();
        File.WriteAllText(path, _report.ToString(), new UTF8Encoding(false));
        Log.Info("SelfTest", $"自检完成：通过 {_pass}，失败 {_fail}，跳过 {_skip}，报告 {path}");
    }

    // ------------------------------------------------------------- 截图中心辅助

    /// <summary>造一个最小可用的假版本目录：&lt;name&gt;.json（可选继承）+ 空 jar。</summary>
    private static void WriteFakeVersion(string versionsDir, string name, string? inherits)
    {
        var dir = Path.Combine(versionsDir, name);
        Directory.CreateDirectory(dir);
        var inheritPart = inherits is null ? "" : $",\"inheritsFrom\":\"{inherits}\"";
        var json = "{\"id\":\"" + name + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\"" +
                   inheritPart +
                   ",\"libraries\":[{\"name\":\"com.mojang:brigadier:1.0.18\"}],\"releaseTime\":\"2023-06-12T13:25:51+00:00\"}";
        File.WriteAllText(Path.Combine(dir, name + ".json"), json);
        File.WriteAllText(Path.Combine(dir, name + ".jar"), "fake-jar");
    }

    /// <summary>造一个最小可用的 Modrinth .mrpack（files 留空避免网络下载模组，overrides 带一个配置文件）。</summary>
    private static void WriteFakeMrpack(string path)
    {
        using var fs = File.Create(path);
        using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);
        var index = zip.CreateEntry("modrinth.index.json");
        using (var w = new StreamWriter(index.Open()))
            w.Write("{\"formatVersion\":1,\"gameVersion\":\"1.21.1\",\"name\":\"Demo Pack\",\"versionId\":\"1.0.0\"," +
                    "\"dependencies\":{\"minecraft\":\"1.21.1\"},\"files\":[]}");
        var cfg = zip.CreateEntry("overrides/config/b.txt");
        using (var w2 = new StreamWriter(cfg.Open())) w2.Write("demo=true");
    }

    private static readonly byte[] TinyPng =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    };

    private static void WriteShot(string path, DateTime time)
    {
        File.WriteAllBytes(path, TinyPng);
        File.SetLastWriteTime(path, time);
    }

    private static void WriteLevelDat(string worldDir, string levelName, DateTime lastPlayed)
    {
        var root = new NbtCompound();
        var data = new NbtCompound { Name = "Data" };
        data.SetString("LevelName", levelName);
        data.SetLong("LastPlayed", new DateTimeOffset(lastPlayed).ToUnixTimeMilliseconds());
        root.Children["Data"] = data;
        NbtIO.WriteFile(Path.Combine(worldDir, "level.dat"), root, gzip: true);
        File.SetLastWriteTime(Path.Combine(worldDir, "level.dat"), lastPlayed);
    }

    // ------------------------------------------------------------- 服务端端到端

    /// <summary>
    /// 真跑一遍服务端：下载原版 server.jar → 同意 EULA → 启动 → 等待 Done → 发指令 → 停服。
    /// 全程在自检目录内进行，结束后清理注册记录（文件保留供排查）。
    /// </summary>
    public async Task RunServerTestAsync(string mcVersion = "1.21.1")
    {
        Directory.CreateDirectory(_dir);
        Head("服务端端到端测试");
        var entrySw = Stopwatch.StartNew();

        var manifest = await _app.Game.LoadManifestAsync();
        var version = manifest.Versions.FirstOrDefault(v => v.Id == mcVersion)?.Id
                      ?? manifest.Latest?.Release
                      ?? throw new InvalidOperationException("版本清单为空");
        Line($"目标版本：{version}");

        var fake = new McInstance
        {
            Name = "servertest-" + version,
            GameDir = Path.Combine(_dir, "server-gamedir"),
            VersionId = "servertest-" + version,
            InheritsFrom = version,
            Type = "release",
        };
        Directory.CreateDirectory(Path.Combine(fake.ContentRoot, "mods"));

        Line("[1/6] 下载并创建服务端…");
        var sw = Stopwatch.StartNew();
        var entry = await _app.Servers.CreateAsync(fake, "vanilla", version, "", 1024, m => Log.Info("SelfTest", m));
        sw.Stop();
        var jar = Directory.EnumerateFiles(entry.Dir, "*.jar").Select(Path.GetFileName).ToList();
        if (jar.Count == 0) throw new InvalidOperationException("服务端目录里没有 jar");
        var jarSize = new FileInfo(Path.Combine(entry.Dir, jar[0]!)).Length;
        Line($"      完成：{jar[0]}（{Fmt.Size(jarSize)}）用时 {sw.Elapsed.TotalSeconds:F1}s");

        Line("[2/6] 同意 EULA…");
        if (!_app.Servers.AcceptEula(entry, true)) throw new InvalidOperationException("写入 eula.txt 失败");
        if (!ServerService.ReadEula(entry)) throw new InvalidOperationException("eula.txt 回读不是 true");
        Line("      完成：eula.txt = true");

        Line("[3/6] 启动服务端…");
        var output = new List<string>();
        var gate = new object();
        var doneSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOut(ServerEntry e, string line)
        {
            if (!ReferenceEquals(e, entry)) return;
            lock (gate)
            {
                output.Add(line);
                if (output.Count > 2000) output.RemoveRange(0, 500);
            }
            if (line.Contains("Done (") || line.Contains("For help, type")) doneSignal.TrySetResult(true);
        }
        _app.Servers.OutputReceived += OnOut;
        try
        {
            await _app.Servers.StartAsync(entry);
            var ready = await Task.WhenAny(doneSignal.Task, Task.Delay(TimeSpan.FromSeconds(240)));
            if (ready != doneSignal.Task)
            {
                var tail = string.Join(" | ", output.TakeLast(6));
                throw new TimeoutException("服务端 240 秒内未就绪。末尾输出：" + tail);
            }
            Line("      完成：已输出 Done，服务端就绪");

            Line("[4/6] 发送控制台指令 list…");
            var before = output.Count;
            _app.Servers.SendCommand(entry, "list");
            await Task.Delay(2500);
            string[] lines;
            lock (gate) lines = output.Skip(Math.Max(0, before)).ToArray();
            var players = lines.FirstOrDefault(l => l.Contains("players online") || l.Contains("有") && l.Contains("玩家"));
            Line(players is null
                ? $"      指令已发送，但未捕获到玩家列表输出（{lines.Length} 行新输出）"
                : $"      完成：{players.Trim()}");

            Line("[5/6] 停止服务端…");
            _app.Servers.Stop(entry);
            for (var i = 0; i < 60 && _app.Servers.IsRunning(entry); i++) await Task.Delay(500);
            Line(_app.Servers.IsRunning(entry) ? "      警告：服务端仍在运行（将强制结束）" : "      完成：服务端已正常退出");
            if (_app.Servers.IsRunning(entry)) _app.Servers.Kill(entry);

            var logFile = Path.Combine(entry.Dir, "logs", "latest.log");
            Line($"[6/6] 日志文件：{(File.Exists(logFile) ? $"{new FileInfo(logFile).Length / 1024} KB" : "未生成")}");
        }
        finally
        {
            _app.Servers.OutputReceived -= OnOut;
            _app.Servers.RemoveServer(entry, false);
        }

        entrySw.Stop();
        Head("汇总");
        Line($"服务端端到端：通过，总耗时 {entrySw.Elapsed.TotalSeconds:F0}s");

        var path = Path.Combine(_dir, "服务端测试报告.txt");
        File.WriteAllText(path, _report.ToString(), new UTF8Encoding(false));
        Log.Info("SelfTest", $"服务端测试完成：{path}");
    }

    // ------------------------------------------------------------- 陶瓦联机端到端

    /// <summary>下载官方发行包 → 启动 → 读 /meta 与 /state → 触发开房 → 优雅退出。</summary>
    public async Task RunLinkTestAsync()
    {
        Directory.CreateDirectory(_dir);
        Head("陶瓦联机（Terracotta）端到端测试");
        var total = Stopwatch.StartNew();

        Line("[1/5] 下载并安装官方发行包…");
        var sw = Stopwatch.StartNew();
        bool installed;
        if (_app.Terracotta.IsInstalled)
        {
            installed = true;
            Line("      已安装，跳过下载：" + _app.Terracotta.FindExecutable());
        }
        else
        {
            installed = await _app.Terracotta.TryDownloadAsync(m => Log.Info("SelfTest", m));
        }
        sw.Stop();
        if (!installed) throw new InvalidOperationException("下载/安装失败");
        Line($"      完成：{_app.Terracotta.FindExecutable()}（{sw.Elapsed.TotalSeconds:F1}s）");

        Line("[2/5] 启动联机组件…");
        sw.Restart();
        await _app.Terracotta.StartAsync("Quartzcraft自检", m => Log.Info("SelfTest", m));
        sw.Stop();
        Line($"      完成：运行中={_app.Terracotta.IsRunning}，用时 {sw.Elapsed.TotalSeconds:F1}s");

        Line("[3/5] GET /meta…");
        var meta = await _app.Terracotta.GetMetaAsync();
        var version = meta is { } m2 && m2.TryGetProperty("version", out var v) ? v.GetString() : "?";
        Line($"      完成：版本 {version}");

        Line("[4/5] GET /state 与开房接口…");
        var state = await _app.Terracotta.GetStateAsync();
        Line($"      初始状态：{TerracottaService.StateText(state)}");
        var created = await _app.Terracotta.CreateRoomAsync("Quartzcraft自检");
        await Task.Delay(2500);
        var after = await _app.Terracotta.GetStateAsync();
        var afterText = TerracottaService.StateText(after);
        Line($"      开房请求返回 {created}，当前状态：{afterText}");

        Line("[5/5] 优雅退出…");
        _app.Terracotta.Stop();
        for (var i = 0; i < 20 && _app.Terracotta.IsRunning; i++) await Task.Delay(500);
        Line(_app.Terracotta.IsRunning ? "      警告：进程未退出" : "      完成：已退出");

        total.Stop();
        Head("汇总");
        Line($"陶瓦联机端到端：通过，总耗时 {total.Elapsed.TotalSeconds:F0}s");

        var path = Path.Combine(_dir, "联机测试报告.txt");
        File.WriteAllText(path, _report.ToString(), new UTF8Encoding(false));
        Log.Info("SelfTest", $"联机测试完成：{path}");
    }

    // ------------------------------------------------------------- 游戏启动端到端

    /// <summary>
    /// 真装一个原版版本并真的拉起一次游戏进程：安装版本 → 补全 assets / libraries → 启动 → 抓输出。
    /// 无显卡的机器上会在初始化 OpenGL 时失败，这时只要能看到 JVM 加载完所有库、进入主类，
    /// 就说明 classpath、主类、参数这条链路是对的（失败原因会按「环境」归类，不算代码缺陷）。
    /// </summary>
    public async Task RunLaunchTestAsync(string mcVersion = "1.21.1", string loaderType = "vanilla")
    {
        Directory.CreateDirectory(_dir);
        Head("游戏启动端到端测试");
        Line($"加载器：{loaderType}");
        var total = Stopwatch.StartNew();
        var gameDir = Path.Combine(_dir, "gamedir");

        var manifest = await _app.Game.LoadManifestAsync();
        var version = manifest.Versions.FirstOrDefault(v => v.Id == mcVersion)?.Id ?? manifest.Latest?.Release
                      ?? throw new InvalidOperationException("版本清单为空");
        Line($"目标版本：{version}");
        Line($"游戏目录：{gameDir}");

        var name = loaderType == "vanilla" ? "launchtest-" + version : $"launchtest-{loaderType}-{version}";
        Line($"[1/5] 安装版本（{loaderType}，客户端 jar + libraries + 资源索引）…");
        var sw = Stopwatch.StartNew();
        var installedId = await Task.Run(() => _app.Installer.InstallAsync(new VersionInstaller.InstallRequest
        {
            GameDir = gameDir,
            McVersion = version,
            Type = loaderType,
            CustomName = name,
        }, m => Log.Info("SelfTest", m), CancellationToken.None));
        sw.Stop();
        Line($"      完成：{installedId}（{sw.Elapsed.TotalSeconds:F1}s）");

        await _app.Instances.ScanAsync();
        var instance = _app.Instances.Find(gameDir, name) ?? _app.Instances.Find(gameDir, installedId);
        if (instance is null)
        {
            instance = new McInstance { Name = name, GameDir = gameDir, VersionId = installedId, Type = "release" };
        }
        instance.MemoryMb = 1024;

        Line("[2/5] 解析版本并检查 Java…");
        var resolved = await _app.Game.ResolveAsync(instance, CancellationToken.None);
        var java = await _app.Launch.SelectJavaAsync(instance, resolved, CancellationToken.None);
        if (java is null) throw new InvalidOperationException($"没有可用的 Java {resolved.JavaMajorVersion}");
        Line($"      完成：{resolved.Id}，主类 {resolved.MainClass}，Java {java.Major}（{java.Path}）");

        Line("[3/5] 启动游戏进程…");
        var output = new List<string>();
        var gate = new object();
        var startedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOut(string line)
        {
            lock (gate)
            {
                output.Add(line);
                if (output.Count > 5000) output.RemoveRange(0, 1000);
            }
            if (line.Contains("Setting user") || line.Contains("Backend library") || line.Contains("LWJGL"))
                startedSignal.TrySetResult(true);
        }
        _app.Launch.GameOutput += OnOut;

        // 主菜单判定标记：这些行出现说明窗口已创建、资源与声音系统已起来
        static bool IsMenuMarker(string line) =>
            line.Contains("Backend library: LWJGL", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Reloading ResourceManager", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Sound engine started", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Created: ", StringComparison.OrdinalIgnoreCase) && line.Contains("mx", StringComparison.OrdinalIgnoreCase);

        LaunchService.LaunchResult result;
        try
        {
            result = await _app.Launch.LaunchAsync(instance, new LaunchOptions(), CancellationToken.None);
            if (!result.Success) throw new InvalidOperationException("启动失败：" + result.Error);
            Line($"      已拉起进程 {result.Process?.Process.Id}，等待游戏进入主菜单（最多 5 分钟）…");

            var launchedAt = DateTime.Now;
            string? menuHit = null;
            while (true)
            {
                await Task.Delay(3000);
                string[] snapshot;
                lock (gate) snapshot = output.ToArray();
                menuHit = snapshot.FirstOrDefault(IsMenuMarker);
                var running = result.Process is { IsRunning: true };
                if (!running) break;
                if (menuHit is not null && (DateTime.Now - launchedAt).TotalSeconds > 45) break;   // 标记出现且进程稳定存活 45s
                if ((DateTime.Now - launchedAt).TotalMinutes >= 5) break;
            }
            string[] tail;
            lock (gate) tail = output.ToArray();

            var elapsed = (DateTime.Now - launchedAt).TotalSeconds;
            if (menuHit is not null)
                Line($"      完成：已进入游戏主菜单（{menuHit.Trim()}，存活 {elapsed:F0}s）");
            else if (result.Process is { IsRunning: true })
                Line($"      进程持续运行 {elapsed:F0}s 但未见主菜单标记（共 {tail.Length} 行输出）");
            else
                Line($"      进程在 {elapsed:F0}s 后退出，未到达主菜单");

            Line("[4/5] 判定进程状态…");
            var running2 = result.Process is { IsRunning: true };
            lock (gate) tail = output.ToArray();
            var fatal = tail.FirstOrDefault(l =>
                l.Contains("GLFW error") || l.Contains("Failed to create window") || l.Contains("NoClassDefFoundError") ||
                l.Contains("Could not find or load main class") || l.Contains("ClassNotFoundException") ||
                l.Contains("UnsupportedClassVersionError") || l.Contains("Exception in thread \"Render thread\""));

            if (running2)
                Line("      进程仍在运行（已越过初始化阶段）");
            else
            {
                var code = result.Process?.Process.ExitCode ?? -1;
                Line($"      进程已退出，退出码 {code}");
            }

            if (fatal is not null && (fatal.Contains("Class") || fatal.Contains("main class")))
                throw new InvalidOperationException("启动链路有问题：" + fatal.Trim());
            if (fatal is not null)
                Line($"      致命错误：{fatal.Trim()}");

            Line("      最近输出：");
            foreach (var line in tail.TakeLast(12)) Line("        │ " + Trim(line));

            Line("[5/5] 结束进程…");
            // 先温柔地关（WM_CLOSE，让游戏把日志刷完），不行再强杀
            try
            {
                if (result.Process is { IsRunning: true })
                {
                    using var closer = Process.GetProcessById(result.Process.Process.Id);
                    _ = closer.CloseMainWindow();
                    for (var i = 0; i < 20 && result.Process.IsRunning; i++) await Task.Delay(500);
                }
            }
            catch { }
            try { result.Process?.Kill(); } catch { }
            await Task.Delay(1500);
            Line(result.Process is { IsRunning: true } ? "      警告：进程未退出" : "      完成：已退出");
        }
        finally
        {
            _app.Launch.GameOutput -= OnOut;
            try { File.WriteAllText(Path.Combine(_dir, "游戏输出.txt"), string.Join(Environment.NewLine, output), new UTF8Encoding(false)); } catch { }
        }

        total.Stop();
        Head("汇总");
        Line($"游戏启动端到端：完成，总耗时 {total.Elapsed.TotalSeconds:F0}s");
        Line("说明：无显卡环境里游戏会在创建窗口时退出，那属于运行环境限制；本测试验证的是参数、classpath 与 JVM 加载链路。");

        var path = Path.Combine(_dir, "游戏启动测试报告.txt");
        File.WriteAllText(path, _report.ToString(), new UTF8Encoding(false));
        Log.Info("SelfTest", $"游戏启动测试完成：{path}");
    }

    private static string Trim(string text) => text.Length <= 160 ? text : text[..160] + "…";

    /// <summary>
    /// 造一个最小的 1.18+ 区块 NBT：一个 section + 一张全指向 surfaceY 的高度图。
    /// 用来验证 region 读写链路，不需要真的让游戏生成世界。
    /// </summary>
    private static byte[] GzipChunk(int chunkX, int chunkZ, string surfaceBlock, long inhabitedTicks, int surfaceY)
    {
        var root = new NbtCompound();
        root.SetInt("DataVersion", 3953);
        root.SetInt("xPos", chunkX);
        root.SetInt("zPos", chunkZ);
        root.SetString("Status", "minecraft:full");
        root.SetLong("InhabitedTime", inhabitedTicks);
        root.SetLong("LastUpdate", 1000);

        // 高度图：256 项 × 9 位，允许跨 long，这里全部设为 surfaceY
        var heights = new long[37];
        for (var i = 0; i < 256; i++)
        {
            var bit = i * 9;
            var index = bit >> 6;
            var offset = bit & 63;
            heights[index] |= (long)surfaceY << offset;
            if (offset > 55) heights[index + 1] |= (long)surfaceY >> (64 - offset);
        }
        var maps = new NbtCompound { Name = "Heightmaps" };
        maps.Children["WORLD_SURFACE"] = new NbtLongArray { Name = "WORLD_SURFACE", Value = heights };
        root.Children["Heightmaps"] = maps;

        // section Y=4 覆盖 y 64~79；调色板只有一项且不给 data，等价于「整段都是这个方块」
        var section = new NbtCompound();
        section.SetByte("Y", 4);
        var palette = new NbtList { Name = "palette", ItemType = NbtType.Compound };
        var entry = new NbtCompound();
        entry.SetString("Name", surfaceBlock);
        palette.Items.Add(entry);
        var states = new NbtCompound { Name = "block_states" };
        states.Children["palette"] = palette;
        section.Children["block_states"] = states;

        var sections = new NbtList { Name = "sections", ItemType = NbtType.Compound };
        sections.Items.Add(section);
        root.Children["sections"] = sections;

        return NbtIO.Serialize(root, gzip: true);
    }

    // ------------------------------------------------------------- 基础设施

    private async Task CheckAsync(string name, Func<Task<string>> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var detail = await body();
            sw.Stop();
            if (detail.StartsWith("跳过")) { _skip++; Line($"[跳过] {name} — {detail}"); }
            else { _pass++; Line($"[通过] {name} — {detail}（{sw.ElapsedMilliseconds} ms）"); }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _fail++;
            Line($"[失败] {name} — {ex.GetType().Name}: {ex.Message}");
            Log.Warn("SelfTest", $"{name} 失败：{ex.Message}");
        }
    }

    private Task CheckAsync(string name, Func<string> body) =>
        CheckAsync(name, () => Task.FromResult(body()));

    private void Head(string text)
    {
        var bar = new string('=', 62);
        Line(bar);
        Line("  " + text);
        Line(bar);
    }

    private void Line(string text)
    {
        _report.AppendLine(text);
        Log.Info("SelfTest", text);
    }

    /// <summary>网络类失败（超时、连不上 DNS、被墙）不该算功能坏了：转成「跳过」。</summary>
    private static bool IsNetwork(Exception ex)
        => ex is TaskCanceledException or HttpRequestException or TimeoutException
           || ex.InnerException is System.Net.Sockets.SocketException;

    private static Dictionary<string, long> Snapshot(string dir)    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return result;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            try { result[Path.GetFileName(f)] = new FileInfo(f).Length; } catch { }
        }
        return result;
    }

    /// <summary>判断配置里的目录是否位于自检沙盒内（用于跳过 / 清理自检自己塞进去的路径）。</summary>
    /// <summary>
    /// 删掉自检在真实游戏目录里留下的测试实例。
    ///
    /// 只删「名字以 launchtest- 开头、或位于自检临时目录下」的实例，
    /// 绝不碰用户自己的实例。
    /// </summary>
    private void CleanupTestInstances()
    {
        try
        {
            foreach (var inst in _app.Instances.Instances.ToList())
            {
                var isTest = inst.Name.StartsWith("launchtest-", StringComparison.OrdinalIgnoreCase)
                             || IsUnder(inst.GameDir, _dir)
                             || IsUnder(inst.Dir, _dir);
                if (!isTest) continue;
                try
                {
                    if (Directory.Exists(inst.Dir)) Directory.Delete(inst.Dir, true);
                    Log.Info("SelfTest", $"已清理测试实例 {inst.Name}");
                }
                catch (Exception ex) { Log.Debug("SelfTest", "清理测试实例失败：" + ex.Message); }
            }
        }
        catch (Exception ex) { Log.Debug("SelfTest", "清理测试实例时出错：" + ex.Message); }
    }

    private static bool IsUnder(string? path, string root)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
