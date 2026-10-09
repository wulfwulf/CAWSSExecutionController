using Contracts;

namespace ExecutionController.Execution;

/// <summary>
/// Transport-independent orchestration boundary (CLAUDE.md §9). Implementations know nothing about
/// WebSockets; callers know nothing about Docker.
/// </summary>
public interface IWorkloadExecutor
{
    /// <summary>Idempotent per workload: adopts the workload's existing container, if any, instead of
    /// creating another one, and reports the final status of a workload whose container was cleaned up.</summary>
    Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken cancellationToken);

    /// <summary>Adopts the workload's existing container and reports its actual state. Never creates one: a
    /// workload without a container is reported as Failed.</summary>
    Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken);

    /// <summary>Throws if Docker couldn't pause the container, which is then left as it was, so the caller
    /// can retry. A workload without a container is reported as Failed.</summary>
    Task PauseAsync(Guid workloadId, CancellationToken cancellationToken);

    /// <summary>Like <see cref="PauseAsync"/>, for unpausing.</summary>
    Task ResumeAsync(Guid workloadId, CancellationToken cancellationToken);
    Task StopAsync(Guid workloadId, CancellationToken cancellationToken);

    event EventHandler<StatusChangedEvent> StatusChanged;
}
