using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 崩溃智能分析：把 crash-report / hs_err_pid / latest.log / 启动器实时输出放在一起看，
/// 每条判定都必须由「具体正则 + 文件行号」支撑，不靠单个关键词就下结论。
///
/// 设计取舍：
///  · 一次分析可能命中多条（例如「Java 版本过低」+「模组依赖缺失」），全部返回，
///    按置信度与严重度排序，界面只展示前 3 条，其余标成「也可能」；
///  · 证据保留绝对路径与行号，界面点一下就能跳到原文那一行；
///  · 没有 crash-report 时只从 latest.log 末尾推断，并在结论里写明依据；
///  · 一键动作只做可逆的实例级操作（改内存上限、把 jar 移到 mods-disabled），
///    其余一律是「打开目录 / 跳到设置」，不伪造「已修复」。
/// </summary>
public static class CrashAnalyzer
{
    // ---------------------------------------------------------------- 正则

    private static readonly RegexOptions Opt = RegexOptions.Compiled | RegexOptions.IgnoreCase;

    private static readonly Regex RxOom = new(
        @"(?:java\.lang\.)?OutOfMemoryError|Java heap space|GC overhead limit exceeded|insufficient memory for the Java Runtime Environment",
        Opt);
    private static readonly Regex RxXmx = new(@"-Xmx(\d+)([mMgG])\b", Opt);
    private static readonly Regex RxXms = new(@"-Xms(\d+)([mMgG])\b", Opt);
    private static readonly Regex RxHeapUpTo = new(@"up to (\d+) bytes \((\d+) MB\)|up to (\d+) MB", Opt);
    private static readonly Regex RxHeapMax = new(@"Max(?:imum)? heap[^\d]{0,12}(\d+)\s*MB", Opt);

    /// <summary>
    /// 「分配过大」：JVM 还没开始加载游戏就直接拒绝参数。
    /// 这和 OutOfMemoryError 是两回事（一个是运行时用满，一个是压根没分配成功），
    /// 但用户看到的都是「内存不足」，处置方向也一样是改 -Xmx，所以归到同一类里单独成条。
    /// </summary>
    private static readonly Regex RxHeapInvalid = new(
        @"Invalid maximum heap size|Could not reserve enough space for (?:object heap|\d+KB object heap)|" +
        @"Too small (?:maximum|initial) heap|The specified size exceeds the maximum representable size|" +
        @"Improperly specified VM option|Invalid -Xmx|Invalid -Xms|VM option '-Xm[sx]",
        Opt);

    private static readonly Regex RxUnsupportedClass = new(@"UnsupportedClassVersionError", Opt);
    private static readonly Regex RxClassMajor = new(@"class file version (\d+)(?:\.\d+)?", Opt);
    private static readonly Regex RxRecognizes = new(@"only recognizes class file versions up to", Opt);
    private static readonly Regex RxJavaVersionLine = new(@"Java Version:\s*([0-9][0-9._\-]*)", Opt);
    private static readonly Regex RxJavaVmLine = new(@"Java VM Version:.*?(\d+)(?:\.|\b)", Opt);

    /// <summary>运行环境直接告知「需要 Java N」——常见于 1.20.5+ 的原版 / 模组启动器包装层。</summary>
    private static readonly Regex RxJavaRequires = new(
        @"requires Java (\d+)|(?:Java|JDK)\s*(\d+)\s*(?:or (?:higher|later|newer)|is required|\+)|requires at least Java (\d+)|" +
        @"Minecraft[^\r\n]{0,80}requires Java (\d+)",
        Opt);

    private static readonly Regex RxMandatory = new(
        @"Missing or unsupported mandatory dependencies|ModResolutionException", Opt);
    private static readonly Regex RxRequiresMissing = new(
        @"requires (?:any )?version ([0-9][0-9A-Za-z.\-]*) of ([A-Za-z0-9_\-]+),?\s+which is missing",
        Opt);
    private static readonly Regex RxWhichMissing = new(@"of ([A-Za-z0-9_\-]+),?\s+which is missing", Opt);
    private static readonly Regex RxRequester = new(@"Mod '([^']+)' \(([^)]+)\)", Opt);
    private static readonly Regex RxForgeMissing = new(
        @"Mod ID:\s*'([^']+)',?\s*Requested by:\s*'([^']+)'", Opt);

    private static readonly Regex RxMinecraftReq = new(
        @"requires (?:any )?version ([0-9][0-9A-Za-z.\-]*) of minecraft", Opt);
    private static readonly Regex RxLoaderReq = new(
        @"requires (?:any )?version ([0-9][0-9A-Za-z.\-]*) of (fabricloader|fabric-loader|quilt_loader|neoforge|forge)",
        Opt);
    private static readonly Regex RxLoadingHeader = new(
        @"Loading Minecraft ([\d.]+) with (Fabric|Quilt|Forge|NeoForge) Loader ([\d.]+)", Opt);

    private static readonly Regex RxDuplicate = new(
        @"DuplicateModsFoundException|Duplicate mods? found|duplicate mod id|two versions of|found duplicate", Opt);
    private static readonly Regex RxModCount = new(@"Loading (\d+) mods?\b", Opt);
    private static readonly Regex RxDupJar = new(@"([A-Za-z0-9_.+\-]+\.jar)\b", Opt);
    private static readonly Regex RxDupModName = new(@"mod '([^']+)' \(([^)]+)\)", Opt);

    private static readonly Regex RxMixin = new(
        @"Mixin apply failed|MixinApplyError|Mixin transformation of|Critical injection failure|InjectionError", Opt);
    private static readonly Regex RxMixinAlready = new(
        @"already (?:applied|injected|transformed)|another mod already|duplicate mixin|was already transformed", Opt);
    private static readonly Regex RxMixinFromMod = new(@"from mod ([A-Za-z0-9_\-\.]+)", Opt);
    private static readonly Regex RxMixinConfig = new(@"\b([a-z0-9_\-]+)\.mixins\.json", Opt);
    private static readonly Regex RxForgeModId = new(@"Mod ID:\s*'([^']+)'", Opt);
    private static readonly Regex RxIncompatibleSet = new(@"Incompatible mods? (?:set|found)", Opt);

    private static readonly Regex RxNoSuchMethod = new(@"NoSuchMethodError|NoSuchFieldError", Opt);
    private static readonly Regex RxClassMissing = new(
        @"NoClassDefFoundError|ClassNotFoundException", Opt);

    /// <summary>从异常行里抠出真正的类名 / 方法名，结论里点名到「谁找不到谁」。</summary>
    private static readonly Regex RxMissingClass = new(
        @"NoClassDefFoundError:\s*([^\s]+)|ClassNotFoundException:\s*([^\s]+)", Opt);
    private static readonly Regex RxMissingMethod = new(
        @"NoSuchMethodError:\s*'?([^'\r\n]+?)'?\s*$|NoSuchFieldError:\s*'?([^'\r\n]+?)'?\s*$", Opt);
    private static readonly Regex RxForgePackage = new(@"net[/.]minecraftforge[/.]|net[/.]neoforged[/.]", Opt);
    private static readonly Regex RxFabricPackage = new(@"net[/.]fabricmc[/.]", Opt);
    private static readonly Regex RxMcMapped = new(@"net[/.]minecraft[/.](?:client|server|world|entity|block)", Opt);

    private static readonly Regex RxRegionBroken = new(
        @"Region file .* is (?:truncated|corrupt|invalid)|Region file .* (?:truncated|corrupt)|Chunk file at .* is missing|Compressed stream is corrupted",
        Opt);
    private static readonly Regex RxWorldCorrupt = new(
        @"\b(?:corrupt|corrupted|corruption)\b[^\r\n]{0,60}\b(?:world|chunk|region|level\.dat|save)\b",
        Opt);
    private static readonly Regex RxLevelDat = new(@"level\.dat", Opt);
    /// <summary>只有「读/写 level.dat 失败」才算世界损坏；正常备份日志也会提 level.dat，必须排除。</summary>
    private static readonly Regex RxWorldError = new(
        @"corrupt|truncated|failed to (?:read|load|parse|open|save)|unable to (?:read|load|open)|invalid|can't (?:read|load|open)|could not (?:read|load|open)|exception",
        Opt);
    private static readonly Regex RxWorldName = new(
        @"saves[/\\]([^/\\\r\n""']+)|world\s+'([^']+)'", Opt);

    private static readonly Regex RxPackMeta = new(@"pack\.mcmeta", Opt);
    private static readonly Regex RxPackFail = new(
        @"Failed to load resource pack|Couldn't load resource pack|Unable to load resource pack|Failed to load pack|resource pack[^\r\n]{0,40}(?:invalid|corrupt|broken)|ZipException|Invalid pack format|pack format \d+ is too (?:old|new)",
        Opt);
    private static readonly Regex RxPackPath = new(@"resourcepacks[/\\]([^/\\\r\n""']+)", Opt);
    private static readonly Regex RxPackName = new(
        @"(?:resource pack|pack)\s+['""]?([^'""\r\n]{2,60})['""]?\s+(?:failed|is invalid|is corrupt|could not)",
        Opt);

    /// <summary>光影失败：Iris / Oculus / OptiFine 的着色器编译或加载错误。</summary>
    private static readonly Regex RxShaderFail = new(
        @"Failed to (?:load|compile|link) shader|Shader compilation failed|Could not compile (?:the )?shader|" +
        @"GLSL[^\r\n]{0,60}(?:error|failed|invalid)|shader(?:pack)?[^\r\n]{0,80}(?:exception|corrupt|invalid|failed to (?:load|compile))|" +
        @"iris[^\r\n]{0,100}(?:exception|error|failed|crash)|optifine[^\r\n]{0,100}(?:exception|error|failed|crash)|oculus[^\r\n]{0,100}(?:exception|error|failed)",
        Opt);
    private static readonly Regex RxShaderPath = new(@"shaderpacks[/\\]([^/\\\r\n""']+)", Opt);
    private static readonly Regex RxShaderName = new(
        @"(?:shader(?:pack)?|program)\s+['""]?([^'""\r\n]{2,60})['""]?\s+(?:failed|is invalid|could not|threw)", Opt);

    private static readonly Regex RxAccess = new(
        @"AccessDeniedException|Access is denied|Permission denied|PermissionDenied|UnauthorizedAccessException|拒绝访问|只读文件系统|Read-only file system",
        Opt);
    private static readonly Regex RxReadOnly = new(@"Read-only file system|只读文件系统", Opt);
    private static readonly Regex RxDisk = new(
        @"No space left on device|not enough space on the disk|There is not enough space|磁盘空间不足|disk (?:is )?full",
        Opt);

    private static readonly Regex RxGlfw = new(
        @"GLFW error|Pixel format not accelerated|Failed to create GLFW window|Could not create OpenGL context|OpenGL is not supported|Failed to create window",
        Opt);
    private static readonly Regex RxAccessViolation = new(@"EXCEPTION_ACCESS_VIOLATION", Opt);
    private static readonly Regex RxNativeGraphics = new(
        @"nvoglv64|nvwgf2umx|atio6axx|amdvlk|igdumdim|ig[0-9]*d?10umd|opengl32|lwjgl|glfw|vulkan-1", Opt);

    private static readonly Regex RxErrorLine = new(@"Exception|Error|Caused by|FATAL|ERROR", Opt);

    // ---------------------------------------------------------------- 对外入口

    /// <summary>实例目录 + 退出码 + 最近输出。界面与自测都用这个。</summary>
    public static CrashAnalysis Analyze(McInstance instance, int exitCode,
        IReadOnlyList<string>? recentOutput = null, double? secondsSinceLaunch = null)
        => AnalyzeCore(
            new[] { instance.ContentRoot, instance.Dir, instance.GameDir },
            exitCode, recentOutput, secondsSinceLaunch,
            instance.DisplayName ?? instance.Name,
            instance.VersionId,
            instance.MemoryMb);

    /// <summary>只知道目录时用（自测 / 服务端目录）。</summary>
    public static CrashAnalysis Analyze(string? contentRoot, int exitCode,
        IReadOnlyList<string>? recentOutput = null, double? secondsSinceLaunch = null)
        => AnalyzeCore(new[] { contentRoot }, exitCode, recentOutput, secondsSinceLaunch, null, null, null);

    /// <summary>环境预检失败时没有日志，把旧诊断包成一条结论。</summary>
    public static CrashAnalysis FromDiagnosis(LaunchDiagnosis diagnosis)
    {
        var permission = diagnosis.Permission;
        var finding = new CrashFinding(
            permission ? CrashKind.DiskOrPermission : CrashKind.Unknown,
            "launcher-diagnosis",
            diagnosis.Title,
            0.55,
            diagnosis.Summary,
            diagnosis.Advice.Count > 0
                ? diagnosis.Advice.Select(a => new CrashAdvice(a)).ToList()
                : new List<CrashAdvice> { new("展开日志查看第一条异常。") },
            new[] { new CrashEvidence("启动器诊断", 0, diagnosis.Summary) },
            Array.Empty<string>());
        return new CrashAnalysis(new[] { finding }, diagnosis.CrashReport, null,
            "启动器诊断", Array.Empty<string>(),
            string.IsNullOrEmpty(diagnosis.CrashReport) ? "依据启动器环境预检" : "依据 " + diagnosis.CrashReport,
            null, null, diagnosis.ExitCode, null, diagnosis.SecondsSinceLaunch);
    }

    public static string KindText(CrashKind kind) => kind switch
    {
        CrashKind.OutOfMemory => "内存不足",
        CrashKind.JavaVersionMismatch => "Java 版本不符",
        CrashKind.MissingDependency => "缺少依赖",
        CrashKind.DuplicateOrWrongLoader => "重复安装 / 加载器不匹配",
        CrashKind.ModConflict => "模组冲突或不兼容",
        CrashKind.WorldCorrupt => "世界损坏",
        CrashKind.DiskOrPermission => "磁盘或权限",
        CrashKind.GraphicsDriver => "显卡驱动或 OpenGL",
        CrashKind.ResourcePackCorrupt => "资源包或数据包损坏",
        _ => "未知",
    };

    /// <summary>major version → 需要的 JDK 大版本（65=21、61=17、55=11、52=8 …）。</summary>
    public static int? JavaForClassVersion(int major) => major switch
    {
        >= 69 => 25,
        68 => 24,
        67 => 23,
        66 => 22,
        65 => 21,
        64 => 20,
        63 => 19,
        62 => 18,
        61 => 17,
        60 => 16,
        59 => 15,
        58 => 14,
        57 => 13,
        56 => 12,
        55 => 11,
        54 => 10,
        53 => 9,
        52 => 8,
        51 => 7,
        50 => 6,
        _ => null,
    };

    // ---------------------------------------------------------------- 文件装载

    private sealed record Source(string Label, string Path, IReadOnlyList<string> Lines, bool IsLog, int Offset = 0);

    private readonly record struct LineHit(Source Src, int Line, string Text)
    {
        public CrashEvidence Evidence => new(Src.Label, Line, Text,
            string.IsNullOrEmpty(Src.Path) ? null : Src.Path);
    }

    private sealed record ScanContext(
        IReadOnlyList<Source> Sources,
        string? CrashReport,
        string? LatestLog,
        string? ContentRoot,
        IReadOnlyList<string> ModJars,
        int ExitCode,
        double? Seconds,
        int? ConfiguredMemoryMb,
        string? InstanceName,
        string? VersionId,
        IReadOnlyList<string> LogTail,
        string TailSource,
        string Basis);

    private static CrashAnalysis AnalyzeCore(IEnumerable<string?> roots, int exitCode,
        IReadOnlyList<string>? recentOutput, double? seconds,
        string? instanceName, string? versionId, int? configuredMemoryMb)
    {
        var rootList = roots.Where(r => !string.IsNullOrWhiteSpace(r))
                            .Select(r => r!.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

        var (sources, crashReport, latestLog, foundFiles) = LoadSources(rootList, recentOutput);
        var modJars = ListModJars(rootList);
        var contentRoot = rootList.FirstOrDefault(Directory.Exists) ?? rootList.FirstOrDefault();

        var tail = ReadTail(latestLog ?? crashReport, recentOutput, 200);
        var tailSource = latestLog is not null ? RelLabel(latestLog, contentRoot)
            : crashReport is not null ? RelLabel(crashReport, contentRoot)
            : "启动器输出";
        var basis = BuildBasis(crashReport, latestLog, contentRoot);

        var ctx = new ScanContext(sources, crashReport, latestLog, contentRoot, modJars,
            exitCode, seconds, configuredMemoryMb, instanceName, versionId, tail, tailSource, basis);

        var findings = new List<CrashFinding>();
        Add(findings, RuleOutOfMemory(ctx));
        Add(findings, RuleJavaVersion(ctx));
        Add(findings, RuleMissingDependency(ctx));
        Add(findings, RuleDuplicate(ctx));
        Add(findings, RuleWrongLoader(ctx));
        Add(findings, RuleMixinConflict(ctx));
        Add(findings, RuleWorldCorrupt(ctx));
        Add(findings, RuleResourcePack(ctx));
        Add(findings, RuleShaders(ctx));
        Add(findings, RuleDiskPermission(ctx));
        Add(findings, RuleGraphics(ctx));

        findings = Rank(Finalize(findings, ctx));
        if (findings.Count == 0 && exitCode != 0)
            findings.Add(BuildUnknown(ctx));

        var crashTime = ParseCrashTime(sources, crashReport, latestLog);
        return new CrashAnalysis(findings, crashReport, latestLog, tailSource, tail, basis,
            instanceName, versionId, exitCode, crashTime, seconds)
        {
            FoundFiles = foundFiles,
            ContentRoot = contentRoot,
        };
    }

    private static void Add(List<CrashFinding> list, CrashFinding? finding)
    {
        if (finding is not null) list.Add(finding);
    }

    private static (List<Source> Sources, string? Crash, string? Log, List<string> Found) LoadSources(
        IReadOnlyList<string> roots, IReadOnlyList<string>? recentOutput)
    {
        var sources = new List<Source>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        string? crash = null;
        string? log = null;

        void AddFile(string path, string root, bool isLog, bool gameSide = true, int tail = 0)
        {
            if (!seen.Add(path)) return;
            var lines = ReadLines(path);
            if (lines.Count == 0) return;

            // tail > 0：只保留末尾若干行（启动器日志可能跨多次启动，前面的旧记录不能当本次证据），
            // Offset 记录被截掉的行数，证据行号仍然指向原文件里的真实行。
            var offset = 0;
            if (tail > 0 && lines.Count > tail)
            {
                offset = lines.Count - tail;
                lines = lines.Skip(offset).ToList();
            }

            sources.Add(new Source(RelLabel(path, root), path, lines, isLog, offset));
            if (gameSide && !found.Contains(path, StringComparer.OrdinalIgnoreCase))
                found.Add(path);
        }

        foreach (var root in roots)
        {
            foreach (var file in NewestFiles(Path.Combine(root, "crash-reports"), "crash-*.txt", 1))
            {
                crash ??= file;
                AddFile(file, root, false);
            }

            foreach (var file in NewestFiles(root, "hs_err_pid*.log", 1))
            {
                crash ??= file;
                AddFile(file, root, false);
            }

            foreach (var file in NewestFiles(Path.Combine(root, "logs"), "hs_err_pid*.log", 1))
            {
                crash ??= file;
                AddFile(file, root, false);
            }

            var latest = Path.Combine(root, "logs", "latest.log");
            if (File.Exists(latest))
            {
                log ??= latest;
                AddFile(latest, root, true);
            }

            // debug.log 是本次会话的完整版（含 latest.log 被截断前的细节），
            // 崩溃常常发生在「latest.log 只写了三行」的阶段，这时候它才是唯一线索。
            var debug = Path.Combine(root, "logs", "debug.log");
            if (File.Exists(debug))
            {
                log ??= debug;
                AddFile(debug, root, true);
            }

            // 上一次会话被游戏滚成 年-月-日-N.log.gz：这里不读压缩包，
            // 但至少要能在「没有 latest.log」时告诉用户日志去哪了（Basis 会写清楚）。
        }

        // 启动器自己的日志（Core/Log.cs 写在这里）：用来确认启动器选的 Java / 内存 / 是否提前中止。
        // 它不算「游戏崩溃日志」，所以不放进 FoundFiles，界面不会拿它冒充 crash-report。
        foreach (var file in NewestFiles(Paths.LogsDir, "quartzcraft-*.log", 1))
            AddFile(file, Paths.LogsDir, true, gameSide: false, tail: 1500);

        if (recentOutput is { Count: > 0 })
            sources.Add(new Source("启动器输出", "", recentOutput, true));

        return (sources, crash, log, found);
    }

    private static IEnumerable<string> NewestFiles(string dir, string pattern, int take)
    {
        try
        {
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return new DirectoryInfo(dir).GetFiles(pattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(take)
                .Select(f => f.FullName)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>按共享读方式读文本行（日志可能正被游戏占用，不能独占打开）。</summary>
    public static IReadOnlyList<string> ReadTextLines(string path) => ReadLines(path);

    private static IReadOnlyList<string> ReadLines(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lines = new List<string>(1024);
            while (reader.ReadLine() is { } line && lines.Count < 40000)
                lines.Add(line);
            return lines;
        }
        catch { return Array.Empty<string>(); }
    }

    private static IReadOnlyList<string> ReadTail(string? path, IReadOnlyList<string>? fallback, int count)
    {
        var lines = path is not null ? ReadLines(path) : Array.Empty<string>();
        if (lines.Count > 0) return lines.Skip(Math.Max(0, lines.Count - count)).ToList();
        if (fallback is { Count: > 0 }) return fallback.Skip(Math.Max(0, fallback.Count - count)).ToList();
        return Array.Empty<string>();
    }

    private static string BuildBasis(string? crash, string? log, string? root)
    {
        if (crash is not null && log is not null)
            return $"依据 {RelLabel(crash, root)}（最新崩溃报告），并对照 {RelLabel(log, root)}";
        if (crash is not null)
            return $"依据 {RelLabel(crash, root)}（最新崩溃报告）";
        if (log is not null)
            return $"未找到 crash-report，依据 {RelLabel(log, root)} 末尾 200 行推断";
        return "没有找到游戏日志文件，只能依据退出码、启动器日志与实时输出判断";
    }

    private static DateTime? ParseCrashTime(IReadOnlyList<Source> sources, string? crash, string? log)
    {
        foreach (var source in sources)
        {
            if (source.IsLog) continue;
            foreach (var line in source.Lines.Take(80))
            {
                var text = line.Trim();
                if (!text.StartsWith("Time:", StringComparison.OrdinalIgnoreCase)) continue;
                var raw = text[5..].Trim();
                if (DateTime.TryParse(raw, out var time)) return time;
            }
        }
        try
        {
            var path = crash ?? log;
            if (path is not null && File.Exists(path)) return File.GetLastWriteTime(path);
        }
        catch { }
        return null;
    }

    private static string RelLabel(string path, string? root)
    {
        try
        {
            if (!string.IsNullOrEmpty(root) && Paths.IsSubPath(root, path))
                return Path.GetRelativePath(root, path).Replace('\\', '/');
        }
        catch { }
        return Path.GetFileName(path);
    }

    private static string Excerpt(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= 200) return trimmed;
        var cut = 200;
        if (char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut] + "…";
    }

    private static List<LineHit> Find(ScanContext ctx, Regex rx, int max = 3)
    {
        var hits = new List<LineHit>();
        foreach (var source in ctx.Sources)
        {
            for (var i = 0; i < source.Lines.Count && hits.Count < max; i++)
            {
                var line = source.Lines[i];
                if (string.IsNullOrWhiteSpace(line) || !rx.IsMatch(line)) continue;
                hits.Add(new LineHit(source, i + 1 + source.Offset, Excerpt(line)));
            }
            if (hits.Count >= max) break;
        }
        return hits;
    }

    private static List<LineHit> FindAll(ScanContext ctx, Regex rx)
    {
        var hits = new List<LineHit>();
        foreach (var source in ctx.Sources)
        {
            for (var i = 0; i < source.Lines.Count; i++)
            {
                var line = source.Lines[i];
                if (string.IsNullOrWhiteSpace(line) || !rx.IsMatch(line)) continue;
                hits.Add(new LineHit(source, i + 1 + source.Offset, Excerpt(line)));
            }
        }
        return hits;
    }

    private static List<CrashEvidence> Evidence(IEnumerable<LineHit> hits, int max = 3)
        => hits.Take(max).Select(h => h.Evidence).ToList();

    private static double Clamp(double value) => Math.Round(Math.Clamp(value, 0.05, 0.99), 2);

    private static string? FirstGroup(IEnumerable<LineHit> hits, Regex rx, int group = 1)
    {
        foreach (var hit in hits)
        {
            var match = rx.Match(hit.Text);
            if (match.Success && match.Groups[group].Success) return match.Groups[group].Value.Trim();
        }
        return null;
    }

    /// <summary>从 NoClassDefFoundError / NoSuchMethodError 行里抠第一个非空捕获组。</summary>
    private static string? ExtractMissingName(IEnumerable<LineHit> hits, Regex rx)
    {
        foreach (var hit in hits)
        {
            var match = rx.Match(hit.Text);
            if (!match.Success) continue;
            for (var g = 1; g < match.Groups.Count; g++)
            {
                if (!match.Groups[g].Success) continue;
                var value = match.Groups[g].Value.Trim().Trim('\'', '"');
                if (value.Length > 0) return value.Length > 160 ? value[..160] + "…" : value;
            }
        }
        return null;
    }

    /// <summary>类名太长时只留最后一段，标题里放全限定名会挤爆一行。</summary>
    private static string ShortName(string value)
    {
        var cut = value.LastIndexOfAny(new[] { '.', '/', '$' });
        var name = cut >= 0 && cut < value.Length - 1 ? value[(cut + 1)..] : value;
        return name.Length > 48 ? name[..48] + "…" : name;
    }

    // ---------------------------------------------------------------- 规则：内存不足

    private static CrashFinding? RuleOutOfMemory(ScanContext ctx)
    {
        var oomHits = Find(ctx, RxOom, 3);
        var heapMb = DetectHeapMb(ctx);
        var mods = CountMods(ctx);
        var adviceMb = SuggestMemory(heapMb, mods);

        // 0) 分配过大：JVM 直接拒绝 -Xmx/-Xms，游戏连主类都没进去。
        //    这不是「用满了」，而是「一开始就给了系统承受不了的数字」，
        //    必须单独成条，否则用户会照着 OOM 的建议继续加内存，越加越起不来。
        var invalidHeap = Find(ctx, RxHeapInvalid, 2);
        if (invalidHeap.Count > 0)
        {
            var requested = heapMb;
            var total = MemoryAdvisor.TotalMemoryMb();
// 分配过大时不能沿用「比当前再多一点」的算法，必须回到按物理内存算出的安全值。
            var target = MemoryAdvisor.Recommend(mods).MemoryMb;
            target = Math.Clamp(target / 512 * 512, 1024, 6144);
            if (requested is > 0 && target >= requested) target = Math.Max(1024, total / 2 / 512 * 512);

            var evidence = Evidence(invalidHeap.Concat(Find(ctx, RxXmx, 1)).Concat(Find(ctx, RxXms, 1))
                .DistinctBy(e => (e.Src.Path, e.Line)), 3);
            var requestedText = requested is > 0 ? $"{requested} MB" : "当前的 -Xmx 值";

            return new CrashFinding(
                CrashKind.OutOfMemory,
                "oom-heap-config",
                $"内存参数分配过大：{requestedText} 超出系统可提交范围",
                Clamp(0.95),
                $"物理内存约 {total / 1024.0:0.#} GB，但 JVM 被要求预留 {requestedText} 的堆；" +
                "Windows 还要给系统、显存映射和 32 位地址空间留余量，于是 JVM 在启动阶段直接报 “Could not reserve enough space”。",
                new List<CrashAdvice>
                {
                    new($"把本实例最大内存从 {requestedText} 降到 {target} MB（物理内存的一半左右，别把整机内存都塞给 Java）。",
                        new CrashFix(CrashFixKind.RaiseMemory, $"设为 {target} MB", target.ToString(), Mutates: true)),
                    new($"确认 -Xms 不大于 -Xmx；当前物理内存 {total / 1024.0:0.#} GB，32 位 Java 最多只能给到约 1 GB。",
                        new CrashFix(CrashFixKind.OpenInstanceSettings, "查看 Java / 内存设置")),
                    new("如果确实要开超大整合包，先关掉浏览器、录屏和别的游戏，或直接加内存条。",
                        new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                },
                evidence,
                FileList(ctx, evidence, null));
        }

        if (oomHits.Count > 0)
        {
            var confidence = 0.94;
            if (oomHits.Any(h => h.Text.Contains("Java heap space", StringComparison.OrdinalIgnoreCase))) confidence += 0.02;
            if (heapMb is > 0 and < 2048) confidence += 0.01;

            var heapText = heapMb is > 0 ? $"{heapMb} MB" : "当前值";
            var cause = heapMb is > 0
                ? $"JVM 的最大堆只有 {heapMb} MB，游戏（{mods} 个模组）在运行中把它用满了，无法再分配对象。"
                : "JVM 分配到的堆内存被用满，游戏无法继续分配对象。";

            var heapEvidence = Find(ctx, RxXmx, 1);
            if (heapEvidence.Count == 0) heapEvidence = Find(ctx, RxHeapUpTo, 1);
            var evidence = Evidence(oomHits.Concat(heapEvidence).DistinctBy(e => (e.Src.Path, e.Line)));

            return new CrashFinding(
                CrashKind.OutOfMemory,
                "oom-explicit",
                heapMb is > 0 ? $"内存不足：{heapText} 的堆已被用满" : "内存不足（Java heap space）",
                Clamp(confidence),
                cause,
                new List<CrashAdvice>
                {
                    new($"把本实例最大内存从 {heapText} 提高到 {adviceMb} MB（写入实例配置，可随时改回）。",
                        new CrashFix(CrashFixKind.RaiseMemory, $"提高内存到 {adviceMb} MB", adviceMb.ToString(), Mutates: true)),
                    new("关闭浏览器、录屏、其他游戏等占内存的程序；确认使用 64 位 Java（32 位 Java 最多只能给到 1 GB）。",
                        new CrashFix(CrashFixKind.OpenInstanceSettings, "查看 Java 设置")),
                    new(mods > 0
                            ? $"当前实例有 {mods} 个模组：先减少重型模组（光影、超大整合包），或按实际物理内存降到 4~6 GB。"
                            : "如果物理内存本身不足，先加内存条；临时可把渲染距离调低。",
                        new CrashFix(CrashFixKind.OpenMods, "打开模组目录")),
                },
                evidence,
                FileList(ctx, evidence, mods > 0 ? $"{mods} 个模组（mods/*.jar）" : null));
        }

        // 退出码 1 + 堆参数明显偏小：日志没写 OOM，也按疑似处理；有更强结论时会在 Finalize 里让位。
        if (ctx.ExitCode == 1 && heapMb is > 0 and < 2048)
        {
            var evidence = Find(ctx, RxXmx, 1);
            if (evidence.Count == 0) evidence = Find(ctx, RxHeapUpTo, 1);
            if (evidence.Count == 0) return null;

            return new CrashFinding(
                CrashKind.OutOfMemory,
                "oom-small-heap",
                $"疑似内存不足（-Xmx 仅 {heapMb} MB）",
                Clamp(0.62),
                $"退出码 1，且日志显示最大堆只有 {heapMb} MB；这个值跑现代版本（尤其带模组）通常不够。",
                new List<CrashAdvice>
                {
                    new($"把本实例最大内存提高到 {adviceMb} MB 后重试。",
                        new CrashFix(CrashFixKind.RaiseMemory, $"提高内存到 {adviceMb} MB", adviceMb.ToString(), Mutates: true)),
                    new("如果改完仍退出 1，展开原始日志找第一条 Exception，再重新分析。",
                        new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                },
                Evidence(evidence),
                FileList(ctx, evidence, null));
        }

        return null;
    }

    private static int? DetectHeapMb(ScanContext ctx)
    {
        foreach (var source in ctx.Sources)
        {
            foreach (var line in source.Lines)
            {
                var match = RxXmx.Match(line);
                if (!match.Success) continue;
                if (!int.TryParse(match.Groups[1].Value, out var value) || value <= 0) continue;
                return match.Groups[2].Value.Equals("g", StringComparison.OrdinalIgnoreCase) ? value * 1024 : value;
            }
        }
        foreach (var source in ctx.Sources)
        {
            foreach (var line in source.Lines)
            {
                var match = RxHeapUpTo.Match(line);
                if (match.Success)
                {
                    var digits = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                    if (int.TryParse(digits, out var value) && value > 0) return value;
                }
                var max = RxHeapMax.Match(line);
                if (max.Success && int.TryParse(max.Groups[1].Value, out var mb) && mb > 0) return mb;
            }
        }
        return ctx.ConfiguredMemoryMb is > 0 ? ctx.ConfiguredMemoryMb : null;
    }

    private static int CountMods(ScanContext ctx)
    {
        if (ctx.ModJars.Count > 0) return ctx.ModJars.Count;

        // 日志里通常会写 "Loading 58 mods:"：运行区 / 只读共享实例的 mods 目录
        // 可能不在我们扫描的根目录下，这行是更可靠的计数来源。
        foreach (var source in ctx.Sources)
        {
            foreach (var line in source.Lines)
            {
                var match = RxModCount.Match(line);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var count) && count > 0)
                    return count;
            }
        }

        try
        {
            return ctx.ContentRoot is null ? 0 : MemoryAdvisor.CountMods(ctx.ContentRoot);
        }
        catch { return 0; }
    }

    private static int SuggestMemory(int? currentMb, int mods)
    {
        var current = currentMb ?? 2048;
        var recommended = MemoryAdvisor.Recommend(mods).MemoryMb;
        var suggested = Math.Max(recommended, current + 1024);
        if (current >= 6144) suggested = 6144;
        suggested = Math.Clamp(suggested, 1024, 6144);
        suggested = (suggested + 511) / 512 * 512;
        if (suggested <= current && current < 6144)
            suggested = Math.Min(6144, ((current / 512) + 1) * 512);
        return suggested;
    }

    // ---------------------------------------------------------------- 规则：Java 版本

    private static CrashFinding? RuleJavaVersion(ScanContext ctx)
    {
        var unsupported = Find(ctx, RxUnsupportedClass, 2);
        var classMajor = Find(ctx, RxClassMajor, 3);
        var recognizes = Find(ctx, RxRecognizes, 1);
        // 「requires Java 8」这类话也常出现在模组描述里；只有错误行，或明确写「but/found/
        // unsupported」的句子，才是本次崩溃的判据。
        var javaReq = FindAll(ctx, RxJavaRequires)
            .Where(h => RxErrorLine.IsMatch(h.Text)
                        || h.Text.Contains("but ", StringComparison.OrdinalIgnoreCase)
                        || h.Text.Contains("was found", StringComparison.OrdinalIgnoreCase)
                        || h.Text.Contains("not found", StringComparison.OrdinalIgnoreCase)
                        || h.Text.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToList();
        if (unsupported.Count == 0 && classMajor.Count == 0 && javaReq.Count == 0) return null;

        int? major = null;
        foreach (var hit in classMajor)
        {
            var match = RxClassMajor.Match(hit.Text);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var value))
            {
                major = value;
                break;
            }
        }

        // 只有「class file version」出现在别处（例如某个模组自己的日志）不能判定 Java 版本不对；
        // 必须同时有 UnsupportedClassVersionError、JVM 明说「只认到 61.0」，或环境明确写「requires Java N」。
        if (unsupported.Count == 0 && !(major is > 0 && recognizes.Count > 0) && javaReq.Count == 0) return null;

        var needed = major is null ? null : JavaForClassVersion(major.Value);
        if (needed is null && javaReq.Count > 0)
        {
            foreach (var hit in javaReq)
            {
                var match = RxJavaRequires.Match(hit.Text);
                if (!match.Success) continue;
                foreach (var group in new[] { 1, 2, 3, 4 })
                {
                    if (!match.Groups[group].Success) continue;
                    if (int.TryParse(match.Groups[group].Value, out var value) && value is >= 8 and <= 30)
                    {
                        needed = value;
                        break;
                    }
                }
                if (needed is not null) break;
            }
        }

        var currentJava = FirstGroup(Find(ctx, RxJavaVersionLine, 1), RxJavaVersionLine);
        if (currentJava is null)
        {
            var vm = Find(ctx, RxJavaVmLine, 1);
            currentJava = vm.Count > 0 ? RxJavaVmLine.Match(vm[0].Text).Groups[1].Value : null;
        }

        var evidence = Evidence(classMajor.Concat(unsupported).Concat(javaReq)
            .DistinctBy(e => (e.Src.Path, e.Line)));
        if (evidence.Count < 2)
        {
            var javaLine = Find(ctx, RxJavaVersionLine, 1);
            if (javaLine.Count > 0) evidence = evidence.Concat(Evidence(javaLine)).Take(3).ToList();
        }

        var title = needed is null
            ? "Java 版本不符：class file version 超出当前 Java"
            : $"Java 版本不符：需要 Java {needed}，当前是 Java {currentJava ?? "更低版本"}";
        var cause = major is not null
            ? $"游戏类文件是 class file version {major}（对应 Java {needed}）编译的，当前运行时版本更低。"
            : needed is not null
                ? $"崩溃报告 / 启动日志明确要求 Java {needed}，当前实例选中的运行时是 Java {currentJava ?? "更低版本"}。"
                : "游戏类文件由更高版本的 JDK 编译，当前 Java 运行时无法读取。";

        var fixes = new List<CrashAdvice>
        {
            new(needed is null
                    ? "到「实例设置 → Java 运行时」换一个更新的 Java，并确认启动器能检测到它。"
                    : $"把实例的 Java 运行时换成 Java {needed}：点右侧打开实例设置，选 Java {needed}（本机没有就先安装）。",
                new CrashFix(CrashFixKind.OpenInstanceSettings,
                    "打开实例设置", needed?.ToString())),
            new("1.20.5 及以上用 Java 21；1.18~1.20.4 用 Java 17；1.17 用 Java 16；1.16 及以下用 Java 8。"),
            new("不要选 32 位 Java：内存上限与部分原生库都会受限。"),
        };

        return new CrashFinding(
            CrashKind.JavaVersionMismatch,
            "java-class-version",
            title,
            Clamp(0.97),
            cause,
            fixes,
            evidence,
            FileList(ctx, evidence, null));
    }

    // ---------------------------------------------------------------- 规则：缺少依赖

    private static CrashFinding? RuleMissingDependency(ScanContext ctx)
    {
        var marker = Find(ctx, RxMandatory, 3);
        var requiresMissing = FindAll(ctx, RxRequiresMissing);
        var whichMissing = FindAll(ctx, RxWhichMissing);
        bool hasMarker = marker.Count > 0 || whichMissing.Count > 0 || requiresMissing.Count > 0;
        if (!hasMarker) return null;

        var missing = new List<string>();
        var requesters = new List<string>();

        void AddUnique(List<string> list, string value)
        {
            value = value.Trim();
            if (value.Length < 2 || value.Length > 60) return;
            if (value.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) return;
            if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
        }

        foreach (var hit in requiresMissing)
        {
            var match = RxRequiresMissing.Match(hit.Text);
            if (!match.Success) continue;
            AddUnique(missing, match.Groups[2].Value);
            var req = RxRequester.Match(hit.Text);
            if (req.Success) AddUnique(requesters, req.Groups[2].Value);
        }
        foreach (var hit in whichMissing)
        {
            var match = RxWhichMissing.Match(hit.Text);
            if (match.Success) AddUnique(missing, match.Groups[1].Value);
            var req = RxRequester.Match(hit.Text);
            if (req.Success) AddUnique(requesters, req.Groups[2].Value);
        }

        // Forge 的 mandatory 段落：缺失模块与请求者分列在同一条 "Mod ID / Requested by" 里。
        foreach (var hit in FindAll(ctx, RxForgeMissing))
        {
            var match = RxForgeMissing.Match(hit.Text);
            if (!match.Success) continue;
            AddUnique(missing, match.Groups[1].Value);
            AddUnique(requesters, match.Groups[2].Value);
        }

        if (missing.Count == 0 && !hasMarker) return null;

        var evidence = Evidence(marker.Concat(requiresMissing).Concat(whichMissing)
            .DistinctBy(e => (e.Src.Path, e.Line)), 3);
        if (evidence.Count == 0) evidence = Evidence(FindAll(ctx, RxForgeMissing), 3);

        var modJar = FindModJar(ctx.ModJars, requesters);
        var what = missing.Count > 0 ? string.Join("、", missing.Take(3)) : "未知前置模组";
        var confidence = marker.Count > 0 ? 0.94 : 0.88;

        var advice = new List<CrashAdvice>
        {
            new($"安装前置 {what}：到「资源下载」按当前游戏版本 + 加载器筛选后装它。",
                new CrashFix(CrashFixKind.OpenDownload, "打开资源下载")),
        };
        if (modJar is not null)
            advice.Add(new($"临时绕过：先禁用依赖它的 {Path.GetFileName(modJar)}，确认游戏能起来。",
                new CrashFix(CrashFixKind.DisableMod, $"禁用 {Path.GetFileName(modJar)}", modJar, Mutates: true)));
        else if (requesters.Count > 0)
            advice.Add(new($"在 mods 目录里找到并移走 {string.Join("、", requesters.Take(2))} 对应的 jar，确认是不是它引入了缺失依赖。",
                new CrashFix(CrashFixKind.OpenMods, "打开模组目录")));
        advice.Add(new("整合包出现这种情况请整包更新，不要只补单个 jar：版本对不上还会缺别的。",
            new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")));

        var files = new List<string>();
        files.AddRange(missing.Select(m => "前置：" + m));
        if (modJar is not null) files.Add("mods/" + Path.GetFileName(modJar));
        files.AddRange(FileList(ctx, evidence, null));

        return new CrashFinding(
            CrashKind.MissingDependency,
            "mod-missing-dependency",
            $"缺少前置模组：{what}",
            Clamp(confidence),
            requesters.Count > 0
                ? $"「{string.Join("、", requesters.Take(3))}」依赖 {what}，但 mods 目录里没有装它。"
                : $"有模组依赖 {what}，但 mods 目录里没有装它。",
            advice,
            evidence,
            files.Distinct().Take(6).ToList());
    }

    // ---------------------------------------------------------------- 规则：重复模组

    private static CrashFinding? RuleDuplicate(ScanContext ctx)
    {
        // 以加载器点名为准；磁盘上的同名多版本只用来确认/挑选要禁用哪一份，避免误伤正常的同前缀模组。
        var hits = Find(ctx, RxDuplicate, 3);
        if (hits.Count == 0) return null;
        var onDisk = FindDuplicateJars(ctx.ModJars, out var dupGroups);

        var names = new List<string>();
        // 加载器点名的那一行往往只有 "Duplicate mods found"，真正的模组名在紧随其后的条目里，
        // 所以额外扫一遍全部 "mod 'X' (id)" 行，标题才能直接说是哪个模组重复。
        // 只认「... from xxx.jar」这种加载器枚举出来的条目，别把正常模组列表也当重复证据。
        var moduleHits = FindAll(ctx, RxDupModName)
            .Where(h => h.Text.Contains(".jar", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var hit in hits.Concat(moduleHits))
        {
            var match = RxDupModName.Match(hit.Text);
            if (match.Success)
            {
                var name = match.Groups[1].Value.Trim();
                if (name.Length is >= 2 and <= 60 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    names.Add(name);
            }
        }

        var jars = new List<string>();
        foreach (var hit in hits)
            foreach (Match match in RxDupJar.Matches(hit.Text))
            {
                var name = match.Groups[1].Value;
                if (ctx.ModJars.FirstOrDefault(p =>
                        string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase)) is { } full)
                    jars.Add(full);
            }

        var disable = onDisk ?? jars.OrderBy(p => SafeWriteTime(p)).FirstOrDefault();
        var showName = names.Count > 0 ? string.Join("、", names.Take(2))
            : disable is not null ? Path.GetFileNameWithoutExtension(disable)
            : "同名模组";

        var evidence = Evidence(hits.Concat(moduleHits).DistinctBy(e => (e.Src.Path, e.Line)), 3);
        if (evidence.Count == 0 && disable is not null)
            evidence.Add(new CrashEvidence("mods/" + Path.GetFileName(disable), 0,
                "mods 目录里发现同一模组的多个版本", disable));

        var confidence = hits.Count > 0 ? 0.97 : 0.9;
        var advice = new List<CrashAdvice>();
        if (disable is not null)
            advice.Add(new($"保留最新版本，把多出来的那一份移到 mods-disabled（可随时移回）。",
                new CrashFix(CrashFixKind.DisableMod, $"禁用 {Path.GetFileName(disable)}", disable, Mutates: true)));
        else
            advice.Add(new("打开 mods 目录，按文件名找到同名模组的多个版本，只保留最新的一份。",
                new CrashFix(CrashFixKind.OpenMods, "打开模组目录")));
        advice.Add(new("整合包更新后常见：更新时间没删旧 jar，手动补模组也会这样。",
            new CrashFix(CrashFixKind.OpenMods, "打开模组目录")));
        advice.Add(new("改完重启启动器刷新模组列表；还报重复就展开日志看加载器点名的两个文件。",
            new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")));

        var files = new List<string>();
        if (disable is not null) files.Add("mods/" + Path.GetFileName(disable));
        foreach (var group in dupGroups.Take(3))
            files.Add(string.Join(" / ", group.Select(Path.GetFileName)));
        files.AddRange(FileList(ctx, evidence, null));

        return new CrashFinding(
            CrashKind.DuplicateOrWrongLoader,
            "mod-duplicate",
            $"重复安装模组：{showName} 有多个版本",
            Clamp(confidence),
            "同一个模组在 mods 目录里出现了两份（整合包更新残留 / 手动补 jar），加载器无法决定用哪个。",
            advice,
            evidence,
            files.Distinct().Take(6).ToList());
    }

    // ---------------------------------------------------------------- 规则：加载器 / 版本不匹配

    private static CrashFinding? RuleWrongLoader(ScanContext ctx)
    {
        var header = Find(ctx, RxLoadingHeader, 1);
        string? runningMc = null;
        string? runningLoaderName = null;
        string? runningLoaderVersion = null;
        if (header.Count > 0)
        {
            var match = RxLoadingHeader.Match(header[0].Text);
            if (match.Success)
            {
                runningMc = match.Groups[1].Value;
                runningLoaderName = match.Groups[2].Value;
                runningLoaderVersion = match.Groups[3].Value;
            }
        }

        // 1) 模组要求另一个 Minecraft 版本
        var mcReq = Find(ctx, RxMinecraftReq, 2);
        if (mcReq.Count > 0)
        {
            var required = FirstGroup(mcReq, RxMinecraftReq);
            var same = required is not null && runningMc is not null && SameVersion(required, runningMc);
            var evidence = Evidence(mcReq.Concat(header), 3);
            return new CrashFinding(
                CrashKind.DuplicateOrWrongLoader,
                "loader-minecraft-version",
                $"模组要求 Minecraft {required}，实例是 {runningMc ?? "未知版本"}",
                Clamp(same ? 0.72 : 0.9),
                "这个模组是为另一个游戏版本构建的；Fabric/Forge 启动时会校验 minecraft 版本并直接拒绝加载。",
                new List<CrashAdvice>
                {
                    new($"换成支持 {runningMc ?? "当前游戏版本"} 的模组版本（在资源下载里按实例版本筛选）。",
                        new CrashFix(CrashFixKind.OpenDownload, "打开资源下载")),
                    new("或者新建/升级到模组要求的游戏版本再一起使用；升级前先备份存档。",
                        new CrashFix(CrashFixKind.OpenSaves, "打开存档目录")),
                    new("确认加载器一致：Fabric 模组不能塞进 Forge 实例，反之亦然。",
                        new CrashFix(CrashFixKind.OpenMods, "打开模组目录")),
                },
                evidence,
                FileList(ctx, evidence, null));
        }

        // 2) 模组要求更高的加载器
        var loaderReq = Find(ctx, RxLoaderReq, 2);
        if (loaderReq.Count > 0)
        {
            var match = RxLoaderReq.Match(loaderReq[0].Text);
            var required = match.Groups[1].Value;
            var module = match.Groups[2].Value;
            var tooOld = runningLoaderVersion is null || CompareVersion(required, runningLoaderVersion) > 0;
            var evidence = Evidence(loaderReq, 2);
            return new CrashFinding(
                CrashKind.DuplicateOrWrongLoader,
                "loader-version-too-old",
                $"加载器版本过低（需要 {module} {required}）",
                Clamp(tooOld ? 0.88 : 0.7),
                $"模组要求 {module} {required}，当前实例使用的是 {runningLoaderVersion ?? "未知版本"}。",
                new List<CrashAdvice>
                {
                    new("新建一个加载器版本更高的实例，再把模组与存档迁过去；或换用支持当前加载器的模组旧版。",
                        new CrashFix(CrashFixKind.OpenInstanceSettings, "查看实例设置")),
                    new("升级加载器后先备份存档，部分模组会改写世界数据。",
                        new CrashFix(CrashFixKind.OpenSaves, "打开存档目录")),
                },
                evidence,
                FileList(ctx, evidence, null));
        }

        // 3) 混装 Fabric / Forge 模组：日志头写了 A，崩溃栈里却是 B 的类
        if (runningLoaderName is not null)
        {
            var loader = runningLoaderName.ToLowerInvariant();
            var foreign = loader.Contains("fabric") || loader.Contains("quilt")
                ? Find(ctx, RxForgePackage, 2)
                : Find(ctx, RxFabricPackage, 2);
            if (foreign.Count > 0)
            {
                var evidence = Evidence(foreign.Concat(header), 3);
                return new CrashFinding(
                    CrashKind.DuplicateOrWrongLoader,
                    "loader-mixed",
                    $"加载器用错：{runningLoaderName} 实例里加载了别的加载器的模组",
                    Clamp(0.9),
                    $"日志显示当前是 {runningLoaderName} {runningLoaderVersion}，但崩溃栈里出现了另一个加载器的类；这类 jar 不能在当前实例里工作。",
                    new List<CrashAdvice>
                    {
                        new("打开 mods 目录，把不属于当前加载器的模组移到 mods-disabled（文件名通常带 forge/fabric 后缀）。",
                            new CrashFix(CrashFixKind.OpenMods, "打开模组目录")),
                        new("确认实例加载器后，重新下载对应版本；不要混装 Fabric 与 Forge/NeoForge 模组。",
                            new CrashFix(CrashFixKind.OpenDownload, "打开资源下载")),
                        new("如果是整合包，直接用整合包安装器新建实例，别手工往旧实例里塞。",
                            new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                    },
                    evidence,
                    FileList(ctx, evidence, null));
            }
        }

        // 4) 映射名对不上：NoSuchMethodError / NoClassDefFoundError 落在 net.minecraft.*
        //    或模组自己的类上。把「谁找不到谁」点名出来，用户才知道该删/换哪个模组。
        var mapped = Find(ctx, RxMcMapped, 2);
        var noSuch = Find(ctx, RxNoSuchMethod, 2);
        var classMissing = Find(ctx, RxClassMissing, 2);
        var className = ExtractMissingName(classMissing, RxMissingClass);
        var methodName = ExtractMissingName(noSuch, RxMissingMethod);
        if ((noSuch.Count > 0 || classMissing.Count > 0) && (mapped.Count > 0 || className is not null))
        {
            var evidence = Evidence(noSuch.Concat(classMissing).Concat(mapped), 3);
            var hasJavaIssue = ctx.Sources.Any(s => s.Lines.Any(l => RxUnsupportedClass.IsMatch(l)));
            if (hasJavaIssue) return null;

            var missingText = className ?? methodName;
            return new CrashFinding(
                CrashKind.DuplicateOrWrongLoader,
                "loader-class-mismatch",
                missingText is null
                    ? "游戏版本与模组不匹配（NoSuchMethod / NoClassDefFound）"
                    : $"模组缺少类 / 方法：{ShortName(missingText)}",
                Clamp(0.82),
                className is not null
                    ? $"运行时找不到类 {className}：提供它的模组没装、被禁用，或版本与当前游戏 / 加载器不匹配。"
                    : methodName is not null
                        ? $"运行时找不到方法 {methodName}：模组是按另一个 Minecraft / 加载器版本编译的。"
                        : "模组按另一个 Minecraft / 加载器版本编译，运行到这里找不到对应的方法或类；常见于跨版本升级后没换模组。",
                new List<CrashAdvice>
                {
                    new(className is not null
                            ? $"在 mods 目录里查哪个 jar 提供 {ShortName(className)}（通常就是报错模组本身或它的前置），换成匹配版本。"
                            : "按当前实例版本重新下载模组，别直接沿用旧版本目录里的 jar。",
                        new CrashFix(CrashFixKind.OpenDownload, "打开 Modrinth")),
                    new("如果是刚升级完游戏，先只留原版启动，再逐个加模组定位。",
                        new CrashFix(CrashFixKind.OpenMods, "打开模组目录")),
                    new("日志里的第一条 “Caused by” 通常指明了具体模组名。",
                        new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                },
                evidence,
                FileList(ctx, evidence, null));
        }

        return null;
    }

    // ---------------------------------------------------------------- 规则：模组冲突

    private static CrashFinding? RuleMixinConflict(ScanContext ctx)
    {
        var mixin = Find(ctx, RxMixin, 3);
        var already = Find(ctx, RxMixinAlready, 2);
        var incompatible = Find(ctx, RxIncompatibleSet, 2);
        if (mixin.Count == 0 && incompatible.Count == 0) return null;

        var ids = ExtractModIds(mixin.Concat(already).Concat(incompatible).Select(h => h.Text));
        var jar = FindModJar(ctx.ModJars, ids);
        var evidence = Evidence(mixin.Concat(already).Concat(incompatible), 3);
        var confidence = mixin.Count > 0 ? 0.86 : 0.8;
        if (mixin.Count > 0 && already.Count > 0) confidence += 0.06;
        if (ids.Count > 0) confidence += 0.01;

        var title = already.Count > 0
            ? "模组冲突：同一个 Mixin 被多个模组注入"
            : ids.Count > 0
                ? $"模组冲突：{string.Join("、", ids.Take(2))}"
                : incompatible.Count > 0 ? "模组集合不兼容" : "模组冲突（Mixin 注入失败）";

        var advice = new List<CrashAdvice>();
        if (jar is not null)
            advice.Add(new($"先禁用 {Path.GetFileName(jar)} 验证（移到 mods-disabled，可随时移回）。",
                new CrashFix(CrashFixKind.DisableMod, $"禁用 {Path.GetFileName(jar)}", jar, Mutates: true)));
        else
            advice.Add(new("按日志里的模组名到「实例 → 模组」逐个禁用，用二分法定位冲突的两个模组。",
                new CrashFix(CrashFixKind.OpenMods, "打开模组目录")));
        advice.Add(new("确认所有模组都支持当前游戏版本与加载器版本；跨大版本升级后尤其常见。",
            new CrashFix(CrashFixKind.OpenDownload, "打开资源下载")));
        advice.Add(new("两个功能重复的模组（两个优化/两个渲染）只保留一个。",
            new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")));

        return new CrashFinding(
            CrashKind.ModConflict,
            mixin.Count > 0 ? "mod-mixin-conflict" : "mod-incompatible-set",
            title,
            Clamp(confidence),
            "两个模组改写了同一个游戏类（Mixin 注入点重叠），或模组与当前游戏版本不兼容，加载器在注入阶段直接失败。",
            advice,
            evidence,
            FileList(ctx, evidence, jar is null ? null : "mods/" + Path.GetFileName(jar)));
    }

    private static List<string> ExtractModIds(IEnumerable<string> lines)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            foreach (Match match in RxMixinFromMod.Matches(line)) Add(match.Groups[1].Value);
            foreach (Match match in RxMixinConfig.Matches(line)) Add(match.Groups[1].Value);
            foreach (Match match in RxForgeModId.Matches(line)) Add(match.Groups[1].Value);
            foreach (Match match in RxRequester.Matches(line)) Add(match.Groups[2].Value);
        }
        return ids;

        void Add(string value)
        {
            value = value.Trim();
            if (value.Length is < 2 or > 60) return;
            if (value is "minecraft" or "java" or "fabricloader" or "forge" or "neoforge" or "quilt_loader") return;
            if (seen.Add(value)) ids.Add(value);
        }
    }

    // ---------------------------------------------------------------- 规则：世界损坏

    private static CrashFinding? RuleWorldCorrupt(ScanContext ctx)
    {
var region = Find(ctx, RxRegionBroken, 2);
        var corrupt = Find(ctx, RxWorldCorrupt, 2);
        // level.dat 平时也会出现在正常日志里（自动备份），只有同一行带错误词时才当证据。
        var level = FindAll(ctx, RxLevelDat).Where(h => RxWorldError.IsMatch(h.Text)).Take(1).ToList();
        if (region.Count == 0 && corrupt.Count == 0 && level.Count == 0) return null;

        var evidence = Evidence(region.Concat(corrupt).Concat(level), 3);
        var world = FirstGroup(region.Concat(corrupt), RxWorldName, 1)
                    ?? FirstGroup(corrupt, RxWorldName, 2);
        if (world is not null && world.Length > 40) world = null;

        var confidence = region.Count > 0 ? 0.92 : corrupt.Count > 0 ? 0.85 : 0.8;
        var worldText = world is not null ? $"「{world}」" : "存档";

        var files = new List<string>();
        if (world is not null) files.Add("saves/" + world);
        files.AddRange(FileList(ctx, evidence, null));

        return new CrashFinding(
            CrashKind.WorldCorrupt,
            "world-corrupt",
            $"世界数据损坏：{worldText}读取失败",
            Clamp(confidence),
            "区块文件（region/*.mca）被截断或 level.dat 无法解析，游戏在世界加载或保存时崩溃。常见于保存途中断电、磁盘写满、用外部工具改存档。",
            new List<CrashAdvice>
            {
                new($"先停止进这个世界继续写入：把 saves/{world ?? "世界"} 整个复制一份留证，再用启动器的「世界备份」恢复最近一次备份。",
                    new CrashFix(CrashFixKind.OpenSaves, "打开存档目录")),
                new("没有备份时：把损坏的世界文件夹改名（例如加 _corrupt）保留，新建世界先确认游戏本身正常。",
                    new CrashFix(CrashFixKind.OpenSaves, "打开存档目录")),
                new("恢复后不要立刻进存档再退出：先等游戏完整保存一次，确认日志里不再出现 Region file 报错。",
                    new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
            },
            evidence,
            files.Distinct().Take(6).ToList());
    }

    // ---------------------------------------------------------------- 规则：资源包 / 数据包

    private static CrashFinding? RuleResourcePack(ScanContext ctx)
    {
var fail = Find(ctx, RxPackFail, 3);
        // 正常日志也会打印 pack.mcmeta；只有带异常/错误的行才算损坏证据。
        var meta = FindAll(ctx, RxPackMeta)
            .Where(h => RxErrorLine.IsMatch(h.Text) || h.Text.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                                                   || h.Text.Contains("missing", StringComparison.OrdinalIgnoreCase)
                                                   || h.Text.Contains("Expected", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToList();
        var packPath = Find(ctx, RxPackPath, 2);
        if (meta.Count == 0 && fail.Count == 0) return null;
        if (meta.Count == 0 && packPath.Count == 0) return null;

        var pack = FirstGroup(packPath.Concat(fail), RxPackPath)
                   ?? FirstGroup(fail, RxPackName);
        if (pack is not null) pack = pack.Trim().Trim('"', '\'');

        var evidence = Evidence(meta.Concat(fail).Concat(packPath), 3);
        var confidence = meta.Count > 0 && fail.Count > 0 ? 0.9 : 0.84;
        var packText = pack is not null ? $"「{pack}」" : "";

        var packs = ListDirFiles(ctx.ContentRoot, "resourcepacks", 8);
        var files = new List<string>();
        if (pack is not null) files.Add("resourcepacks/" + pack);
        files.AddRange(packs.Select(p => "resourcepacks/" + p));
        files.AddRange(FileList(ctx, evidence, null));

        return new CrashFinding(
            CrashKind.ResourcePackCorrupt,
            "resource-pack-corrupt",
            $"资源包 / 数据包损坏{packText}",
            Clamp(confidence),
            "资源包压缩包损坏、pack.mcmeta 格式与当前游戏版本不符，或数据包里的文件不是合法 JSON；游戏在加载资源时直接抛异常。",
            new List<CrashAdvice>
            {
                new("先把最近加入的资源包移出 resourcepacks（或改名加 .disabled），确认能进游戏。",
                    new CrashFix(CrashFixKind.OpenResourcePacks, "打开资源包目录")),
                new("重新下载这个资源包；确认 pack_format 与游戏版本匹配（1.20.1 = 15，1.21 = 34）。",
                    new CrashFix(CrashFixKind.OpenDownload, "打开资源下载")),
                new("数据包（world/datapacks）同样处理：先整体移出，再逐个加回。",
                    new CrashFix(CrashFixKind.OpenSaves, "打开存档目录")),
            },
            evidence,
            files.Distinct().Take(6).ToList());
    }

    // ---------------------------------------------------------------- 规则：光影（Iris / OptiFine）

    private static CrashFinding? RuleShaders(ScanContext ctx)
    {
        var fail = Find(ctx, RxShaderFail, 3);
        var paths = Find(ctx, RxShaderPath, 2);
        if (fail.Count == 0) return null;

        var pack = FirstGroup(paths.Concat(fail), RxShaderPath) ?? FirstGroup(fail, RxShaderName);
        if (pack is not null) pack = pack.Trim().Trim('"', '\'');

        var text = string.Join("\n", fail.Select(h => h.Text));
        var loader = text.Contains("optifine", StringComparison.OrdinalIgnoreCase) ? "OptiFine"
            : text.Contains("oculus", StringComparison.OrdinalIgnoreCase) ? "Oculus"
            : text.Contains("iris", StringComparison.OrdinalIgnoreCase) ? "Iris"
            : "光影";

        var evidence = Evidence(fail.Concat(paths), 3);
        var confidence = pack is not null ? 0.9 : 0.84;
        var packText = pack is not null ? $"「{pack}」" : "";

        return new CrashFinding(
            CrashKind.ResourcePackCorrupt,
            "shader-crash",
            $"光影导致崩溃：{loader} 加载{packText}失败",
            Clamp(confidence),
            $"{loader} 在编译 / 加载着色器时抛出异常。常见原因是光影版本与游戏 / Iris 不匹配、显卡驱动过旧，" +
            "或光影包缺少当前版本需要的 program 文件。",
            new List<CrashAdvice>
            {
                new("先把当前光影切换成「无」，确认能进游戏；再逐个光影包加回，定位是哪个包的问题。",
                    new CrashFix(CrashFixKind.OpenResourcePacks, "打开光影目录")),
                new($"更新 {loader} 与光影包到支持当前 Minecraft 版本的版本；OptiFine 与 Iris 不要同时装。",
                    new CrashFix(CrashFixKind.OpenDownload, "打开 Modrinth")),
                new("更新显卡驱动；核显 / 远程桌面环境先关光影（glDrawElements 崩溃多半在驱动侧）。",
                    new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
            },
            evidence,
            FileList(ctx, evidence, pack is null ? null : "shaderpacks/" + pack));
    }

    // ---------------------------------------------------------------- 规则：磁盘 / 权限

    private static CrashFinding? RuleDiskPermission(ScanContext ctx)
    {
        var disk = Find(ctx, RxDisk, 2);
        if (disk.Count > 0)
        {
            return new CrashFinding(
                CrashKind.DiskOrPermission,
                "disk-full",
                "磁盘空间不足",
                Clamp(0.93),
                "写入日志、区域文件或下载资源时磁盘已满，游戏或加载器被迫中止。",
                new List<CrashAdvice>
                {
                    new("清理游戏所在磁盘，至少留 2~3 GB；别忘了启动器缓存与旧日志。",
                        new CrashFix(CrashFixKind.OpenPath, "打开实例目录", ctx.ContentRoot)),
                    new("把实例或下载目录换到空间更大的磁盘（实例菜单 → 迁移）。",
                        new CrashFix(CrashFixKind.OpenInstanceSettings, "查看实例设置")),
                    new("如果资源管理器显示还有空间，检查配额 / OneDrive 按需下载占位文件。",
                        new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                },
                Evidence(disk),
                FileList(ctx, disk, null));
        }

        var denied = Find(ctx, RxAccess, 2);
        if (denied.Count == 0) return null;
        var readOnly = Find(ctx, RxReadOnly, 1);
        var evidence = Evidence(readOnly.Concat(denied), 3);
        var fix = new List<CrashAdvice>
        {
            new("点右侧按钮会让启动器接管实例目录所有权并重新授权（真实执行，可重复点）。",
                new CrashFix(CrashFixKind.FixPermission, "修复目录权限", ctx.ContentRoot, Mutates: true)),
            new("把游戏目录与 java.exe 加入安全软件白名单；Windows 安全中心的「受控文件夹访问」也要放行。",
                new CrashFix(CrashFixKind.OpenPath, "打开实例目录", ctx.ContentRoot)),
            new("不要从沙箱 / 只读挂载的目录启动，子进程会继承同样的写入限制。",
                new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
        };

        return new CrashFinding(
            CrashKind.DiskOrPermission,
            readOnly.Count > 0 ? "permission-readonly" : "permission-denied",
            readOnly.Count > 0 ? "游戏目录是只读的（无法写入）" : "游戏进程无法写入文件（权限被拒）",
            Clamp(readOnly.Count > 0 ? 0.9 : 0.94),
            "Java 创建或改写 config / .fabric / 存档等文件时被系统拒绝，加载器无法继续。",
            fix,
            evidence,
            FileList(ctx, evidence, null));
    }

    // ---------------------------------------------------------------- 规则：显卡 / OpenGL

    private static CrashFinding? RuleGraphics(ScanContext ctx)
    {
        var glfw = Find(ctx, RxGlfw, 3);
        var violation = Find(ctx, RxAccessViolation, 2);
        var native = Find(ctx, RxNativeGraphics, 3);
        if (glfw.Count == 0 && violation.Count == 0) return null;

        var nativeInStack = native.Count > 0;
        var confidence = glfw.Count > 0 ? 0.93 : nativeInStack ? 0.92 : 0.78;
        var evidence = Evidence(glfw.Concat(violation).Concat(native), 3);

        var advice = new List<CrashAdvice>
        {
            new("到显卡厂商官网更新驱动（NVIDIA / AMD / Intel），不要用系统自带的通用驱动。",
                new CrashFix(CrashFixKind.OpenDeviceManager, "打开设备管理器")),
            new("笔记本双显卡：在显卡控制面板把 java.exe 设为高性能显卡；远程桌面 / 虚拟机里通常没有可用的 OpenGL。",
                new CrashFix(CrashFixKind.OpenInstanceSettings, "查看实例设置")),
            new("最近换过光影 / 渲染模组就先禁用它们；更新驱动后仍崩，把 hs_err_pid*.log 发到模组或驱动论坛。",
                new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
        };

        return new CrashFinding(
            CrashKind.GraphicsDriver,
            glfw.Count > 0 ? "graphics-glfw" : "graphics-access-violation",
            glfw.Count > 0 ? "图形驱动 / OpenGL 初始化失败" : "显卡驱动崩溃（EXCEPTION_ACCESS_VIOLATION）",
            Clamp(confidence),
            glfw.Count > 0
                ? "游戏在创建窗口或初始化 OpenGL 上下文时失败，通常是驱动过旧、双显卡选错，或远程桌面不支持硬件加速。"
                : "JVM 在调用 OpenGL / LWJGL 原生库时访问了非法内存，堆栈落在显卡驱动模块（nvoglv64 / atio6axx / lwjgl）。",
            advice,
            evidence,
            FileList(ctx, evidence, null));
    }

    // ---------------------------------------------------------------- 排序 / 兜底

    private static List<CrashFinding> Finalize(List<CrashFinding> findings, ScanContext ctx)
    {
        var deduped = findings
            .GroupBy(f => f.RuleId)
            .Select(g => g.OrderByDescending(f => f.Confidence).First())
            .ToList();

        var hasJava = deduped.Any(f => f.Kind == CrashKind.JavaVersionMismatch && f.Confidence >= 0.8);
        if (hasJava)
            deduped.RemoveAll(f => f.RuleId == "loader-class-mismatch");

        var hasMissing = deduped.Any(f => f.Kind == CrashKind.MissingDependency && f.Confidence >= 0.8);
        if (hasMissing)
            deduped.RemoveAll(f => f.RuleId == "mod-incompatible-set");

        // 有更强的具体结论时，不再把「疑似内存不足」「未知」这类泛化判断摆出来。
        var strong = deduped.Any(f => f.Confidence >= 0.8 && f.RuleId != "oom-small-heap");
        if (strong) deduped.RemoveAll(f => f.RuleId == "oom-small-heap");

        return deduped;
    }

    private static List<CrashFinding> Rank(List<CrashFinding> findings)
        => findings
            .OrderByDescending(f => f.Confidence)
            .ThenByDescending(f => f.Severity)
            .ThenBy(f => f.Kind)
            .ToList();

    private static CrashFinding BuildUnknown(ScanContext ctx)
    {
        var hits = Find(ctx, RxErrorLine, 3);
        if (hits.Count == 0)
        {
            foreach (var source in ctx.Sources)
            {
                for (var i = Math.Max(0, source.Lines.Count - 3); i < source.Lines.Count && hits.Count < 3; i++)
                {
                    if (string.IsNullOrWhiteSpace(source.Lines[i])) continue;
                    hits.Add(new LineHit(source, i + 1 + source.Offset, Excerpt(source.Lines[i])));
                }
            }
        }

        return new CrashFinding(
            CrashKind.Unknown,
            "unknown",
            $"未识别的异常退出（退出码 {ctx.ExitCode}）",
            Clamp(0.35),
            ctx.Basis.Contains("latest.log", StringComparison.OrdinalIgnoreCase)
                ? "latest.log 末尾没有匹配到已知崩溃特征；需要结合原始输出找第一条 Exception。"
                : "日志里没有匹配到已知的崩溃特征，需要结合原始输出判断。",
            new List<CrashAdvice>
            {
                new("展开原始日志，找第一条 Exception / Caused by；末尾的 “Caused by” 往往是根因。",
                    new CrashFix(CrashFixKind.OpenLogs, "打开日志目录")),
                new("到「实例 → 日志」打开完整 latest.log，或把日志上传后搜索报错原文。",
                    new CrashFix(CrashFixKind.CopyReport, "复制完整报告")),
                new("如果是刚加/换了模组，先禁用最近改动的那个再试。",
                    new CrashFix(CrashFixKind.OpenMods, "打开模组目录")),
            },
            Evidence(hits),
            FileList(ctx, hits, null));
    }

    // ---------------------------------------------------------------- 文件 / 模组清单

    private static List<string> FileList(ScanContext ctx, IEnumerable<LineHit> hits, string? extra)
    {
        var files = new List<string>();
        if (!string.IsNullOrWhiteSpace(extra)) files.Add(extra);
        foreach (var hit in hits)
        {
            if (string.IsNullOrEmpty(hit.Src.Path)) continue;
            var label = hit.Src.Label;
            if (!files.Contains(label, StringComparer.OrdinalIgnoreCase)) files.Add(label);
        }
        return files;
    }

    private static List<string> FileList(ScanContext ctx, IEnumerable<CrashEvidence> evidence, string? extra)
    {
        var files = new List<string>();
        if (!string.IsNullOrWhiteSpace(extra)) files.Add(extra);
        foreach (var item in evidence)
        {
            if (string.IsNullOrEmpty(item.Path)) continue;
            var label = item.Source;
            if (!files.Contains(label, StringComparer.OrdinalIgnoreCase)) files.Add(label);
        }
        return files;
    }

    private static List<string> ListDirFiles(string? root, string sub, int take)
    {
        if (string.IsNullOrEmpty(root)) return new List<string>();
        try
        {
            var dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir)) return new List<string>();
            return Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .OrderByDescending(n => n)
                .Take(take)
                .Select(n => n!)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    // ---------------------------------------------------------------- 模组文件操作

    /// <summary>列出实例 mods 目录里的 .jar（真实文件，供动作与重复检测使用）。</summary>
    public static IReadOnlyList<string> ListModJars(IEnumerable<string?> roots)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            try
            {
                var dir = Path.Combine(root!, "mods");
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly)
                             .OrderBy(f => f.Length))
                {
                    var name = Path.GetFileName(file).ToLowerInvariant();
                    if (seen.Add(name)) result.Add(file);
                }
            }
            catch { }
        }
        return result;
    }

    private static string Normalize(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>按模组 id / 名称片段在 mods 目录里找最可能对应的 jar。</summary>
    private static string? FindModJar(IReadOnlyList<string> mods, IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
        {
            var needle = Normalize(token).ToLowerInvariant();
            if (needle.Length < 2) continue;
            var hit = mods
                .Where(p => Normalize(Path.GetFileNameWithoutExtension(p)).ToLowerInvariant().Contains(needle))
                .OrderBy(p => p.Length)
                .FirstOrDefault();
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>从文件名里去掉版本号，用来发现同一模组的多个版本。</summary>
    private static string ModBaseKey(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var match = Regex.Match(stem, @"^(.*?)[-_]?v?(\d+(?:[._-]\d+)+)", RegexOptions.IgnoreCase);
        var baseName = match.Success && match.Groups[1].Value.Length >= 3 ? match.Groups[1].Value : stem;
        return new string(baseName.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    private static string? FindDuplicateJars(IReadOnlyList<string> mods, out List<List<string>> groups)
    {
        groups = mods
            .GroupBy(ModBaseKey)
            .Where(g => g.Key.Length >= 3 && g.Count() > 1)
            .Select(g => g.OrderBy(SafeWriteTime).ToList())
            .ToList();
        return groups.SelectMany(g => g.Take(1)).OrderBy(SafeWriteTime).FirstOrDefault();
    }

    /// <summary>
    /// 真实禁用模组：把 jar 从 mods 移到 mods-disabled，并在文件名后加 .disabled。
    /// 这是可逆动作，失败时 <paramref name="error"/> 是可读原因。
    /// </summary>
    public static bool TryDisableMod(string? contentRoot, string modPathOrName, out string disabledPath, out string error)
    {
        disabledPath = "";
        error = "";
        if (string.IsNullOrWhiteSpace(contentRoot))
        {
            error = "实例目录为空";
            return false;
        }

        var modsDir = Path.Combine(contentRoot, "mods");
        string source;
        try
        {
            source = File.Exists(modPathOrName) ? modPathOrName : Path.Combine(modsDir, modPathOrName);
            source = Path.GetFullPath(source);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (!File.Exists(source))
        {
            error = "找不到模组文件：" + source;
            return false;
        }
        if (!Paths.IsSubPath(modsDir, source))
        {
            error = "只能禁用实例 mods 目录里的文件";
            return false;
        }

        try
        {
            var disabledDir = Path.Combine(contentRoot, "mods-disabled");
            Directory.CreateDirectory(disabledDir);
            var target = Path.Combine(disabledDir, Path.GetFileName(source) + ".disabled");
            if (File.Exists(target))
                target = Path.Combine(disabledDir,
                    Path.GetFileNameWithoutExtension(source) + "-" + DateTime.Now.ToString("HHmmss") + ".jar.disabled");
            File.Move(source, target);
            disabledPath = target;
            Log.Info("Crash", $"已禁用模组 {Path.GetFileName(source)} → {target}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Warn("Crash", "禁用模组失败：" + ex.Message);
            return false;
        }
    }

    // ---------------------------------------------------------------- 触发器

    /// <summary>
    /// 正常退出（code=0）时也判断一次：如果退出瞬间新写出了 crash-report / hs_err，仍算崩溃。
    /// 只认「启动之后」生成的文件，避免把上一次的旧报告拿来误报。
    /// </summary>
    public static bool HasFreshCrashArtifacts(string? contentRoot, DateTime since)
    {
        if (string.IsNullOrWhiteSpace(contentRoot)) return false;
        var from = since.AddSeconds(-3);
        var candidates = new List<string>();
        try
        {
            var reports = Path.Combine(contentRoot, "crash-reports");
            if (Directory.Exists(reports))
                candidates.AddRange(Directory.EnumerateFiles(reports, "crash-*.txt"));
        }
        catch { }
        foreach (var dir in new[] { contentRoot, Path.Combine(contentRoot!, "logs") })
        {
            try
            {
                if (Directory.Exists(dir)) candidates.AddRange(Directory.EnumerateFiles(dir, "hs_err_pid*.log"));
            }
            catch { }
        }
        foreach (var file in candidates)
        {
            try
            {
                if (File.GetLastWriteTime(file) >= from) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>实时输出里出现 JVM 级崩溃特征（正常退出的兜底判断）。</summary>
    public static bool LooksCrashed(IReadOnlyList<string>? lines)
    {
        if (lines is null) return false;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (RxOom.IsMatch(line) || RxAccessViolation.IsMatch(line)
                || line.Contains("A fatal error has been detected by the Java Runtime Environment", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- 版本比较

    private static bool SameVersion(string a, string b) => CompareVersion(a, b) == 0;

    private static int CompareVersion(string a, string b)
    {
        static int[] Parts(string s) => s.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out var v) ? v : 0)
            .ToArray();
        var pa = Parts(a);
        var pb = Parts(b);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    // ---------------------------------------------------------------- 真实样本

    /// <summary>
    /// 生成 8 份崩溃样本 + 1 份正常日志。每次覆盖写入，保证自测可复现；
    /// 样本只放在临时目录（--crash-selftest）或启动器缓存（截图），不会进仓库。
    /// </summary>
    public static void EnsureSamples(string root)
    {
        void W(string relative, string text) => Write(root, relative, text);

        W("oom/logs/latest.log", """
[20:10:55] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[20:10:55] [main/INFO]: Loading 58 mods:
    - minecraft 1.20.1
    - fabric-api 0.92.2
    - sodium 0.5.8
    - iris 1.7.0
    - create 0.5.1
[20:10:58] [main/INFO]: Backend library: LWJGL version 3.3.2+13
[20:11:01] [Render thread/INFO]: Max heap: 1024 MB
[20:11:02] [Render thread/ERROR]: java.lang.OutOfMemoryError: Java heap space
""");
        W("oom/crash-reports/crash-2026-11-20_20.11.02-client.txt", """
---- Minecraft Crash Report ----
// I blame Dinnerbone.

Time: 2026-11-20 20:11:02
Description: Rendering overlay

java.lang.OutOfMemoryError: Java heap space
    at java.base/java.util.Arrays.copyOf(Arrays.java:3537)
    at net.minecraft.class_310.method_1523(class_310.java:1201)
    at net.minecraft.class_437.method_25394(class_437.java:112)
    at net.minecraft.class_757.method_3188(class_757.java:1101)

Memory: 189165424 bytes (180 MB) / 1073741824 bytes (1024 MB) up to 1073741824 bytes (1024 MB)

-- System Details --
    Minecraft Version: 1.20.1
    Java Version: 17.0.9, Microsoft
    Java VM Version: OpenJDK 64-Bit Server VM (mixed mode), Microsoft
    Fabric Loader: 0.15.11
""");

        W("java-version/crash-reports/crash-2026-11-18_09.12.44-client.txt", """
---- Minecraft Crash Report ----
// Daisy, daisy...

Time: 2026-11-18 09:12:44
Description: Initializing game

java.lang.UnsupportedClassVersionError: net/minecraft/client/main/Main has been compiled by a more recent version of the Java Runtime (class file version 65.0), this version of the Java Runtime only recognizes class file versions up to 61.0
    at java.base/java.lang.ClassLoader.defineClass1(Native Method)
    at java.base/java.lang.ClassLoader.defineClass(ClassLoader.java:1017)
    at java.base/java.security.SecureClassLoader.defineClass(SecureClassLoader.java:174)
    at java.base/jdk.internal.loader.BuiltinClassLoader.defineClass(BuiltinClassLoader.java:800)

-- System Details --
    Minecraft Version: 1.21.1
    Java Version: 17.0.9, Microsoft
""");

        W("missing-dep/logs/latest.log", """
[19:43:58] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[19:43:59] [main/INFO]: Loading 42 mods:
    - minecraft 1.20.1
    - sodium-extra 0.5.4
[19:44:01] [main/ERROR]: Mod resolution encountered an incompatible mod set!
[19:44:01] [main/ERROR]: A potential solution has been determined:
[19:44:01] [main/ERROR]:      - Install cloth-config, version 11.1.106 or later.
[19:44:01] [main/ERROR]:      - Mod 'Sodium Extra' (sodium-extra) 0.5.4 requires any version of cloth-config2, which is missing!
""");
        W("missing-dep/crash-reports/crash-2026-11-21_10.22.31-client.txt", """
---- Minecraft Crash Report ----
// Why is it breaking :(

Time: 2026-11-21 10:22:31
Description: Mod resolution failure

net.fabricmc.loader.impl.FormattedException: Mod resolution encountered an incompatible mod set!
net.fabricmc.loader.impl.discovery.ModResolutionException: Mod resolution failed
A potential solution has been determined:
     - Install cloth-config, version 11.1.106 or later.
     - Mod 'Sodium Extra' (sodium-extra) 0.5.4 requires any version of cloth-config2, which is missing!
    at net.fabricmc.loader.impl.FormattedException.ofLocalized(FormattedException.java:63)
    at net.fabricmc.loader.impl.FabricLoaderImpl.load(FabricLoaderImpl.java:194)

-- System Details --
    Minecraft Version: 1.20.1
""");
        W("missing-dep/mods/sodium-extra-0.5.4.jar", "sample mod jar placeholder");

        W("access-violation/hs_err_pid4242.log", """
#
# A fatal error has been detected by the Java Runtime Environment:
#
#  EXCEPTION_ACCESS_VIOLATION (0xc0000005) at pc=0x00007ffb3a2f9d31, pid=4242, tid=9184
#
# JRE version: OpenJDK Runtime Environment (21.0.1+12) (build 21.0.1+12-LTS)
# Java VM: OpenJDK 64-Bit Server VM (21.0.1+12-LTS, mixed mode, sharing, tiered, compressed oops, g1 gc, windows-amd64)
# Problematic frame:
# C  [nvoglv64.dll+0x9d2f31]
#
# Core dump will be written. Default location: C:\Users\Player\.minecraft\hs_err_pid4242.mdmp
#
---------------  T H R E A D  ---------------

Current thread (0x0000021c8f2a8000):  JavaThread "Render thread" [_thread_in_native, id=9184, stack(0x000000a4c0000000,0x000000a4c0100000)]

Stack: [0x000000a4c0000000,0x000000a4c0100000],  sp=0x000000a4c00ff5a0,  free space=1020k
Native frames: (J=compiled Java code, j=interpreted, Vv=VM code, C=native code)
C  [nvoglv64.dll+0x9d2f31]
C  [lwjgl_opengl.dll+0x1f42]
j  org.lwjgl.opengl.GL11C.glDrawElements(IJIJ)V+0
j  net.minecraft.class_286.method_1342(class_286.java:221)+12
""");

        W("duplicate/logs/latest.log", """
[18:20:01] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[18:20:03] [main/ERROR]: net.fabricmc.loader.impl.discovery.DuplicateModsFoundException: Duplicate mods found
[18:20:03] [main/ERROR]: 	- mod 'Sodium' (sodium) 0.5.8 from sodium-fabric-0.5.8.jar
[18:20:03] [main/ERROR]: 	- mod 'Sodium' (sodium) 0.6.0 from sodium-fabric-0.6.0.jar
[18:20:03] [main/ERROR]: Install only one version of each mod.
""");
        W("duplicate/mods/sodium-fabric-0.5.8.jar", "sample mod jar placeholder");
        W("duplicate/mods/sodium-fabric-0.6.0.jar", "sample mod jar placeholder");
        W("duplicate/mods/fabric-api-0.92.2.jar", "sample mod jar placeholder");

        W("resource-pack/logs/latest.log", """
[12:00:58] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[12:01:01] [Render thread/INFO]: Reloading ResourceManager: vanilla, file/neon-pack.zip
[12:01:02] [Render thread/ERROR]: Failed to load resource pack file/neon-pack.zip
java.util.zip.ZipException: zip END header not found
    at java.base/java.util.zip.ZipFile$Source.findEND(ZipFile.java:1637)
    at java.base/java.util.zip.ZipFile$Source.initCEN(ZipFile.java:1645)
Caused by: com.google.gson.JsonSyntaxException: Expected pack.mcmeta to contain a "pack" object
    at net.minecraft.class_3300.method_14486(class_3300.java:88)
[12:01:02] [Render thread/ERROR]: Couldn't load resource pack neon-pack
""");
        W("resource-pack/resourcepacks/neon-pack.zip", "PK\u0003\u0004 broken sample pack placeholder");
        W("resource-pack/resourcepacks/vanilla-tweaks.zip", "sample pack placeholder");

        W("world-corrupt/crash-reports/crash-2026-11-23_22.05.10-client.txt", """
---- Minecraft Crash Report ----
// Oh dear. It seems we've crashed.

Time: 2026-11-23 22:05:10
Description: Exception in server tick loop

java.io.IOException: Region file C:\Users\Player\.minecraft\saves\New World\region\r.0.0.mca is truncated
    at net.minecraft.class_2864.method_12431(class_2864.java:221)
    at net.minecraft.class_2864.method_12430(class_2864.java:160)
net.minecraft.ReportedException: Ticking block entity
Caused by: java.io.IOException: Chunk file at [3, 7] is missing
    at net.minecraft.class_2818.method_12203(class_2818.java:412)

-- System Details --
    Minecraft Version: 1.20.1
    Level name: New World
""");
        W("world-corrupt/saves/New World/level.dat", "sample level.dat placeholder");
        W("world-corrupt/saves/New World/region/r.0.0.mca", "sample region placeholder");

        W("permission/crash-reports/crash-2026-11-20_18.31.09-client.txt", """
---- Minecraft Crash Report ----
// Hi. I'm Minecraft, and I'm a crashaholic.

Time: 2026-11-20 18:31:09
Description: Exception in server tick loop

java.nio.file.AccessDeniedException: C:\Users\Player\.minecraft\.fabric\remappedJars
    at java.base/sun.nio.fs.WindowsException.translateToIOException(WindowsException.java:89)
    at java.base/sun.nio.fs.WindowsException.rethrowAsIOException(WindowsException.java:103)
    at java.base/sun.nio.fs.WindowsFileCopy.copy(WindowsFileCopy.java:224)
Caused by: java.io.FileNotFoundException: C:\Users\Player\.minecraft\config\threadtweak.json (拒绝访问)
    at java.base/java.io.FileOutputStream.open0(Native Method)

-- System Details --
    Minecraft Version: 1.20.1
""");

        W("heap-config/logs/latest.log", """
[20:00:01] [main/INFO]: Command line: java -Xms8192M -Xmx16384M -jar game.jar
[20:00:01] [main/ERROR]: Could not reserve enough space for 16777216KB object heap
[20:00:01] [main/ERROR]: Error occurred during initialization of VM
[20:00:01] [main/ERROR]: Invalid maximum heap size: -Xmx16384M
""");

        W("shader/logs/latest.log", """
[12:00:58] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[12:01:01] [Render thread/INFO]: Iris 1.7.0 正在加载光影 ComplementaryShaders
[12:01:02] [Render thread/ERROR]: Failed to compile shader program: gbuffers_terrain
[12:01:02] [Render thread/ERROR]: java.lang.RuntimeException: Shader compilation failed
    at net.irisshaders.iris.gl.shader.ProgramCreator.createProgram(ProgramCreator.java:88)
Caused by: org.lwjgl.opengl.GLException: GLSL link error: fragment shader not compiled
[12:01:02] [Render thread/ERROR]: Failed to load shaderpack ComplementaryShaders
""");
        W("shader/shaderpacks/ComplementaryShaders.zip", "sample shaderpack placeholder");

        W("java-requires/crash-reports/crash-2026-11-24_08.00.03-client.txt", """
---- Minecraft Crash Report ----
// Hi. I'm Minecraft, and I'm a crashaholic.

Time: 2026-11-24 08:00:03
Description: Initializing game

java.lang.RuntimeException: Minecraft 1.21.4 requires Java 21, but Java 17.0.9 was found
    at net.minecraft.client.main.Main.main(Main.java:121)

-- System Details --
    Minecraft Version: 1.21.4
    Java Version: 17.0.9, Microsoft
""");

        W("normal/logs/latest.log", """
[09:00:00] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.15.11
[09:00:00] [main/INFO]: Loading 3 mods:
    - minecraft 1.20.1
    - fabric-api 0.92.2
    - sodium 0.5.8
[09:00:01] [main/INFO]: Backend library: LWJGL version 3.3.2+13
[09:00:02] [Render thread/INFO]: OpenGL debug message: Using driver NVIDIA 551.86
[09:00:03] [main/INFO]: Setting user: Player
[09:00:05] [Render thread/INFO]: Narrator library for x64 successfully loaded
[09:00:08] [main/INFO]: Preparing spawn area: 100%
[09:00:09] [Render thread/INFO]: Loaded 1024 advancements
[09:00:10] [main/INFO]: Started serving on 25565
[09:32:41] [Render thread/INFO]: Stopping!
[09:32:41] [main/INFO]: Saving worlds
[09:32:42] [main/INFO]: All dimensions saved successfully
""");
    }

    private static void Write(string root, string relative, string text)
    {
        try
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        catch { }
    }

    // ---------------------------------------------------------------- 样本自测

    /// <summary>
    /// 跑 8 份崩溃样本 + 1 份正常日志，返回可打印的行。
    /// 每行固定格式，最后一行 SUMMARY；自测同时验证置信度、证据行号与关键行。
    /// </summary>
    public static (int Pass, int Fail, IReadOnlyList<string> Lines) SelfTest(string samplesRoot)
    {
        EnsureSamples(samplesRoot);
        var lines = new List<string>();
        var pass = 0;
        var fail = 0;

        var cases = new (string Dir, CrashKind? Expect, int ExitCode, string Keyword)[]
        {
            ("oom", CrashKind.OutOfMemory, 1, "OutOfMemoryError"),
            ("missing-dep", CrashKind.MissingDependency, 1, "cloth-config"),
            ("java-version", CrashKind.JavaVersionMismatch, 1, "class file version 65"),
            ("java-requires", CrashKind.JavaVersionMismatch, 1, "requires Java 21"),
            ("heap-config", CrashKind.OutOfMemory, 1, "Could not reserve enough space"),
            ("shader", CrashKind.ResourcePackCorrupt, 1, "Shader compilation failed"),
            ("access-violation", CrashKind.GraphicsDriver, 134, "EXCEPTION_ACCESS_VIOLATION"),
            ("duplicate", CrashKind.DuplicateOrWrongLoader, 1, "DuplicateModsFoundException"),
            ("resource-pack", CrashKind.ResourcePackCorrupt, 1, "pack.mcmeta"),
            ("world-corrupt", CrashKind.WorldCorrupt, 1, "Region file"),
            ("permission", CrashKind.DiskOrPermission, 1, "AccessDeniedException"),
            ("normal", null, 0, "无崩溃"),
        };

        foreach (var (dir, expect, exitCode, keyword) in cases)
        {
            var root = Path.Combine(samplesRoot, dir);
            var analysis = Analyze(root, exitCode, Array.Empty<string>());
            var top = analysis.Primary;

            if (expect is null)
            {
                var clean = !analysis.IsCrash && analysis.Findings.Count == 0;
                lines.Add($"{(clean ? "[PASS]" : "[FAIL]")} {dir,-16} 期望=无崩溃       实际={(clean ? "无崩溃" : top?.KindText ?? "")} 依据={analysis.Basis}");
                if (clean) pass++; else fail++;
                continue;
            }

            var kindOk = top is not null && top.Kind == expect.Value;
            var confOk = top is not null && top.Confidence >= 0.6;
            var keyOk = top is not null && top.Evidence.Any(e => e.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            var lineOk = top is not null && top.Evidence.Count is >= 1 and <= 3
                         && top.Evidence.Any(e => e.Line > 0 && !string.IsNullOrEmpty(e.Path));
            var ok = kindOk && confOk && keyOk && lineOk;

            var actual = top is null ? "无结论" : $"{top.KindText} {top.Percent}%";
            var first = top?.Evidence.FirstOrDefault();
            var evidenceText = first is null ? "无证据" : $"{first.Display}「{first.Text}」";
            var flags = $"{(kindOk ? "" : "类别✗")}{(confOk ? "" : " 置信度✗")}{(keyOk ? "" : " 关键行✗")}{(lineOk ? "" : " 行号✗")}".Trim();
            lines.Add($"{(ok ? "[PASS]" : "[FAIL]")} {dir,-16} 期望={KindText(expect.Value),-12} 实际={actual,-22} {(ok ? flags : flags)} 证据={evidenceText}");
            if (ok) pass++; else fail++;
        }

        // 规则细节：65 → Java 21，且动作是「打开实例设置并预选 21」
        var java = Analyze(Path.Combine(samplesRoot, "java-version"), 1, Array.Empty<string>()).Primary;
        var javaFix = java?.Advice.Select(a => a.Fix).FirstOrDefault(f => f is { Kind: CrashFixKind.OpenInstanceSettings });
        if (java is { Kind: CrashKind.JavaVersionMismatch } && java.Confidence >= 0.9
            && javaFix is { Value: "21" })
        {
            pass++;
            lines.Add("[PASS] java-map          class file version 65 → 需要 Java 21，动作=打开实例设置（值 21）");
        }
        else
        {
            fail++;
            lines.Add($"[FAIL] java-map          期望 65→21，实际 {java?.KindText}/{javaFix?.Value ?? "无动作"}");
        }

        // 一键动作：真实移动 mods → mods-disabled（在临时副本上做，不弄坏样本）
        var actionRoot = Path.Combine(samplesRoot, "_actiontest");
        try
        {
            if (Directory.Exists(actionRoot)) Directory.Delete(actionRoot, true);
            var modsDir = Path.Combine(actionRoot, "mods");
            Directory.CreateDirectory(modsDir);
            var jar = Path.Combine(modsDir, "conflicting-mod.jar");
            File.WriteAllText(jar, "jar");
            var moved = TryDisableMod(actionRoot, jar, out var disabled, out var error);
            var ok = moved && File.Exists(disabled) && !File.Exists(jar)
                     && disabled.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
                     && Directory.Exists(Path.Combine(actionRoot, "mods-disabled"));
            lines.Add($"{(ok ? "[PASS]" : "[FAIL]")} action-disable   真实移动 mods → mods-disabled：{(ok ? Path.GetFileName(disabled) : error)}");
            if (ok) pass++; else fail++;
        }
        catch (Exception ex)
        {
            fail++;
            lines.Add("[FAIL] action-disable   " + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(actionRoot)) Directory.Delete(actionRoot, true); } catch { }
        }

        lines.Add($"SUMMARY 通过 {pass} / 失败 {fail}（样本目录 {samplesRoot}）");
        return (pass, fail, lines);
    }

    /// <summary>命令行入口：把样本放在 out 同级的 crash-samples 临时目录，报告写到 out。</summary>
    public static (int Pass, int Fail, string ReportPath) RunSelfTestReport(string outPath)
    {
        var full = Path.GetFullPath(outPath);
        var dir = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
        Directory.CreateDirectory(dir);
        var samples = Path.Combine(dir, "crash-samples");
        var (pass, fail, lines) = SelfTest(samples);
        File.WriteAllLines(full, lines, new UTF8Encoding(false));
        return (pass, fail, full);
    }
}


