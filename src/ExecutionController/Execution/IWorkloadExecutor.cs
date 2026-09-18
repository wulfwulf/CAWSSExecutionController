using Contracts;

namespace ExecutionController.Execution;

/// <summary>
/// Transport-independent orchestration boundary (CLAUDE.md §9 mitigation). Nothing behind this
/// interface may know about WebSockets; nothing in front of it (the transport adapter) may know
/// about Docker. Signature is fixed by docs/architecture/execution-controller-component-design.md.
/// </summary>
public interface IWorkloadExecutor
{
    Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct);
    Task PauseAsync(Guid workloadId, CancellationToken ct);
    Task ResumeAsync(Guid workloadId, CancellationToken ct);
    Task StopAsync(Guid workloadId, CancellationToken ct);

    event EventHandler<StatusChangedEvent> StatusChanged;
}
