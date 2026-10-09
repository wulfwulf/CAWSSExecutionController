using System.Collections.Concurrent;
using Contracts;
using ExecutionController.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Pauses and resumes each workload according to its ExecutionWindows (P.1), using only IWorkloadExecutor.
///
/// Each registered workload has its own loop that sleeps until its next window boundary. Windows are
/// merged and sorted once in Register.
///
/// A failed pause or resume never fails the workload, whose container is left as it was (R.1). It is
/// retried TransitionAttempts times, with a delay doubling from TransitionRetryDelaySeconds, then again
/// every TransitionRetryIntervalSeconds (or at the next boundary, if sooner) until the container is in
/// the state its windows ask for at that time. Each failed attempt is logged to the log database.
///
/// A workload still running when its last window ends keeps running (resumed if paused), and every
/// OverrunReportIntervalSeconds its reported progress is sent as a running StatusChangedEvent
/// (<see cref="StatusReported"/>) so Backend API can re-estimate its finish.
/// </summary>
public sealed class ExecutionWindowScheduler : BackgroundService
{
    internal const string OverrunStatusText = "Running past its planned windows";

    private readonly IWorkloadExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly IWorkloadProgressReader _progressReader;
    private readonly ILogRepository _logRepository;
    private readonly TimeSpan _overrunReportInterval;
    private readonly int _transitionAttempts;
    private readonly TimeSpan _transitionRetryDelay;
    private readonly TimeSpan _transitionRetryInterval;
    private readonly ILogger<ExecutionWindowScheduler> _logger;

    private readonly ConcurrentDictionary<Guid, string> _statusByWorkload = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loopsByWorkload = new();

    // Set before any request can reach Register, so every workload loop stops on shutdown.
    private CancellationToken _stoppingToken;

    public ExecutionWindowScheduler(
        IWorkloadExecutor executor,
        TimeProvider timeProvider,
        IWorkloadProgressReader progressReader,
        ILogRepository logRepository,
        IOptions<ExecutionWindowSchedulerOptions> options,
        ILogger<ExecutionWindowScheduler> logger)
    {
        _executor = executor;
        _timeProvider = timeProvider;
        _progressReader = progressReader;
        _logRepository = logRepository;
        _overrunReportInterval = TimeSpan.FromSeconds(options.Value.OverrunReportIntervalSeconds);
        _transitionAttempts = Math.Max(1, options.Value.TransitionAttempts);
        _transitionRetryDelay = TimeSpan.FromSeconds(options.Value.TransitionRetryDelaySeconds);
        _transitionRetryInterval = TimeSpan.FromSeconds(options.Value.TransitionRetryIntervalSeconds);
        _logger = logger;
        _executor.StatusChanged += OnStatusChanged;
    }

    /// <summary>Status reports that aren't container state changes: the periodic overrun progress report.
    /// Relayed to Backend API by ExecutionControllerHostedService.</summary>
    public event EventHandler<StatusChangedEvent>? StatusReported;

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

    // Nothing to run itself: the host cancels stoppingToken on shutdown, which stops every workload loop.
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        return Task.CompletedTask;
    }

    private async Task RunLoopAsync(Guid workloadId, IReadOnlyList<ExecutionWindow> mergedWindows, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_statusByWorkload.TryGetValue(workloadId, out var status) ||
                    (status != StatusCode.Running && status != StatusCode.Paused))
                {
                    return; // terminal status
                }

                var (shouldBeRunning, nextBoundaryUtc) = Evaluate(_timeProvider.GetUtcNow(), mergedWindows);
                var converged = await ConvergeAsync(workloadId, shouldBeRunning, cancellationToken);

                if (converged && nextBoundaryUtc is null)
                {
                    // Past every window: keep reporting progress until it ends.
                    await ReportOverrunAsync(workloadId, cancellationToken);
                    return;
                }

                var retryUtc = _timeProvider.GetUtcNow() + _transitionRetryInterval;
                var wakeUpUtc = converged || nextBoundaryUtc < retryUtc ? nextBoundaryUtc!.Value : retryUtc;
                var delay = wakeUpUtc - _timeProvider.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown or terminal status; not an error.
        }
        finally
        {
            if (_loopsByWorkload.TryRemove(workloadId, out var cancellationTokenSource))
            {
                cancellationTokenSource.Dispose();
            }
        }
    }

    private async Task ReportOverrunAsync(Guid workloadId, CancellationToken ct)
    {
        _logger.LogInformation("Workload {WorkloadId} is still running after its last planned window", workloadId);

        // Ends on a non-running status, or when Task.Delay throws on cancellation.
        while (true)
        {
            if (!_statusByWorkload.TryGetValue(workloadId, out var status) || status != StatusCode.Running)
            {
                return; // terminal, or the resume didn't take effect
            }

            try
            {
                var progress = await _progressReader.ReadProgressPercentAsync(workloadId, ct);
                StatusReported?.Invoke(this, new StatusChangedEvent(
                    workloadId, StatusCode.Running, OverrunStatusText, _timeProvider.GetUtcNow(), progress));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // R.2: a failed report must not end the loop.
                _logger.LogError(ex, "Overrun progress report failed for workload {WorkloadId}", workloadId);
            }

            await Task.Delay(_overrunReportInterval, _timeProvider, ct);
        }
    }

    /// <summary>Pauses or resumes the workload until it is in the state its windows ask for, at most
    /// TransitionAttempts times.</summary>
    /// <returns>Whether it is in that state, or no longer active.</returns>
    private async Task<bool> ConvergeAsync(Guid workloadId, bool shouldBeRunning, CancellationToken cancellationToken)
    {
        var retryDelay = _transitionRetryDelay;
        for (var attempt = 1; ; attempt++)
        {
            var status = _statusByWorkload.GetValueOrDefault(workloadId);
            if (status is not (StatusCode.Running or StatusCode.Paused) || (status == StatusCode.Running) == shouldBeRunning)
            {
                return true;
            }

            if (await TryTransitionAsync(workloadId, status, shouldBeRunning, attempt, cancellationToken))
            {
                return true;
            }

            if (attempt == _transitionAttempts)
            {
                return false;
            }

            await Task.Delay(retryDelay, _timeProvider, cancellationToken);
            retryDelay *= 2;
        }
    }

    private async Task<bool> TryTransitionAsync(Guid workloadId, string status, bool shouldBeRunning, int attempt, CancellationToken cancellationToken)
    {
        try
        {
            if (shouldBeRunning)
            {
                await _executor.ResumeAsync(workloadId, cancellationToken);
            }
            else
            {
                await _executor.PauseAsync(workloadId, cancellationToken);
            }

            // Updated optimistically so the next iteration sees it; the compare-and-swap keeps a
            // concurrent event (e.g. Failed) instead of overwriting it.
            _statusByWorkload.TryUpdate(workloadId, shouldBeRunning ? StatusCode.Running : StatusCode.Paused, status);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var message = $"{(shouldBeRunning ? "Resuming" : "Pausing")} the container failed (attempt {attempt} of {_transitionAttempts}); it is retried: {exception.Message}";
            _logger.LogWarning(exception, "Workload {WorkloadId}: {Message}", workloadId, message);
            await WriteLogAsync(workloadId, message);
            return false;
        }
    }

    private async Task WriteLogAsync(Guid workloadId, string message)
    {
        try
        {
            await _logRepository.WriteAsync(
                new LogEntry(workloadId.ToString(), _timeProvider.GetUtcNow(), LogSeverity.Warning, "execution-controller", message),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // R.2: a CouchDB failure must not stop the retries.
            _logger.LogWarning(exception, "Failed to write a log entry for workload {WorkloadId}", workloadId);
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
    /// windows. Past the last window (or without windows) it should be running, with no further boundary.</summary>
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
