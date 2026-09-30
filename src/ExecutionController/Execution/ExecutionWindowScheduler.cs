using System.Collections.Concurrent;
using Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Pauses and resumes each workload according to its ExecutionWindows (P.1), using only IWorkloadExecutor.
///
/// Each registered workload has its own loop that sleeps until its next window boundary. Windows are
/// merged and sorted once in Register.
/// </summary>
public sealed class ExecutionWindowScheduler : BackgroundService
{
    private readonly IWorkloadExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExecutionWindowScheduler> _logger;

    private readonly ConcurrentDictionary<Guid, string> _statusByWorkload = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loopsByWorkload = new();

    // Set before any request can reach Register, so every workload loop stops on shutdown.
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
    /// Starts the workload's loop after its container was created. Evaluates immediately, so a workload
    /// started outside a window is paused straight away.
    /// </summary>
    public void Register(Guid workloadId, IReadOnlyList<ExecutionWindow> windows)
    {
        var merged = MergeWindows(windows);

        // Keeps a status already reported: a container that exits at once can report Completed/Failed
        // before the start endpoint calls Register, and a duplicate Register must not reset a paused one.
        _statusByWorkload.TryAdd(workloadId, StatusCode.Running);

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
                    return; // past every window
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

    /// <summary>Whether the workload should be running now and when that next changes, given merged
    /// windows.</summary>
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
