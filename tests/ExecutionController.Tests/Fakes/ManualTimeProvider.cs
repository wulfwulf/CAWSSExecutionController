namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Minimal controllable TimeProvider - no new NuGet package needed
/// (Microsoft.Extensions.TimeProvider.Testing) since this is the only member ExecutionWindowScheduler
/// actually depends on. Also implements CreateTimer so Task.Delay(TimeSpan, TimeProvider,
/// CancellationToken) - which ExecutionWindowScheduler's per-workload loop uses to sleep until the next
/// window boundary - is driven entirely by Advance() rather than real wall-clock time, making the
/// scheduler's timer-per-workload design deterministically testable.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _utcNow;
    private readonly List<FakeTimer> _timers = [];

    public ManualTimeProvider(DateTimeOffset start) => _utcNow = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    public void SetUtcNow(DateTimeOffset value)
    {
        lock (_gate)
        {
            _utcNow = value;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new FakeTimer(this, callback, state, _utcNow + dueTime);
            _timers.Add(timer);
            return timer;
        }
    }

    /// <summary>Moves the fake clock forward and synchronously fires every timer now due, in due-time
    /// order - lets a test drive ExecutionWindowScheduler's Task.Delay-based loops without waiting on
    /// real time.</summary>
    public void Advance(TimeSpan by)
    {
        List<FakeTimer> due;
        lock (_gate)
        {
            _utcNow += by;
            due = _timers.Where(t => t.DueUtc <= _utcNow).OrderBy(t => t.DueUtc).ToList();
            foreach (var timer in due)
            {
                _timers.Remove(timer);
            }
        }

        foreach (var timer in due)
        {
            timer.Callback?.Invoke(timer.State);
        }
    }

    private void Remove(FakeTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class FakeTimer(ManualTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueUtc) : ITimer
    {
        public TimerCallback? Callback { get; private set; } = callback;

        public object? State { get; } = state;

        public DateTimeOffset DueUtc { get; private set; } = dueUtc;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueUtc = owner.GetUtcNow() + dueTime;
            return true;
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
