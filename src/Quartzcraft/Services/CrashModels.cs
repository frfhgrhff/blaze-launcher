using System;
using System.Collections.Generic;
using System.Linq;

namespace Quartzcraft.Services;

/// <summary>
/// 崩溃类别。枚举顺序 = 同置信度时的「严重度」顺序（越靠前越先展示）。
/// 只有这十类，新增规则必须落到其中一类，避免界面出现一堆叫不出名字的标签。
/// </summary>
public enum CrashKind
{
    OutOfMemory,
    JavaVersionMismatch,
    MissingDependency,
    DuplicateOrWrongLoader,
    ModConflict,
    WorldCorrupt,
    DiskOrPermission,
    GraphicsDriver,
    ResourcePackCorrupt,
    Unknown,
}

/// <summary>修复建议右侧按钮的真实动作类型。界面按类型分派，不靠文案猜。</summary>
public enum CrashFixKind
{
    None,
    RaiseMemory,
    DisableMod,
    OpenMods,
    OpenResourcePacks,
    OpenSaves,
    OpenLogs,
    OpenPath,
    OpenInstanceSettings,
    OpenDownload,
    OpenDeviceManager,
    CopyReport,
    FixPermission,
}

/// <summary>
/// 一条可执行动作。<see cref="Value"/> 的含义随类型变化：
/// 内存 MB / 模组文件路径 / 目录路径 / 需要的 Java 大版本。
/// <see cref="Mutates"/> = 会改磁盘（只有这类才显示成「一键修复」）。
/// </summary>
public sealed record CrashFix(CrashFixKind Kind, string Label, string? Value = null, bool Mutates = false)
{
    public static readonly CrashFix None = new(CrashFixKind.None, "");
}

/// <summary>一条建议配一个可选动作：文字负责解释，按钮负责真的做事。</summary>
public sealed record CrashAdvice(string Text, CrashFix? Fix = null);

/// <summary>
/// 证据：来自哪个文件、第几行、原文摘录。行号 0 表示文件清单类证据（没有具体行）。
/// <see cref="Path"/> 是绝对路径，用于「点一下跳到那一行」。
/// </summary>
public sealed record CrashEvidence(string Source, int Line, string Text, string? Path = null)
{
    public string Display => Line > 0 ? $"{Source}:{Line}" : Source;
    public bool CanOpen => !string.IsNullOrEmpty(Path);
}

/// <summary>一条结构化结论。</summary>
public sealed record CrashFinding(
    CrashKind Kind,
    string RuleId,
    string Title,
    double Confidence,
    string Cause,
    IReadOnlyList<CrashAdvice> Advice,
    IReadOnlyList<CrashEvidence> Evidence,
    IReadOnlyList<string> Files)
{
    public int Percent => (int)Math.Round(Math.Clamp(Confidence, 0, 1) * 100);
    public string KindText => CrashAnalyzer.KindText(Kind);

    /// <summary>严重度：同置信度时世界损坏 > 权限 > 内存/Java > 依赖 > 冲突 > 图形 > 资源包。</summary>
    public int Severity => Kind switch
    {
        CrashKind.WorldCorrupt => 10,
        CrashKind.DiskOrPermission => 9,
        CrashKind.OutOfMemory => 8,
        CrashKind.JavaVersionMismatch => 8,
        CrashKind.MissingDependency => 7,
        CrashKind.DuplicateOrWrongLoader => 7,
        CrashKind.ModConflict => 6,
        CrashKind.GraphicsDriver => 5,
        CrashKind.ResourcePackCorrupt => 4,
        _ => 1,
    };
}

/// <summary>
/// 一次分析的全部结果。界面只展示 <see cref="Top"/>（最多 3 条），其余作为「也可能」。
/// <see cref="Basis"/> 明确告诉用户结论是从哪儿推出来的（crash-report 还是 latest.log 末尾）。
/// </summary>
public sealed record CrashAnalysis(
    IReadOnlyList<CrashFinding> Findings,
    string? CrashReport,
    string? LatestLog,
    string TailSource,
    IReadOnlyList<string> LogTail,
    string Basis,
    string? InstanceName,
    string? VersionId,
    int ExitCode,
    DateTime? CrashTime,
    double? SecondsSinceLaunch)
{
    public IReadOnlyList<CrashFinding> Top => Findings.Take(3).ToList();
    public IReadOnlyList<CrashFinding> Others => Findings.Skip(3).ToList();
    public CrashFinding? Primary => Findings.Count > 0 ? Findings[0] : null;

    /// <summary>
    /// 实际读到的崩溃 / 日志文件（crash-reports、latest.log、debug.log、hs_err_pid*.log）。
    /// 启动器自身日志不算在内——它只能证明「启动器做了什么」，不能当成游戏崩溃日志。
    /// 界面据此明确区分「有日志但没识别出」与「根本没找到崩溃日志」。
    /// </summary>
    public IReadOnlyList<string> FoundFiles { get; init; } = Array.Empty<string>();

    /// <summary>实例真正的游戏目录（readonly 用于打开 crash-reports / logs）。</summary>
    public string? ContentRoot { get; init; }

    /// <summary>没有任何游戏侧日志：界面必须显示「未找到崩溃日志」，不许编造原因。</summary>
    public bool HasGameLogs => FoundFiles.Count > 0;

    /// <summary>没有任何结论 = 正常退出（自测用它断言「无崩溃」）。</summary>
    public bool IsCrash => Findings.Count > 0;
}
