using System.Collections.Concurrent;
using Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Turns a workload's ExecutionWindows (received once in StartCommand) into ongoing Pause/Resume calls
/// over the workload's lifetime — the piece NFR P.1 needs that was previously missing entirely
/// (backlog.md #1 / contracts.md's original "not triggered by anything yet" note on the pause
/// endpoint): ExecutionWindows was recorded but never read again after StartAsync. Runs entirely
/// against IWorkloadExecutor (CLAUDE.md §9 — no Docker/WebSocket knowledge here).
///
/// One lightweight loop per registered workload sleeps (via TimeProvider-backed Task.Delay) exactly
/// until that workload's next window boundary, instead of a single loop periodically re-scanning every
/// workload — the overhead this causes is O(1) per actual state change instead of O(workload count) per
/// fixed tick, and a workload sitting idle for hours between windows costs nothing but one pending timer.
/// A workload's own windows never change after Register, so they are merged/sorted once up front.
/// </summary>
public sealed class ExecutionWindowScheduler : BackgroundService
{
    private readonly IWorkloadExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExecutionWindowScheduler> _logger;

    private readonly ConcurrentDictionary<Guid, string> _statusByWorkload = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loopsByWorkload = new();

    // Set synchronously at the start of ExecuteAsync (before the host finishes starting, i.e. before any
    // HTTP request could reach Register) so newly-registered workloads' loops stop on app shutdown too.
    private CancellationToken _stoppingToken;

    public ExecutionWindowScheduler(
        IWorkloadExecutor executor,
        TimeProvider timeProvider,
        ILogger<ExecutionWindowScheduler> logger)
    {
        _executor = executor;
        _timeProvider = timeProvider;
        _logger = logger;
        _executor.StatusChanged += OnStatusChanged;
    }

    /// <summary>
    /// Called by ExecutionEndpoints right after a StartAsync call that actually produced a container,
    /// handing the scheduler the windows it now owns. Starts a dedicated loop for this workload that
    /// evaluates immediately (a container always starts running - DockerWorkloadExecutor.StartAsync -
    /// so a workload starting outside its first window is paused straight away) and then sleeps until
    /// the next boundary.
    /// </summary>
    public void Register(Guid workloadId, IReadOnlyList<ExecutionWindow> windows)
    {
        var merged = MergeWindows(windows);
        _statusByWorkload[workloadId] = StatusCode.Running;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        if (!_loopsByWorkload.TryAdd(workloadId, cts))
        {
            cts.Dispose(); // already registered - Register should only be called once per workload
            return;
        }

        _ = RunLoopAsync(workloadId, merged, cts.Token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunLoopAsync(Guid workloadId, IReadOnlyList<ExecutionWindow> mergedWindows, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_statusByWorkload.TryGetValue(workloadId, out var status) ||
                    (status != StatusCode.Running && status != StatusCode.Paused))
                {
                    return; // reached a terminal status already - nothing left to schedule
                }

                var (shouldBeRunning, nextBoundaryUtc) = Evaluate(_timeProvider.GetUtcNow(), mergedWindows);
                await ApplyAsync(workloadId, status, shouldBeRunning, ct);

                if (nextBoundaryUtc is null)
                {
                    return; // past every window - no further transitions to schedule
                }

                var delay = nextBoundaryUtc.Value - _timeProvider.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // service stopping, or the workload reached a terminal status (OnStatusChanged cancels this
            // token) - neither is an error.
        }
        finally
        {
            if (_loopsByWorkload.TryRemove(workloadId, out var cts))
            {
                cts.Dispose();
            }
        }
    }

    private async Task ApplyAsync(Guid workloadId, string status, bool shouldBeRunning, CancellationToken ct)
    {
        try
        {
            if (shouldBeRunning && status == StatusCode.Paused)
            {
                await _executor.ResumeAsync(workloadId, ct);

                // Updated optimistically (not solely via OnStatusChanged) so this method's own effect is
                // visible to this workload's very next loop iteration even against an IWorkloadExecutor
                // that never raises StatusChanged for Pause/Resume - the CAS leaves a genuine concurrent
                // event (e.g. Failed, raised mid-call) in place instead of clobbering it.
                _statusByWorkload.TryUpdate(workloadId, StatusCode.Running, status);
            }
            else if (!shouldBeRunning && status == StatusCode.Running)
            {
                await _executor.PauseAsync(workloadId, ct);
                _statusByWorkload.TryUpdate(workloadId, StatusCode.Paused, status);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // IWorkloadExecutor implementations (DockerWorkloadExecutor) already isolate their own
            // failures into a Failed StatusChangedEvent instead of throwing (R.2) — this catch is only a
            // backstop so an unexpected throw for one workload can never take down its own loop, let
            // alone any other workload's (each workload already has its own independent loop/Task).
            _logger.LogError(ex, "Window transition failed for workload {WorkloadId}", workloadId);
        }
    }

    private void OnStatusChanged(object? sender, StatusChangedEvent e)
    {
        _statusByWorkload[e.WorkloadId] = e.StatusCode;

        if (e.StatusCode is StatusCode.Completed or StatusCode.Failed &&
            _loopsByWorkload.TryGetValue(e.WorkloadId, out var cts))
        {
            cts.Cancel(); // wakes RunLoopAsync's Task.Delay immediately instead of leaving it pending
        }
    }

    /// <summary>Given "now" and a workload's merged (disjoint, ascending) windows, returns whether it
    /// should currently be running and the next UTC instant (if any) that answer would change at.</summary>
    internal static (bool ShouldBeRunning, DateTimeOffset? NextBoundaryUtc) Evaluate(
        DateTimeOffset now, IReadOnlyList<ExecutionWindow> mergedWindows)
    {
        foreach (var window in mergedWindows)
        {
            if (now < window.StartUtc)
            {
                return (false, window.StartUtc);
            }

            if (now < window.EndUtc)
            {
                return (true, window.EndUtc);
            }
        }

        return (false, null);
    }

    /// <summary>Sorts by start time and merges overlapping/adjacent windows, so Evaluate can assume a
    /// disjoint, ascending list regardless of what the Scheduler component actually produced.</summary>
    internal static IReadOnlyList<ExecutionWindow> MergeWindows(IReadOnlyList<ExecutionWindow> windows)
    {
        var sorted = windows.OrderBy(w => w.StartUtc).ToList();
        var merged = new List<ExecutionWindow>();

        foreach (var window in sorted)
        {
            if (merged.Count > 0 && window.StartUtc <= merged[^1].EndUtc)
            {
                if (window.EndUtc > merged[^1].EndUtc)
                {
                    merged[^1] = merged[^1] with { EndUtc = window.EndUtc };
                }
            }
            else
            {
                merged.Add(window);
            }
        }

        return merged;
    }
}
