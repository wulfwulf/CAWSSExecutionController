using System.Collections.Concurrent;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Only class in the process that calls Docker.DotNet directly (component design principle).
/// Every public method is self-contained: a failure for one WorkloadId is caught here, turned into
/// a Failed StatusChangedEvent, and never thrown upward — one workload's container problem must not
/// affect another workload or crash the process (R.2). Depends on IContainerOperations rather than
/// the full IDockerClient because container lifecycle is all this MVP slice needs, which also keeps
/// the Docker.DotNet surface a unit test has to fake small.
/// </summary>
public sealed class DockerWorkloadExecutor : IWorkloadExecutor
{
    private readonly IContainerOperations _containers;
    private readonly DockerWorkloadExecutorOptions _options;
    private readonly ILogger<DockerWorkloadExecutor> _logger;
    private readonly IExecutionDatabaseProvisioner _executionDatabaseProvisioner;
    private readonly ConcurrentDictionary<Guid, string> _containerIdsByWorkload = new();

    // A workload's terminal status (Completed/Failed) must be reported exactly once, whether it comes
    // from an explicit StopAsync call or from the background exit watcher below noticing the container
    // exited on its own - without this, both could race and raise two conflicting terminal events.
    private readonly ConcurrentDictionary<Guid, byte> _terminalStatusReported = new();

    public event EventHandler<StatusChangedEvent>? StatusChanged;

    public DockerWorkloadExecutor(
        IContainerOperations containers,
        IOptions<DockerWorkloadExecutorOptions> options,
        IOptions<ExecutionDatabaseProvisionerOptions> executionDatabaseOptions,
        ILogger<DockerWorkloadExecutor> logger)
        : this(containers, options, logger, new ExecutionDatabaseProvisioner(executionDatabaseOptions, logger))
    {
    }

    internal DockerWorkloadExecutor(
        IContainerOperations containers,
        IOptions<DockerWorkloadExecutorOptions> options,
        ILogger<DockerWorkloadExecutor> logger,
        IExecutionDatabaseProvisioner executionDatabaseProvisioner)
    {
        _containers = containers;
        _options = options.Value;
        _logger = logger;
        _executionDatabaseProvisioner = executionDatabaseProvisioner;
    }

    public async Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct)
    {
        try
        {
            var executionDatabase = await _executionDatabaseProvisioner.ProvisionAsync(command.WorkloadId, ct);

            var response = await _containers.CreateContainerAsync(new CreateContainerParameters
            {
                Image = command.DockerImage,
                Labels = new Dictionary<string, string> { ["workload-id"] = command.WorkloadId.ToString() },
                Env = [$"EXECUTION_DB_CONNECTION_STRING={executionDatabase.ConnectionString}"],
                HostConfig = new HostConfig
                {
                    NanoCPUs = command.VCpu * 1_000_000_000L,
                    Memory = command.RamMb * 1024L * 1024L,
                    RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
                },
            }, ct);

            _containerIdsByWorkload[command.WorkloadId] = response.ID;

            var started = await _containers.StartContainerAsync(response.ID, new ContainerStartParameters(), ct);
            if (!started)
            {
                throw new InvalidOperationException($"Docker refused to start container {response.ID}");
            }

            Raise(command.WorkloadId, StatusCode.Running, "Container started");
            _ = WatchForExitAsync(command.WorkloadId, response.ID);
            return new ExecutionHandle(command.WorkloadId, response.ID);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "StartAsync failed for workload {WorkloadId}", command.WorkloadId);
            Raise(command.WorkloadId, StatusCode.Failed, $"Start failed: {ex.Message}");
            return new ExecutionHandle(command.WorkloadId, string.Empty);
        }
    }

    public Task PauseAsync(Guid workloadId, CancellationToken ct) =>
        RunIsolated(workloadId, async containerId =>
        {
            await _containers.PauseContainerAsync(containerId, ct);
            Raise(workloadId, StatusCode.Paused, "Container paused");
        });

    public Task ResumeAsync(Guid workloadId, CancellationToken ct) =>
        RunIsolated(workloadId, async containerId =>
        {
            await _containers.UnpauseContainerAsync(containerId, ct);
            Raise(workloadId, StatusCode.Running, "Container resumed");
        });

    public Task StopAsync(Guid workloadId, CancellationToken ct) =>
        RunIsolated(workloadId, async containerId =>
        {
            // StopContainerAsync itself sends SIGTERM then SIGKILL after the grace period, which is
            // exactly the "graceful stop with a timeout before kill" the component design calls for.
            await _containers.StopContainerAsync(containerId, new ContainerStopParameters
            {
                WaitBeforeKillSeconds = (uint)_options.StopGraceSeconds,
            }, ct);
            RaiseTerminalOnce(workloadId, StatusCode.Completed, "Container stopped");
        });

    /// <summary>
    /// Reports a workload's container exiting on its own - i.e. the workload's own process finished
    /// or crashed, rather than being told to stop via StopAsync. Without this, nothing ever notices:
    /// StatusChanged only otherwise fires from an explicit Start/Pause/Resume/Stop call, so a workload
    /// whose container simply runs to completion would be reported as Running forever. Runs for the
    /// container's entire lifetime, independent of the StartAsync call's own cancellation token, and
    /// isolates its own failures the same way RunIsolated does (R.2) - it must never throw unobserved.
    /// </summary>
    private async Task WatchForExitAsync(Guid workloadId, string containerId)
    {
        try
        {
            var result = await _containers.WaitContainerAsync(containerId, CancellationToken.None);
            if (result.StatusCode == 0)
            {
                RaiseTerminalOnce(workloadId, StatusCode.Completed, "Container exited on its own");
            }
            else
            {
                RaiseTerminalOnce(workloadId, StatusCode.Failed, $"Container exited with code {result.StatusCode}");
            }
        }
        catch (Exception ex)
        {
            // Only a real exit (successful WaitContainerAsync result) is reported as Completed/Failed
            // above - a failure of the wait call itself (e.g. a transient Docker daemon hiccup) says
            // nothing about whether the workload's own process succeeded, so it must not be turned into
            // a false Failed status for the workload.
            _logger.LogWarning(ex, "Could not watch container {ContainerId} for workload {WorkloadId} to exit", containerId, workloadId);
        }
    }

    private void RaiseTerminalOnce(Guid workloadId, string statusCode, string statusText)
    {
        if (_terminalStatusReported.TryAdd(workloadId, 0))
        {
            Raise(workloadId, statusCode, statusText);
        }
    }

    /// <summary>
    /// Shared per-workload isolation boundary (R.2): looks up the tracked container, runs the given
    /// Docker.DotNet operation, and converts any failure — including "unknown workload" — into a
    /// Failed event instead of an exception that would otherwise propagate out of the executor.
    ///
    /// Uses RaiseTerminalOnce, not a plain Raise — found 23/09/2026 from a real run: a container
    /// that finishes almost immediately can already have exited by the time ExecutionWindowScheduler's
    /// next scheduled PauseAsync call (queued right after Start) reaches Docker, which then answers
    /// 409 Conflict ("container is not running"). WatchForExitAsync will already have reported
    /// Completed for that same workload by then — a plain Raise here would still fire a second,
    /// contradictory Failed event, and WorkloadStatusUpdateService (Backend API) applies whatever
    /// status arrives last with no ordering guard of its own, so the workload's real outcome
    /// (Completed) got silently overwritten by this unrelated race. RaiseTerminalOnce makes this
    /// path respect the same "exactly once" terminal-status guarantee Stop/WatchForExitAsync already
    /// do - once a terminal status is reported, a later Pause/Resume/Stop failure for the same
    /// workload is logged but never raised.
    /// </summary>
    private async Task RunIsolated(Guid workloadId, Func<string, Task> operation)
    {
        try
        {
            if (!_containerIdsByWorkload.TryGetValue(workloadId, out var containerId))
            {
                throw new InvalidOperationException($"No tracked container for workload {workloadId}");
            }

            await operation(containerId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Operation failed for workload {WorkloadId}", workloadId);
            RaiseTerminalOnce(workloadId, StatusCode.Failed, ex.Message);
        }
    }

    private void Raise(Guid workloadId, string statusCode, string statusText) =>
        StatusChanged?.Invoke(this, new StatusChangedEvent(workloadId, statusCode, statusText, DateTimeOffset.UtcNow));
}
