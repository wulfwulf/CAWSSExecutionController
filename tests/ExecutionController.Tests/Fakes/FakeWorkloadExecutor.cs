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

    /// <summary>Runs inside ResumeAsync, after the call is recorded.</summary>
    public Action<Guid>? OnResume { get; set; }

    /// <summary>How many of the next PauseAsync calls throw, like a Docker failure.</summary>
    public int FailingPauseCount { get; set; }

    /// <summary>How many of the next ResumeAsync calls throw, like a Docker failure.</summary>
    public int FailingResumeCount { get; set; }

    public event EventHandler<StatusChangedEvent>? StatusChanged;

    public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken cancellationToken)
    {
        StartCalls.Add(command);
        return Task.FromResult(OnStart(command));
    }

    public Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken)
    {
        AdoptCalls.Add(command);
        return Task.FromResult(OnStart(command));
    }

    public Task PauseAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        PauseCalls.Add(workloadId);
        OnPause?.Invoke(workloadId);
        return FailingPauseCount-- > 0 ? throw new InvalidOperationException("simulated pause failure") : Task.CompletedTask;
    }

    public Task ResumeAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        ResumeCalls.Add(workloadId);
        OnResume?.Invoke(workloadId);
        return FailingResumeCount-- > 0 ? throw new InvalidOperationException("simulated resume failure") : Task.CompletedTask;
    }

    /// <summary>When set, StopAsync completes only with this task.</summary>
    public Task? StopGate { get; set; }

    public Task StopAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        StopCalls.Add(workloadId);
        return StopGate ?? Task.CompletedTask;
    }

    public void RaiseStatusChanged(StatusChangedEvent statusEvent) => StatusChanged?.Invoke(this, statusEvent);
}
