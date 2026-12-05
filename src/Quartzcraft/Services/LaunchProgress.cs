using System;
using System.Collections.Generic;
using System.Diagnostics;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 启动流程的真实阶段。顺序就是执行顺序，每个阶段都有自己的「可观测数据」：
/// 文件数、继承层级、库条目数、进程 PID、窗口句柄。界面只按这里给出的阶段名和百分比渲染。
/// </summary>
public enum LaunchStage
{
    /// <summary>目录写入探测 + 账号准备（离线名 / 微软登录校验）。</summary>
    Environment = 1,
    /// <summary>逐层读取版本 JSON 并合并继承链。</summary>
    Version = 2,
    /// <summary>查找本机 Java 并比对版本要求。</summary>
    Java = 3,
    /// <summary>客户端 jar 与 libraries：逐文件检查（可补齐）。</summary>
    Libraries = 4,
    /// <summary>资源索引与 assets：按 hash 去重后逐对象检查（可补齐）。</summary>
    Assets = 5,
    /// <summary>natives 解压 / 校验（本平台 dll）。</summary>
    Natives = 6,
    /// <summary>拼装 classpath 与启动参数。</summary>
    Classpath = 7,
    /// <summary>拉起 Java 进程。</summary>
    Process = 8,
    /// <summary>等待游戏窗口 / 日志启动信号。</summary>
    Window = 9,
}

/// <summary>一个阶段的固定信息：中文名、权重（百分比点）、这一步到底在做什么。</summary>
public sealed record LaunchStageInfo(LaunchStage Stage, string Name, int Weight, string What);

/// <summary>
/// 阶段表。权重加起来正好 100，所以「已完成阶段的权重和 + 当前阶段权重 × 阶段内完成比例」
/// 就是整体百分比 —— 阶段切换时不会跳变，因为没有额外的换算系数。
/// </summary>
public static class LaunchStages
{
    public static readonly IReadOnlyList<LaunchStageInfo> All = new LaunchStageInfo[]
    {
        new(LaunchStage.Environment, "目录与账号准备", 5, "检查游戏目录写入权限，准备启动账号"),
        new(LaunchStage.Version, "版本 JSON 与继承链解析", 8, "逐层读取版本 JSON，合并参数与依赖"),
        new(LaunchStage.Java, "Java 定位与版本校验", 10, "查找本机 Java 运行时并比对版本要求"),
        new(LaunchStage.Libraries, "客户端 jar 与 libraries 校验", 24, "逐文件检查启动所需的库文件"),
        new(LaunchStage.Assets, "资源索引与 assets 校验", 38, "按 hash 去重后逐对象检查资源文件"),
        new(LaunchStage.Natives, "natives 解压与校验", 7, "把本平台 DLL 解压到 java.library.path"),
        new(LaunchStage.Classpath, "拼装 classpath 与启动参数", 4, "统计真正进 -cp 的库文件并拼参数"),
        new(LaunchStage.Process, "启动 Java 进程", 2, "创建游戏进程"),
        new(LaunchStage.Window, "等待游戏窗口与日志信号", 2, "轮询窗口句柄与启动日志"),
    };

    public static int Count => All.Count;

    /// <summary>该阶段开始前的累计权重（= 百分比）。</summary>
    private static readonly int[] Before;

    static LaunchStages()
    {
        Before = new int[All.Count + 1];
        for (var i = 0; i < All.Count; i++)
            Before[i + 1] = Before[i] + All[i].Weight;
    }

    public static LaunchStageInfo Info(LaunchStage stage)
    {
        var index = (int)stage - 1;
        if (index < 0 || index >= All.Count) return All[0];
        return All[index];
    }

    /// <summary>该阶段开始前的整体百分比：用它做基准，阶段内进度只在这个区间里增长。</summary>
    public static double PercentBefore(LaunchStage stage)
    {
        var index = Math.Clamp((int)stage - 1, 0, All.Count);
        return Before[index];
    }

    /// <summary>全部阶段的权重和（正常是 100，界面按它做兜底换算）。</summary>
    public static int TotalWeight => Before[All.Count];
}

/// <summary>
/// 一次启动进度的快照。Done / Total 全部来自真实计数（文件数、对象数、继承层数、库条目数）；
/// 拿不到总数的阶段（例如等待窗口）Total = 0，Detail 里给「已处理 N 个」和等待时长，绝不假造百分比。
/// </summary>
public sealed record LaunchProgress(
    LaunchStage Stage,
    string StageName,
    int StageIndex,
    int StageCount,
    string Detail,
    int Done,
    int Total,
    double Percent,
    int SubStep,
    int SubSteps,
    TimeSpan StageElapsed,
    TimeSpan TotalElapsed)
{
    public bool HasCount => Total > 0;

    /// <summary>「已完成 / 总数」；没有总数时说「已处理 N 个」。</summary>
    public string CountText => Total > 0 ? $"{Done:N0} / {Total:N0}" : $"已处理 {Done:N0} 个";
}

/// <summary>
/// 一次启动的最终结果（成功 / 失败 / 取消）。界面拿它在首页留一张卡片：
/// 失败时的阶段和原因必须留在屏幕上，而不是一闪就没了。
/// </summary>
public sealed record LaunchOutcome(
    bool Success,
    bool Cancelled,
    LaunchStage Stage,
    string StageName,
    int StageIndex,
    int StageCount,
    string Detail,
    int Done,
    int Total,
    string? Error,
    TimeSpan Elapsed);

/// <summary>
/// 阶段上报器：把「阶段 + 阶段内完成比例」换算成整体百分比，并保证单调不回退。
/// 它自己不做任何 I/O —— 所有 Done/Total 都是调用方数出来的真实数字。
/// </summary>
internal sealed class LaunchStageReporter
{
    private readonly IProgress<LaunchProgress>? _sink;
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly Stopwatch _stage = new();

    private LaunchStage _stageId = LaunchStage.Environment;
    private int _subStep;
    private int _subSteps = 1;
    private int _done;
    private int _totalItems;
    private string _detail = "";
    private double _percent;
    private long _lastEmitMs;
    private string _lastKey = "";
    private bool _active;

    public LaunchStageReporter(IProgress<LaunchProgress>? sink) => _sink = sink;

    public LaunchStage Stage => _stageId;
    public string StageName => LaunchStages.Info(_stageId).Name;
    public int StageIndex => Math.Clamp((int)_stageId, 1, LaunchStages.Count);
    public string Detail => _detail;
    public int Done => _done;
    public int Total => _totalItems;
    public double Percent => _percent;
    public TimeSpan Elapsed => _total.Elapsed;

    /// <summary>进入一个阶段。subSteps 是这个阶段内部真实的步骤数（例如「校验」+「补齐」= 2）。</summary>
    public void Begin(LaunchStage stage, int subSteps = 1, string? detail = null)
    {
        if (_active) FinishStage("完成");
        _stageId = stage;
        _subSteps = Math.Max(1, subSteps);
        _subStep = 0;
        _done = 0;
        _totalItems = 0;
        _detail = string.IsNullOrEmpty(detail) ? LaunchStages.Info(stage).What : detail;
        _active = true;
        _lastEmitMs = 0;
        _stage.Restart();
        Log.Info("LaunchStage", $"阶段开始 [{StageIndex}/{LaunchStages.Count}] {StageName}");
        Emit(true);
    }

    /// <summary>
    /// 同一阶段里进入下一步（「校验 X/Y」完事，开始「补齐 M/N」）。
    /// 进度片按 subSteps 均分，所以这里的切换只会让百分比继续前进，不会回退。
    /// </summary>
    public void NextStep(int subSteps, string detail)
    {
        _subSteps = Math.Max(1, subSteps);
        _subStep = Math.Min(_subStep + 1, _subSteps - 1);
        _done = 0;
        _totalItems = 0;
        _detail = detail;
        Emit(true);
    }

    /// <summary>上报真实计数。total = 0 表示这一步拿不到总数，只看 Detail。</summary>
    public void Report(int done, int total, string detail, bool force = false)
    {
        _done = Math.Max(0, done);
        _totalItems = Math.Max(0, total);
        _detail = detail;
        Emit(force);
    }

    /// <summary>不算进度的说明（例如「干跑：跳过自动安装」），强制刷新一次。</summary>
    public void Note(string detail) => Report(_done, _totalItems, detail, force: true);

    /// <summary>阶段正常结束：把它推到该阶段区间的末端，下一个阶段从同一位置接着走。</summary>
    public void FinishStage(string outcome = "完成")
    {
        if (!_active) return;
        _active = false;
        Log.Info("LaunchStage",
            $"阶段结束 [{StageIndex}/{LaunchStages.Count}] {StageName} 耗时 {_stage.Elapsed.TotalSeconds:0.000}s（{outcome}）");
        // 故意保留最后一条真实明细（例如「库文件完整：84 个全部就绪」），
        // 只把百分比推到阶段末端；这样失败卡片上留下的永远是最后那件具体的事。
        _percent = Math.Max(_percent, LaunchStages.PercentBefore(_stageId) + LaunchStages.Info(_stageId).Weight);
        Emit(true);
    }

    /// <summary>阶段被中断（取消 / 失败）：只记一行日志，不把百分比推到阶段末端。</summary>
    public void Abort(string outcome)
    {
        if (!_active) return;
        _active = false;
        Log.Info("LaunchStage",
            $"阶段中断 [{StageIndex}/{LaunchStages.Count}] {StageName} 耗时 {_stage.Elapsed.TotalSeconds:0.000}s（{outcome}）");
    }

    private double ComputePercent()
    {
        var info = LaunchStages.Info(_stageId);
        var within = _totalItems > 0 ? Math.Clamp((double)_done / _totalItems, 0, 1) : 0;
        var share = (_subStep + within) / _subSteps;
        return Math.Clamp(LaunchStages.PercentBefore(_stageId) + info.Weight * share, 0, 100);
    }

    private void Emit(bool force)
    {
        var now = Environment.TickCount64;
        // 限流：大循环里每 150ms 最多一条，避免把 UI 线程刷爆；阶段切换 / 收尾一定发。
        if (!force && _totalItems > 0 && _done != _totalItems && now - _lastEmitMs < 150) return;

        // 单调：取历史最大值，任何子步骤重排都不会让进度条倒退。
        var percent = Math.Max(_percent, ComputePercent());
        var key = $"{percent:0.0}|{_done}|{_totalItems}|{_detail}";
        // 内容没变就不重复推一次：同一个数字 + 同一句明细对界面没有任何意义
        if (key == _lastKey) return;
        _lastKey = key;
        _lastEmitMs = now;
        _percent = percent;

        var progress = new LaunchProgress(
            _stageId,
            StageName,
            StageIndex,
            LaunchStages.Count,
            _detail,
            _done,
            _totalItems,
            Math.Round(_percent, 1),
            _subStep,
            _subSteps,
            _stage.Elapsed,
            _total.Elapsed);
        try { _sink?.Report(progress); }
        catch (Exception ex) { Log.Debug("Launch", "进度上报失败：" + ex.Message); }
    }
}

/// <summary>把进度文案里的长路径裁短：界面上一行要放得下，用户还能认出是哪个文件。</summary>
internal static class ProgressText
{
    public static string Short(string? value, int max = 48)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = value.Replace('\\', '/');
        if (text.Length <= max) return text;
        return "…" + text[^max..];
    }

    /// <summary>拼接「说明 + 计数 + 当前条目」的明细行，例如「校验资源 1832 / 4210 · textures/block/stone.png」。</summary>
    public static string Line(string what, int done, int total, string? item = null)
    {
        var count = total > 0 ? $"{done:N0} / {total:N0}" : $"已处理 {done:N0} 个";
        return string.IsNullOrEmpty(item) ? $"{what} {count}" : $"{what} {count} · {Short(item)}";
    }
}
