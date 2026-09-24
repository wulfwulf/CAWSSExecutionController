using System.Collections.Concurrent;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// The only class that calls Docker.DotNet. A failure for one workload is turned into a Failed
/// StatusChangedEvent and never thrown (R.2). Uses IContainerOperations, the container lifecycle subset
/// of IDockerClient.
/// </summary>
public sealed class DockerWorkloadExecutor : IWorkloadExecutor
{
    private readonly IContainerOperations _containers;
    private readonly DockerWorkloadExecutorOptions _options;
    private readonly ILogger<DockerWorkloadExecutor> _logger;
    private readonly IExecutionDatabaseProvisioner _executionDatabaseProvisioner;
    private readonly ConcurrentDictionary<Guid, string> _containerIdsByWorkload = new();

    // Ensures a terminal status is reported exactly once, whether from StopAsync or the exit watcher.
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
                Env = BuildEnv(executionDatabase),
                HostConfig = new HostConfig
                {
                    NanoCPUs = command.VCpu * 1_000_000_000L,
                    Memory = command.RamMb * 1024L * 1024L,
                    RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
                    // null = Docker's default bridge (the old behaviour when no network is configured)
                    NetworkMode = string.IsNullOrWhiteSpace(_options.WorkloadNetwork) ? null : _options.WorkloadNetwork,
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

    private static List<string> BuildEnv(ExecutionDatabaseHandle executionDatabase)
    {
        var env = new List<string> { $"EXECUTION_DB_CONNECTION_STRING={executionDatabase.ConnectionString}" };
        if (executionDatabase.Url is not null)
        {
            env.Add($"EXECUTION_DB_URL={executionDatabase.Url}");
        }

        return env;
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
            // Sends SIGTERM, then SIGKILL after the grace period.
            await _containers.StopContainerAsync(containerId, new ContainerStopParameters
            {
                WaitBeforeKillSeconds = (uint)_options.StopGraceSeconds,
            }, ct);
            RaiseTerminalOnce(workloadId, StatusCode.Completed, "Container stopped");
        });

    /// <summary>
    /// Reports Completed/Failed when the container exits on its own. Runs for the container's lifetime,
    /// independent of StartAsync's cancellation token, and never throws (R.2).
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
            // A failed wait call says nothing about the workload's outcome, so it is only logged.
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
    /// Runs a Docker operation on the workload's container and turns any failure, including an unknown
    /// workload, into a Failed event (R.2). Uses RaiseTerminalOnce, so a failure after a terminal status
    /// was already reported (e.g. pausing a container that just exited) is only logged.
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
