using System.Collections.Concurrent;
using Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Pauses and resumes each workload according to its ExecutionWindows (P.1), using only IWorkloadExecutor.
///
/// One lightweight loop per registered workload sleeps (via TimeProvider-backed Task.Delay) exactly
/// until that workload's next window boundary, instead of a single loop periodically re-scanning every
/// workload — the overhead this causes is O(1) per actual state change instead of O(workload count) per
/// fixed tick, and a workload sitting idle for hours between windows costs nothing but one pending timer.
/// A workload's own windows never change after Register, so they are merged/sorted once up front.
///
/// Overrun (changed 24/09/2026): a workload still going when its LAST window ends is no longer paused
/// there - with no later window, nothing would ever resume it, and it sat "paused" forever. It now keeps
/// running (resumed if it was paused), and every OverrunReportIntervalSeconds its self-reported progress
/// is sent as a running StatusChangedEvent (<see cref="StatusReported"/>) so Backend API can re-estimate
/// when it will finish.
/// </summary>
public sealed class ExecutionWindowScheduler : BackgroundService
{
    internal const string OverrunStatusText = "Running past its planned windows";

    private readonly IWorkloadExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly IWorkloadProgressReader _progressReader;
    private readonly TimeSpan _overrunReportInterval;
    private readonly ILogger<ExecutionWindowScheduler> _logger;

    private readonly ConcurrentDictionary<Guid, string> _statusByWorkload = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loopsByWorkload = new();

    // Set before any request can reach Register, so every workload loop stops on shutdown.
    private CancellationToken _stoppingToken;

    public ExecutionWindowScheduler(
        IWorkloadExecutor executor,
        TimeProvider timeProvider,
        IWorkloadProgressReader progressReader,
        IOptions<ExecutionWindowSchedulerOptions> options,
        ILogger<ExecutionWindowScheduler> logger)
    {
        _executor = executor;
        _timeProvider = timeProvider;
        _progressReader = progressReader;
        _overrunReportInterval = TimeSpan.FromSeconds(options.Value.OverrunReportIntervalSeconds);
        _logger = logger;
        _executor.StatusChanged += OnStatusChanged;
    }

    /// <summary>Status reports that aren't a container state change (those come from
    /// IWorkloadExecutor.StatusChanged) - currently only the periodic overrun progress report.
    /// ExecutionControllerHostedService relays these to Backend API like any other status event.</summary>
    public event EventHandler<StatusChangedEvent>? StatusReported;

    /// <summary>
    /// Starts the workload's loop after its container was created. Evaluates immediately, so a workload
    /// started outside a window is paused straight away.
    /// </summary>
    public void Register(Guid workloadId, IReadOnlyList<ExecutionWindow> windows)
    {
        var merged = MergeWindows(windows);
        _statusByWorkload[workloadId] = StatusCode.Running;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        if (!_loopsByWorkload.TryAdd(workloadId, cts))
        {
            cts.Dispose(); // already registered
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
                    return; // terminal status
                }

                var (shouldBeRunning, nextBoundaryUtc) = Evaluate(_timeProvider.GetUtcNow(), mergedWindows);
                await ApplyAsync(workloadId, status, shouldBeRunning, ct);

                if (nextBoundaryUtc is null)
                {
                    // past every window - no further transitions, just keep reporting progress until it ends
                    await ReportOverrunAsync(workloadId, ct);
                    return;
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
            // Shutdown or terminal status; not an error.
        }
        finally
        {
            if (_loopsByWorkload.TryRemove(workloadId, out var cts))
            {
                cts.Dispose();
            }
        }
    }

    private async Task ReportOverrunAsync(Guid workloadId, CancellationToken ct)
    {
        _logger.LogInformation("Workload {WorkloadId} is still running after its last planned window", workloadId);

        while (!ct.IsCancellationRequested)
        {
            if (!_statusByWorkload.TryGetValue(workloadId, out var status) || status != StatusCode.Running)
            {
                return; // terminal (OnStatusChanged also cancels ct), or a resume that never took effect
            }

            try
            {
                var progress = await _progressReader.ReadProgressPercentAsync(workloadId, ct);
                StatusReported?.Invoke(this, new StatusChangedEvent(
                    workloadId, StatusCode.Running, OverrunStatusText, _timeProvider.GetUtcNow(), progress));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Same R.2 backstop as ApplyAsync: a failed report must never end this workload's loop.
                _logger.LogError(ex, "Overrun progress report failed for workload {WorkloadId}", workloadId);
            }

            await Task.Delay(_overrunReportInterval, _timeProvider, ct);
        }
    }

    private async Task ApplyAsync(Guid workloadId, string status, bool shouldBeRunning, CancellationToken ct)
    {
        try
        {
            if (shouldBeRunning && status == StatusCode.Paused)
            {
                await _executor.ResumeAsync(workloadId, ct);

                // Updated optimistically so the next iteration sees it; the compare-and-swap keeps a
                // concurrent event (e.g. Failed) instead of overwriting it.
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
            // R.2 backstop: the executor reports failures as events, but a throw must not end the loop.
            _logger.LogError(ex, "Window transition failed for workload {WorkloadId}", workloadId);
        }
    }

    private void OnStatusChanged(object? sender, StatusChangedEvent e)
    {
        _statusByWorkload[e.WorkloadId] = e.StatusCode;

        if (e.StatusCode is StatusCode.Completed or StatusCode.Failed &&
            _loopsByWorkload.TryGetValue(e.WorkloadId, out var cts))
        {
            cts.Cancel(); // wakes RunLoopAsync's Task.Delay
        }
    }

    /// <summary>Given "now" and a workload's merged (disjoint, ascending) windows, returns whether it
    /// should currently be running and the next UTC instant (if any) that answer would change at. Past
    /// the last window (or with no windows at all) a workload should be running - it overran its plan and
    /// is left to finish rather than paused forever - and there is no further boundary.</summary>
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

        return (true, null);
    }

    /// <summary>Sorts windows by start and merges overlapping/adjacent ones.</summary>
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
