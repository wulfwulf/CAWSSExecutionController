using Contracts;

namespace ExecutionController.Execution;

/// <summary>
/// Transport-independent orchestration boundary (CLAUDE.md §9). Implementations know nothing about
/// WebSockets; callers know nothing about Docker.
/// </summary>
public interface IWorkloadExecutor
{
    /// <summary>Idempotent per workload: adopts the workload's existing container, if any, instead of
    /// creating another one.</summary>
    Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct);

    /// <summary>Adopts the workload's existing container and reports its actual state. Never creates one: a
    /// workload without a container is reported as Failed.</summary>
    Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken);

    Task PauseAsync(Guid workloadId, CancellationToken ct);
    Task ResumeAsync(Guid workloadId, CancellationToken ct);
    Task StopAsync(Guid workloadId, CancellationToken ct);

    event EventHandler<StatusChangedEvent> StatusChanged;
}
