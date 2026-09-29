namespace ExecutionController.Tests.Fakes;

/// <summary>
/// TimeProvider with a settable clock. CreateTimer is implemented, so Task.Delay with this provider is
/// driven by Advance().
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

    /// <summary>Moves the clock forward and fires every due timer, in due-time order.</summary>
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
