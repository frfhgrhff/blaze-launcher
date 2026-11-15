using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 下载任务中心：所有下载（游戏文件、联机组件、服务端、模组、整合包）都汇到这里，
/// 对应「下载任务」页面。
/// </summary>
public sealed class DownloadCenter
{
    private readonly ObservableCollection<DownloadTask> _tasks = new();
    private readonly object _gate = new();

    public ReadOnlyObservableCollection<DownloadTask> Tasks { get; }
    public event Action<DownloadTask>? TaskAdded;
    public event Action<DownloadTask>? TaskCompleted;
    public static event Action<DownloadTask>? Progress;

    public DownloadCenter()
    {
        Tasks = new ReadOnlyObservableCollection<DownloadTask>(_tasks);
    }

    public DownloadTask ActiveTask { get; private set; } = null!;

    public bool HasActive => _tasks.Any(t => t.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused);
    public IEnumerable<DownloadTask> Running => _tasks.Where(t => t.State is DownloadState.Waiting or DownloadState.Running);
    public double OverallPercent
    {
        get
        {
            var running = Running.ToList();
            if (running.Count == 0) return 0;
            var total = running.Sum(t => t.Total);
            var received = running.Sum(t => t.Received);
            return total > 0 ? Math.Clamp(received * 100.0 / total, 0, 100) : 0;
        }
    }
    public double OverallSpeed => Running.Sum(t => t.Speed);

    /// <summary>创建并执行一个任务，返回同一个 DownloadTask 供调用方等待。</summary>
    public async Task<DownloadTask> RunAsync(DownloadService svc, DownloadTask task)
    {
        lock (_gate)
        {
            task.State = DownloadState.Running;
            for (var i = task.Items.Count - 1; i >= 0; i--)
                if (task.Items[i].State == DownloadState.Completed) task.Items.RemoveAt(i);
            _tasks.Insert(0, task);
            while (_tasks.Count > 40) _tasks.RemoveAt(_tasks.Count - 1);
        }
        task.ProgressChangedInternal += t => Progress?.Invoke(t);
        TaskAdded?.Invoke(task);

        try
        {
            await svc.RunTaskAsync(task);
        }
        finally
        {
            TaskCompleted?.Invoke(task);
            Progress?.Invoke(task);
        }
        return task;
    }

    /// <summary>单文件下载（小文件使用，也会出现在任务列表中）。</summary>
    public async Task DownloadSingleAsync(DownloadService svc, DownloadItem item, string taskName)
    {
        var task = svc.CreateTask(taskName);
        item.DisplayName = string.IsNullOrEmpty(item.DisplayName) ? System.IO.Path.GetFileName(item.Dest) : item.DisplayName;
        task.Items.Add(item);
        await RunAsync(svc, task);
    }

    public void Cancel(DownloadTask task)
    {
        try { task.Cts.Cancel(); } catch { }
        foreach (var item in task.Items) if (item.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused) item.State = DownloadState.Cancelled;
        if (task.State is DownloadState.Waiting or DownloadState.Running or DownloadState.Paused) task.State = DownloadState.Cancelled;
    }

    public void Pause(DownloadTask task) => task.Pause();
    public void Resume(DownloadTask task) => task.Resume();

    public void CancelAll()
    {
        foreach (var t in Running.ToList()) Cancel(t);
    }

    public void ClearFinished()
    {
        foreach (var t in _tasks.Where(t => t.IsFinished).ToList()) _tasks.Remove(t);
    }

    /// <summary>给下载服务套上取消令牌，任务取消时立即中断。</summary>
    public static CancellationTokenSource Linked(DownloadTask task) => CancellationTokenSource.CreateLinkedTokenSource(task.Cts.Token);
}
