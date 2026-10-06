using Contracts;
using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Fake IWorkloadExecutor that records calls and can raise StatusChanged.
/// </summary>
public sealed class FakeWorkloadExecutor : IWorkloadExecutor
{
    public List<StartCommand> StartCalls { get; } = [];
    public List<StartCommand> AdoptCalls { get; } = [];
    public List<Guid> PauseCalls { get; } = [];
    public List<Guid> ResumeCalls { get; } = [];
    public List<Guid> StopCalls { get; } = [];

    public Func<StartCommand, ExecutionHandle> OnStart { get; set; } =
        command => new ExecutionHandle(command.WorkloadId, "container-" + command.WorkloadId);

    /// <summary>Runs inside PauseAsync, after the call is recorded.</summary>
    public Action<Guid>? OnPause { get; set; }

    public event EventHandler<StatusChangedEvent>? StatusChanged;

    public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct)
    {
        StartCalls.Add(command);
        return Task.FromResult(OnStart(command));
    }

    public Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken)
    {
        AdoptCalls.Add(command);
        return Task.FromResult(OnStart(command));
    }

    public Task PauseAsync(Guid workloadId, CancellationToken ct)
    {
        PauseCalls.Add(workloadId);
        OnPause?.Invoke(workloadId);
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
