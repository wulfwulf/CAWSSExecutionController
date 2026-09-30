using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Tests;

/// <summary>
/// MergeWindows/Evaluate are tested directly. Register()'s loop is driven by ManualTimeProvider.Advance(),
/// with a short real delay before each assertion so the loop's continuations can run.
/// </summary>
public sealed class ExecutionWindowSchedulerTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);

    private static ExecutionWindowScheduler CreateSut(
        IWorkloadExecutor executor, ManualTimeProvider timeProvider, FakeWorkloadProgressReader? progressReader = null) =>
        new(executor, timeProvider, progressReader ?? new FakeWorkloadProgressReader(),
            Options.Create(new ExecutionWindowSchedulerOptions { OverrunReportIntervalSeconds = 60 }),
            NullLogger<ExecutionWindowScheduler>.Instance);

    // ---- MergeWindows (pure) ----

    [Fact]
    public void MergeWindows_NonOverlappingWindows_StaySeparateAndSorted()
    {
        var later = new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3));
        var earlier = new ExecutionWindow(Epoch, Epoch.AddHours(1));

        var merged = ExecutionWindowScheduler.MergeWindows([later, earlier]);

        Assert.Equal([earlier, later], merged);
    }

    [Fact]
    public void MergeWindows_OverlappingWindows_MergeIntoOne()
    {
        var a = new ExecutionWindow(Epoch, Epoch.AddHours(2));
        var b = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(3));

        var merged = ExecutionWindowScheduler.MergeWindows([a, b]);

        Assert.Equal([new ExecutionWindow(Epoch, Epoch.AddHours(3))], merged);
    }

    [Fact]
    public void MergeWindows_AdjacentWindows_MergeIntoOne()
    {
        var a = new ExecutionWindow(Epoch, Epoch.AddHours(1));
        var b = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        var merged = ExecutionWindowScheduler.MergeWindows([a, b]);

        Assert.Equal([new ExecutionWindow(Epoch, Epoch.AddHours(2))], merged);
    }

    [Fact]
    public void MergeWindows_AWindowFullyContainedInAnother_CollapsesToTheOuterOne()
    {
        var outer = new ExecutionWindow(Epoch, Epoch.AddHours(4));
        var inner = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        var merged = ExecutionWindowScheduler.MergeWindows([inner, outer]);

        Assert.Equal([outer], merged);
    }

    // ---- Evaluate (pure) ----

    [Fact]
    public void Evaluate_BeforeTheOnlyWindow_ReturnsNotRunning_WithItsStartAsTheBoundary()
    {
        var window = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        var (shouldBeRunning, nextBoundary) = ExecutionWindowScheduler.Evaluate(Epoch, [window]);

        Assert.False(shouldBeRunning);
        Assert.Equal(window.StartUtc, nextBoundary);
    }

    [Fact]
    public void Evaluate_InsideAWindow_ReturnsRunning_WithItsEndAsTheBoundary()
    {
        var window = new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30));

        var (shouldBeRunning, nextBoundary) = ExecutionWindowScheduler.Evaluate(Epoch, [window]);

        Assert.True(shouldBeRunning);
        Assert.Equal(window.EndUtc, nextBoundary);
    }

    [Fact]
    public void Evaluate_AfterEveryWindow_ReturnsRunning_WithNoFurtherBoundary()
    {
        // Past its plan: left running.
        var window = new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1));

        var (shouldBeRunning, nextBoundary) = ExecutionWindowScheduler.Evaluate(Epoch, [window]);

        Assert.True(shouldBeRunning);
        Assert.Null(nextBoundary);
    }

    [Fact]
    public void Evaluate_WithNoWindowsAtAll_ReturnsRunning_WithNoFurtherBoundary()
    {
        var (shouldBeRunning, nextBoundary) = ExecutionWindowScheduler.Evaluate(Epoch, []);

        Assert.True(shouldBeRunning);
        Assert.Null(nextBoundary);
    }

    [Fact]
    public void Evaluate_BetweenTwoDisjointWindows_ReturnsNotRunning_WithTheNextWindowsStartAsTheBoundary()
    {
        var past = new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1));
        var future = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        var (shouldBeRunning, nextBoundary) = ExecutionWindowScheduler.Evaluate(Epoch, [past, future]);

        Assert.False(shouldBeRunning);
        Assert.Equal(future.StartUtc, nextBoundary);
    }

    // ---- Register()'s per-workload loop, driven by ManualTimeProvider.Advance() ----

    [Fact]
    public async Task Register_WhenNowIsOutsideTheFirstWindow_PausesTheJustStartedWorkloadImmediately()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();

        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        Assert.Equal([workloadId], executor.PauseCalls);
        Assert.Empty(executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_WhenNowIsInsideTheFirstWindow_LeavesTheWorkloadRunning()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();

        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30))]);
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.PauseCalls);
        Assert.Empty(executor.ResumeCalls);
    }

    [Fact]
    public async Task WhenAWindowStarts_APausedWorkloadIsResumed_WithoutAnyPriorPolling()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay); // paused immediately (before window)

        timeProvider.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleDelay);

        Assert.Equal([workloadId], executor.ResumeCalls);
    }

    [Fact]
    public async Task WhenANonFinalWindowEnds_ARunningWorkloadIsPaused()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId,
        [
            new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30)), // inside, running
            new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3)),
        ]);
        await Task.Delay(SettleDelay);

        timeProvider.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(SettleDelay);

        Assert.Equal([workloadId], executor.PauseCalls);
    }

    [Fact]
    public async Task WhenTheLastWindowEnds_AStillRunningWorkloadKeepsRunning_AndReportsItsProgressPeriodically()
    {
        // Keeps running after its last window ends.
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var progress = new FakeWorkloadProgressReader { Progress = 40m };
        var sut = CreateSut(executor, timeProvider, progress);
        var reports = new List<StatusChangedEvent>();
        sut.StatusReported += (_, e) => reports.Add(e);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30))]);
        await Task.Delay(SettleDelay);

        timeProvider.Advance(TimeSpan.FromMinutes(30)); // last window ends
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.PauseCalls);
        var first = Assert.Single(reports);
        Assert.Equal(workloadId, first.WorkloadId);
        Assert.Equal(StatusCode.Running, first.StatusCode);
        Assert.Equal(40m, first.ProgressPercent);
        Assert.Equal(Epoch.AddMinutes(30), first.TimestampUtc);

        progress.Progress = 55m;
        timeProvider.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(SettleDelay);

        Assert.Equal(2, reports.Count);
        Assert.Equal(55m, reports[1].ProgressPercent);
    }

    [Fact]
    public async Task Overrun_WithoutReportedProgress_StillReports_WithNullProgress()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider, new FakeWorkloadProgressReader { Progress = null });
        var reports = new List<StatusChangedEvent>();
        sut.StatusReported += (_, e) => reports.Add(e);

        sut.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1))]); // already past
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.PauseCalls);
        Assert.Null(Assert.Single(reports).ProgressPercent);
    }

    [Fact]
    public async Task Overrun_ReportsStop_OnceTheWorkloadCompletes()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var reports = new List<StatusChangedEvent>();
        sut.StatusReported += (_, e) => reports.Add(e);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, []);
        await Task.Delay(SettleDelay);
        Assert.Single(reports);

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", timeProvider.GetUtcNow()));
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(SettleDelay);

        Assert.Single(reports);
    }

    [Fact]
    public async Task Overrun_StopsReporting_OnceTheWorkloadIsPaused()
    {
        // E.g. an administrator's manual pause while the workload runs past its windows.
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var reports = new List<StatusChangedEvent>();
        sut.StatusReported += (_, e) => reports.Add(e);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, []);
        await Task.Delay(SettleDelay);

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Paused, "paused", timeProvider.GetUtcNow()));
        timeProvider.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(SettleDelay);

        Assert.Single(reports);
    }

    [Fact]
    public async Task Overrun_WhenReadingProgressFails_KeepsReportingAtTheNextInterval()
    {
        // R.2: a failed report must not end the loop.
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var progress = new FakeWorkloadProgressReader { Failure = new InvalidOperationException("db down"), Progress = 70m };
        var sut = CreateSut(executor, timeProvider, progress);
        var reports = new List<StatusChangedEvent>();
        sut.StatusReported += (_, e) => reports.Add(e);
        sut.Register(Guid.NewGuid(), []);
        await Task.Delay(SettleDelay);
        Assert.Empty(reports);

        progress.Failure = null;
        timeProvider.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(SettleDelay);

        Assert.Equal(70m, Assert.Single(reports).ProgressPercent);
    }

    [Fact]
    public async Task WhenAWorkloadReportsCompleted_ItsLoopStopsImmediately_SoItsOriginalBoundaryFiresNothing()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]); // paused, waiting for hour 1
        await Task.Delay(SettleDelay);

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", timeProvider.GetUtcNow()));
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromHours(1)); // would resume it if the loop were still running
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.ResumeCalls);
    }

    [Fact]
    public async Task WhenAWorkloadReportsFailed_ItsLoopStopsImmediately_SoItsOriginalBoundaryFiresNothing()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Failed, "boom", timeProvider.GetUtcNow()));
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.ResumeCalls);
    }

    [Fact]
    public async Task AWorkloadThatCompletedBeforeRegister_IsNeverPausedOrResumed()
    {
        // A container that exits at once reports Completed before the start endpoint calls Register.
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", Epoch));

        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleDelay);

        Assert.Empty(executor.PauseCalls);
        Assert.Empty(executor.ResumeCalls);
    }

    [Fact]
    public async Task RegisteringTheSameWorkloadTwice_KeepsTheFirstLoop_AndItsPausedStatus()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        ExecutionWindow[] windows = [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))];

        sut.Register(workloadId, windows); // paused, waiting for hour 1
        sut.Register(workloadId, windows);
        await Task.Delay(SettleDelay);
        timeProvider.Advance(TimeSpan.FromHours(1));
        await Task.Delay(SettleDelay);

        Assert.Equal([workloadId], executor.PauseCalls);
        Assert.Equal([workloadId], executor.ResumeCalls);
    }

    [Fact]
    public async Task MultipleWorkloads_AreScheduledIndependently()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var insideWindowWorkload = Guid.NewGuid();
        var outsideWindowWorkload = Guid.NewGuid();

        sut.Register(insideWindowWorkload, [new ExecutionWindow(Epoch.AddMinutes(-10), Epoch.AddMinutes(10))]);
        sut.Register(outsideWindowWorkload, [new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3))]);
        await Task.Delay(SettleDelay);

        Assert.Equal([outsideWindowWorkload], executor.PauseCalls);
        Assert.Empty(executor.ResumeCalls);

        timeProvider.Advance(TimeSpan.FromHours(2));
        await Task.Delay(SettleDelay);

        Assert.Equal([outsideWindowWorkload], executor.ResumeCalls);
    }

    [Fact]
    public async Task AnUnexpectedExecutorFailure_ForOneWorkload_DoesNotPreventTheOtherFromBeingScheduled()
    {
        var timeProvider = new ManualTimeProvider(Epoch);
        var throwingWorkload = Guid.NewGuid();
        var healthyWorkload = Guid.NewGuid();
        var executor = new ThrowingOnPauseWorkloadExecutor(throwingWorkload);
        var sut = CreateSut(executor, timeProvider);

        // R.2: one workload's executor throwing must not stop another workload's loop.
        sut.Register(throwingWorkload, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        sut.Register(healthyWorkload, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        Assert.Contains(throwingWorkload, executor.PauseCalls);
        Assert.Contains(healthyWorkload, executor.PauseCalls);
    }

    [Fact]
    public async Task StartAsync_ThenStopAsync_CompletesPromptly_EvenWithARegisteredWorkloadStillWaitingOnABoundary()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();

        await sut.StartAsync(CancellationToken.None);
        sut.Register(workloadId, [new ExecutionWindow(timeProvider.GetUtcNow().AddHours(1), timeProvider.GetUtcNow().AddHours(2))]);
        await Task.Delay(SettleDelay);

        // StopAsync returns promptly even while a loop sleeps on a long delay.
        var stopException = await Record.ExceptionAsync(
            () => sut.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token));

        Assert.Null(stopException);
        Assert.True(sut.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task StopAsync_DuringATransition_EndsTheLoop_EvenWhenTheNextBoundaryIsAlreadyDue()
    {
        var executor = new FakeWorkloadExecutor();
        var timeProvider = new ManualTimeProvider(Epoch);
        var sut = CreateSut(executor, timeProvider);
        var workloadId = Guid.NewGuid();
        await sut.StartAsync(CancellationToken.None);
        await sut.ExecuteTask!;

        // Shutdown lands while the pause is in flight, and by then the window has already started.
        executor.OnPause = _ =>
        {
            timeProvider.SetUtcNow(Epoch.AddHours(1));
            sut.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        };
        sut.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        Assert.Equal([workloadId], executor.PauseCalls);
        Assert.Empty(executor.ResumeCalls);
    }

    private sealed class ThrowingOnPauseWorkloadExecutor(Guid throwingWorkloadId) : IWorkloadExecutor
    {
        public List<Guid> PauseCalls { get; } = [];

#pragma warning disable CS0067 // required by IWorkloadExecutor; this fake never raises it
        public event EventHandler<StatusChangedEvent>? StatusChanged;
#pragma warning restore CS0067

        public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PauseAsync(Guid workloadId, CancellationToken ct)
        {
            PauseCalls.Add(workloadId);
            if (workloadId == throwingWorkloadId)
            {
                throw new InvalidOperationException("simulated Docker failure");
            }

            return Task.CompletedTask;
        }

        public Task ResumeAsync(Guid workloadId, CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync(Guid workloadId, CancellationToken ct) => Task.CompletedTask;
    }
}
