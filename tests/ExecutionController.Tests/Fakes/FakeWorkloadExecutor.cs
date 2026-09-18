using Contracts;
using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Hand-written fake IWorkloadExecutor - the transport-independent boundary from CLAUDE.md §9. Used by
/// both the Api tests (to verify ExecutionEndpoints calls straight through, no business logic) and the
/// Transport tests (to verify the WebSocket adapter only translates StatusChanged events, with zero
/// Docker knowledge).
/// </summary>
public sealed class FakeWorkloadExecutor : IWorkloadExecutor
{
    public List<StartCommand> StartCalls { get; } = [];
    public List<Guid> PauseCalls { get; } = [];
    public List<Guid> ResumeCalls { get; } = [];
    public List<Guid> StopCalls { get; } = [];

    public Func<StartCommand, ExecutionHandle> OnStart { get; set; } =
        command => new ExecutionHandle(command.WorkloadId, "container-" + command.WorkloadId);

    public event EventHandler<StatusChangedEvent>? StatusChanged;

    public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct)
    {
        StartCalls.Add(command);
        return Task.FromResult(OnStart(command));
    }

    public Task PauseAsync(Guid workloadId, CancellationToken ct)
    {
        PauseCalls.Add(workloadId);
        return Task.CompletedTask;
    }

    public Task ResumeAsync(Guid workloadId, CancellationToken ct)
    {
        ResumeCalls.Add(workloadId);
        return Task.CompletedTask;
    }

    public Task StopAsync(Guid workloadId, CancellationToken ct)
    {
        StopCalls.Add(workloadId);
        return Task.CompletedTask;
    }

    public void RaiseStatusChanged(StatusChangedEvent e) => StatusChanged?.Invoke(this, e);
}
