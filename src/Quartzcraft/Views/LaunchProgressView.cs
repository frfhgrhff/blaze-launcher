using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Quartzcraft.Services;

namespace Quartzcraft.Views;

/// <summary>
/// 把 <see cref="LaunchService"/> 上报的真实进度渲染到主窗口的启动浮层上
/// （OverlayBar / OverlayStatus）。浮层控件住在 MainWindow.axaml 里，这里只改名和值，
/// 不改主窗口代码。
///
/// 之所以做成窗口级的独立对象而不是写在页面里：启动可能从首页、实例页、最近游玩、助手发起，
/// 而首页会被反复重建；视图按窗口缓存一份，任何入口启动时浮层上都是真实阶段 + 真实计数。
/// </summary>
internal sealed class LaunchProgressView
{
    /// <summary>
    /// 一个窗口只挂一个进度视图：首页可能被反复重建（切页会 new 一个新 HomePage），
    /// 但启动浮层是窗口级的，订阅也只能有一份，否则每次回首页都多一个订阅者。
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, LaunchProgressView> Shared = new();

    public static void Attach(AppServices app, Window shell) =>
        Shared.GetValue(shell, w => new LaunchProgressView(app, w));

    private readonly AppServices _app;
    private readonly Window _shell;
    private ProgressBar? _bar;
    private TextBlock? _status;
    private bool _attached;

    private LaunchProgressView(AppServices app, Window shell)
    {
        _app = app;
        _shell = shell;
        _app.Launch.ProgressChanged += OnProgress;
        _app.Launch.LaunchFinished += OnFinished;
        _attached = true;
    }

    /// <summary>窗口销毁前解绑（正常关窗时会走到；弱表本身也不会拖住窗口）。</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _app.Launch.ProgressChanged -= OnProgress;
        _app.Launch.LaunchFinished -= OnFinished;
    }

    private void OnProgress(LaunchProgress p) => Dispatcher.UIThread.Post(() => Render(p));

    private void Render(LaunchProgress p)
    {
        if (!_attached) return;

        // 控件按需解析：浮层第一次可见之前 FindControl 也可能返回 null，下一次事件再试。
        _bar ??= _shell.FindControl<ProgressBar>("OverlayBar");
        _status ??= _shell.FindControl<TextBlock>("OverlayStatus");

        if (_bar is not null)
        {
            // 主窗口打开浮层时会把进度条设成「不确定」动画，这里切回按真实百分比走。
            if (_bar.IsIndeterminate) _bar.IsIndeterminate = false;
            if (_bar.Maximum != 100 || _bar.Minimum != 0)
            {
                _bar.Minimum = 0;
                _bar.Maximum = 100;
            }
            // 阶段切换时（例如「无需补齐」直接把该阶段走完）值可能一次前进一大截，
            // 给个短过渡让它平滑滑过去，但数据本身仍然是真实计数算出来的。
            _bar.Transitions ??= new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition
                {
                    Property = Avalonia.Controls.Primitives.RangeBase.ValueProperty,
                    Duration = TimeSpan.FromMilliseconds(160),
                },
            };
            _bar.Value = p.Percent;
        }

        if (_status is not null)
        {
            // 三行：阶段 + 计数 / 明细（含当前文件）/ 百分比 + 耗时
            var count = p.Total > 0 || p.Done > 0 ? $" · {p.CountText}" : "";
            _status.Text =
                $"阶段 {p.StageIndex}/{p.StageCount} · {p.StageName}{count}\n" +
                p.Detail + "\n" +
                $"{p.Percent:0.0}% · 本阶段 {p.StageElapsed.TotalSeconds:0.0}s · 已用时 {p.TotalElapsed.TotalSeconds:0.0}s";
        }
    }

    private void OnFinished(LaunchOutcome outcome) => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached) return;
        // 成功时保留 100%：浮层是在这一帧之后才收起的，归零会让用户永远看不到「跑满」。
        // 失败/取消才复位，下一次启动的第一个进度事件本身就会把值从 0 重新推上去。
        if (_bar is not null && !outcome.Success) _bar.Value = 0;
        if (_status is not null)
        {
            _status.Text = outcome.Success
                ? "已启动"
                : outcome.Cancelled
                    ? $"已取消启动（阶段 {outcome.StageIndex}/{outcome.StageCount} · {outcome.StageName}）"
                    : $"启动失败（阶段 {outcome.StageIndex}/{outcome.StageCount} · {outcome.StageName}）";
        }
    });
}
