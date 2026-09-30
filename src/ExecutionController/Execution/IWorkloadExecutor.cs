using Contracts;

namespace ExecutionController.Execution;

/// <summary>
/// Transport-independent orchestration boundary (CLAUDE.md §9). Implementations know nothing about
/// WebSockets; callers know nothing about Docker.
/// </summary>
public interface IWorkloadExecutor
{
    Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct);
    Task PauseAsync(Guid workloadId, CancellationToken ct);
    Task ResumeAsync(Guid workloadId, CancellationToken ct);
    Task StopAsync(Guid workloadId, CancellationToken ct);

    event EventHandler<StatusChangedEvent> StatusChanged;
}
