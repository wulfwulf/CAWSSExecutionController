using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Tests.Execution;

/// <summary>
/// MergeWindows/Evaluate are tested directly. Register()'s loop is driven by ManualTimeProvider.Advance(),
/// with a short real delay after each step so the loop's continuations can run.
/// </summary>
public sealed class ExecutionWindowSchedulerTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan OverrunReportInterval = TimeSpan.FromSeconds(60);
    private const int TransitionAttempts = 3;
    private static readonly TimeSpan TransitionRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TransitionRetryInterval = TimeSpan.FromSeconds(60);
    private const int AlwaysFailing = 1000;

    [Fact]
    public void MergeWindows_SeparateWindowsOutOfOrder_KeepsThemSeparateAndSorted()
    {
        // Arrange
        var later = new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3));
        var earlier = new ExecutionWindow(Epoch, Epoch.AddHours(1));

        // Act
        var merged = ExecutionWindowScheduler.MergeWindows([later, earlier]);

        // Assert
        Assert.Equal([earlier, later], merged);
    }

    [Theory]
    [InlineData(2, 1, 3)] // overlapping: 0-2 and 1-3
    [InlineData(1, 1, 2)] // adjacent: 0-1 and 1-2
    public void MergeWindows_OverlappingOrAdjacentWindows_MergesThemIntoOne(int firstEndHour, int secondStartHour, int secondEndHour)
    {
        // Arrange
        var first = new ExecutionWindow(Epoch, Epoch.AddHours(firstEndHour));
        var second = new ExecutionWindow(Epoch.AddHours(secondStartHour), Epoch.AddHours(secondEndHour));

        // Act
        var merged = ExecutionWindowScheduler.MergeWindows([first, second]);

        // Assert
        Assert.Equal([new ExecutionWindow(Epoch, Epoch.AddHours(secondEndHour))], merged);
    }

    [Fact]
    public void MergeWindows_WindowInsideAnother_KeepsOnlyTheOuterOne()
    {
        // Arrange
        var outer = new ExecutionWindow(Epoch, Epoch.AddHours(4));
        var inner = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        // Act
        var merged = ExecutionWindowScheduler.MergeWindows([inner, outer]);

        // Assert
        Assert.Equal([outer], merged);
    }

    [Fact]
    public void Evaluate_BeforeTheOnlyWindow_NotRunningUntilItsStart()
    {
        // Arrange
        var window = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        // Act
        var (shouldBeRunning, nextBoundaryUtc) = ExecutionWindowScheduler.Evaluate(Epoch, [window]);

        // Assert
        Assert.False(shouldBeRunning);
        Assert.Equal(window.StartUtc, nextBoundaryUtc);
    }

    [Fact]
    public void Evaluate_InsideAWindow_RunningUntilItsEnd()
    {
        // Arrange
        var window = new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30));

        // Act
        var (shouldBeRunning, nextBoundaryUtc) = ExecutionWindowScheduler.Evaluate(Epoch, [window]);

        // Assert
        Assert.True(shouldBeRunning);
        Assert.Equal(window.EndUtc, nextBoundaryUtc);
    }

    /// <summary>Past its plan, or without a plan, a workload is left running.</summary>
    [Theory]
    [MemberData(nameof(NoFurtherWindows))]
    public void Evaluate_NoWindowAhead_RunningWithNoFurtherBoundary(ExecutionWindow[] windows)
    {
        // Arrange
        var mergedWindows = windows;

        // Act
        var (shouldBeRunning, nextBoundaryUtc) = ExecutionWindowScheduler.Evaluate(Epoch, mergedWindows);

        // Assert
        Assert.True(shouldBeRunning);
        Assert.Null(nextBoundaryUtc);
    }

    public static TheoryData<ExecutionWindow[]> NoFurtherWindows() =>
        [[new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1))], []];

    [Fact]
    public void Evaluate_BetweenTwoWindows_NotRunningUntilTheNextStart()
    {
        // Arrange
        var past = new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1));
        var future = new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2));

        // Act
        var (shouldBeRunning, nextBoundaryUtc) = ExecutionWindowScheduler.Evaluate(Epoch, [past, future]);

        // Assert
        Assert.False(shouldBeRunning);
        Assert.Equal(future.StartUtc, nextBoundaryUtc);
    }

    [Fact]
    public async Task Register_BeforeTheFirstWindow_PausesTheWorkloadImmediately()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();

        // Act
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Equal([workloadId], sut.Executor.PauseCalls);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_InsideTheFirstWindow_LeavesTheWorkloadRunning()
    {
        // Arrange
        var sut = CreateSut();

        // Act
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Empty(sut.Executor.PauseCalls);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_WindowStarts_ResumesThePausedWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(1));

        // Assert
        Assert.Equal([workloadId], sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_NonFinalWindowEnds_PausesTheRunningWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId,
        [
            new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30)),
            new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3)),
        ]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromMinutes(30));

        // Assert
        Assert.Equal([workloadId], sut.Executor.PauseCalls);
    }

    [Fact]
    public async Task Register_LastWindowEnds_KeepsRunningAndReportsProgress()
    {
        // Arrange
        var sut = CreateSut(new FakeWorkloadProgressReader { Progress = 40m });
        var reports = RecordReports(sut.Scheduler);
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30))]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromMinutes(30));

        // Assert
        Assert.Empty(sut.Executor.PauseCalls);
        var report = Assert.Single(reports);
        Assert.Equal(workloadId, report.WorkloadId);
        Assert.Equal(StatusCode.Running, report.StatusCode);
        Assert.Equal(40m, report.ProgressPercent);
        Assert.Equal(Epoch.AddMinutes(30), report.TimestampUtc);
    }

    [Fact]
    public async Task Register_OverrunIntervalPasses_ReportsTheNewProgress()
    {
        // Arrange
        var progressReader = new FakeWorkloadProgressReader { Progress = 40m };
        var sut = CreateSut(progressReader);
        var reports = RecordReports(sut.Scheduler);
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddMinutes(-30), Epoch.AddMinutes(30))]);
        await Task.Delay(SettleDelay);
        await AdvanceAsync(sut.Clock, TimeSpan.FromMinutes(30));
        progressReader.Progress = 55m;

        // Act
        await AdvanceAsync(sut.Clock, OverrunReportInterval);

        // Assert
        Assert.Equal([40m, 55m], reports.Select(report => report.ProgressPercent));
    }

    [Fact]
    public async Task Register_OverrunWithoutProgress_ReportsNullProgress()
    {
        // Arrange
        var sut = CreateSut(new FakeWorkloadProgressReader { Progress = null });
        var reports = RecordReports(sut.Scheduler);

        // Act
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddHours(-2), Epoch.AddHours(-1))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Empty(sut.Executor.PauseCalls);
        Assert.Null(Assert.Single(reports).ProgressPercent);
    }

    [Fact]
    public async Task Register_OverrunningWorkloadCompletes_StopsReporting()
    {
        // Arrange
        var sut = CreateSut();
        var reports = RecordReports(sut.Scheduler);
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId, []);
        await Task.Delay(SettleDelay);
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", sut.Clock.GetUtcNow()));
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromMinutes(10));

        // Assert
        Assert.Single(reports);
    }

    /// <summary>E.g. an administrator's manual pause while the workload runs past its windows.</summary>
    [Fact]
    public async Task Register_OverrunningWorkloadPaused_StopsReporting()
    {
        // Arrange
        var sut = CreateSut();
        var reports = RecordReports(sut.Scheduler);
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId, []);
        await Task.Delay(SettleDelay);
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Paused, "paused", sut.Clock.GetUtcNow()));

        // Act
        await AdvanceAsync(sut.Clock, OverrunReportInterval);
        await AdvanceAsync(sut.Clock, OverrunReportInterval);

        // Assert
        Assert.Single(reports);
    }

    /// <summary>R.2: a failed report must not end the loop.</summary>
    [Fact]
    public async Task Register_ReadingProgressFailedOnce_ReportsAtTheNextInterval()
    {
        // Arrange
        var progressReader = new FakeWorkloadProgressReader { Failure = new InvalidOperationException("docker down"), Progress = 70m };
        var sut = CreateSut(progressReader);
        var reports = RecordReports(sut.Scheduler);
        sut.Scheduler.Register(Guid.NewGuid(), []);
        await Task.Delay(SettleDelay);
        progressReader.Failure = null;

        // Act
        await AdvanceAsync(sut.Clock, OverrunReportInterval);

        // Assert
        Assert.Equal(70m, Assert.Single(reports).ProgressPercent);
    }

    [Theory]
    [InlineData(StatusCode.Completed)]
    [InlineData(StatusCode.Failed)]
    public async Task Register_WorkloadEnds_ItsLaterBoundaryDoesNothing(string terminalStatusCode)
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, terminalStatusCode, "ended", sut.Clock.GetUtcNow()));
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(1));

        // Assert
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    /// <summary>A container that exits at once reports Completed before the start endpoint calls Register.</summary>
    [Fact]
    public async Task Register_WorkloadCompletedBeforehand_NeverPausesOrResumesIt()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", Epoch));

        // Act
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(1));

        // Assert
        Assert.Empty(sut.Executor.PauseCalls);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_SameWorkloadTwice_KeepsOneLoopAndItsPausedStatus()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        ExecutionWindow[] windows = [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))];

        // Act
        sut.Scheduler.Register(workloadId, windows);
        sut.Scheduler.Register(workloadId, windows);
        await Task.Delay(SettleDelay);
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(1));

        // Assert
        Assert.Equal([workloadId], sut.Executor.PauseCalls);
        Assert.Equal([workloadId], sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_TwoWorkloads_PausesOnlyTheOneOutsideItsWindow()
    {
        // Arrange
        var sut = CreateSut();
        var insideWindowWorkload = Guid.NewGuid();
        var outsideWindowWorkload = Guid.NewGuid();

        // Act
        sut.Scheduler.Register(insideWindowWorkload, [new ExecutionWindow(Epoch.AddMinutes(-10), Epoch.AddMinutes(10))]);
        sut.Scheduler.Register(outsideWindowWorkload, [new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Equal([outsideWindowWorkload], sut.Executor.PauseCalls);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_TwoWorkloadsAndOneWindowStarts_ResumesOnlyThatWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var outsideWindowWorkload = Guid.NewGuid();
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddMinutes(-10), Epoch.AddMinutes(10))]);
        sut.Scheduler.Register(outsideWindowWorkload, [new ExecutionWindow(Epoch.AddHours(2), Epoch.AddHours(3))]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(2));

        // Assert
        Assert.Equal([outsideWindowWorkload], sut.Executor.ResumeCalls);
    }

    /// <summary>R.2: one workload's executor throwing must not stop another workload's loop.</summary>
    [Fact]
    public async Task Register_ExecutorThrowsForOneWorkload_StillSchedulesTheOther()
    {
        // Arrange
        var throwingWorkload = Guid.NewGuid();
        var healthyWorkload = Guid.NewGuid();
        var executor = new ThrowingOnPauseWorkloadExecutor(throwingWorkload);
        var scheduler = CreateScheduler(executor, new ManualTimeProvider(Epoch), new FakeWorkloadProgressReader());

        // Act
        scheduler.Register(throwingWorkload, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        scheduler.Register(healthyWorkload, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Contains(throwingWorkload, executor.PauseCalls);
        Assert.Contains(healthyWorkload, executor.PauseCalls);
    }

    /// <summary>A container adopted as paused inside one of its windows is resumed straight away.</summary>
    [Fact]
    public async Task Register_AdoptedPausedInsideAWindow_ResumesTheWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Paused, "adopted", sut.Clock.GetUtcNow()));

        // Act
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(-1), Epoch.AddHours(1))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Equal([workloadId], sut.Executor.ResumeCalls);
    }

    /// <summary>R.1: a failed pause leaves the container running and is retried, never failed.</summary>
    [Fact]
    public async Task Register_PauseFailsOnce_PausesAfterTheRetryDelay()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Executor.FailingPauseCount = 1;
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryDelay);

        // Assert
        Assert.Equal([workloadId, workloadId], sut.Executor.PauseCalls);
    }

    [Fact]
    public async Task Register_PauseKeepsFailing_StopsAfterTheAttemptsOfOneSeries()
    {
        // Arrange
        var sut = CreateSut();
        sut.Executor.FailingPauseCount = AlwaysFailing;
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await FailFirstSeriesOfAttemptsAsync(sut.Clock);

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryInterval / 2);

        // Assert
        Assert.Equal(TransitionAttempts, sut.Executor.PauseCalls.Count);
    }

    /// <summary>P.1: the scheduler keeps converging the container to the state its windows ask for.</summary>
    [Fact]
    public async Task Register_PauseKeepsFailing_StartsAnotherSeriesAfterTheRetryInterval()
    {
        // Arrange
        var sut = CreateSut();
        sut.Executor.FailingPauseCount = AlwaysFailing;
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await FailFirstSeriesOfAttemptsAsync(sut.Clock);

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryInterval);

        // Assert
        Assert.Equal(TransitionAttempts + 1, sut.Executor.PauseCalls.Count);
    }

    /// <summary>The window starts before the next series is due, and the workload, never paused, already runs.</summary>
    [Fact]
    public async Task Register_PauseFailsUntilTheWindowStarts_LeavesTheWorkloadRunning()
    {
        // Arrange
        var sut = CreateSut();
        var windowStartUtc = Epoch.AddSeconds(20);
        sut.Executor.FailingPauseCount = AlwaysFailing;
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(windowStartUtc, Epoch.AddHours(2))]);
        await FailFirstSeriesOfAttemptsAsync(sut.Clock);

        // Act
        await AdvanceAsync(sut.Clock, windowStartUtc - sut.Clock.GetUtcNow());

        // Assert
        Assert.Equal(TransitionAttempts, sut.Executor.PauseCalls.Count);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    [Fact]
    public async Task Register_ResumeFailsWhenTheWindowStarts_ResumesAfterTheRetryDelay()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Executor.FailingResumeCount = 1;
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);
        await AdvanceAsync(sut.Clock, TimeSpan.FromHours(1));

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryDelay);

        // Assert
        Assert.Equal([workloadId, workloadId], sut.Executor.ResumeCalls);
    }

    /// <summary>Past its windows a workload must run; progress is reported once it does.</summary>
    [Fact]
    public async Task Register_ResumeFailsPastTheLastWindow_ResumesInTheNextSeriesAndReportsProgress()
    {
        // Arrange
        var sut = CreateSut();
        var reports = RecordReports(sut.Scheduler);
        var workloadId = Guid.NewGuid();
        sut.Executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Paused, "adopted", Epoch));
        sut.Executor.FailingResumeCount = TransitionAttempts;
        sut.Scheduler.Register(workloadId, []);
        await FailFirstSeriesOfAttemptsAsync(sut.Clock);

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryInterval);

        // Assert
        Assert.Equal(StatusCode.Running, Assert.Single(reports).StatusCode);
    }

    [Fact]
    public async Task Register_PauseFails_LogsTheFailedAttemptAsAWarning()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.Executor.FailingPauseCount = 1;

        // Act
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Assert
        var entry = Assert.Single(sut.LogRepository.WrittenEntries);
        Assert.Equal(workloadId.ToString(), entry.WorkloadId);
        Assert.Equal(LogSeverity.Warning, entry.Level);
        Assert.Contains($"attempt 1 of {TransitionAttempts}", entry.Message);
    }

    /// <summary>R.2: a CouchDB failure must not stop the retries.</summary>
    [Fact]
    public async Task Register_LoggingAFailedPauseFails_StillRetries()
    {
        // Arrange
        var sut = CreateSut();
        sut.LogRepository.Failure = new HttpRequestException("CouchDB unreachable");
        sut.Executor.FailingPauseCount = 1;
        sut.Scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Act
        await AdvanceAsync(sut.Clock, TransitionRetryDelay);

        // Assert
        Assert.Equal(2, sut.Executor.PauseCalls.Count);
    }

    /// <summary>StopAsync returns promptly even while a loop sleeps on a long delay.</summary>
    [Fact]
    public async Task StopAsync_WorkloadWaitingOnABoundary_CompletesPromptly()
    {
        // Arrange
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var scheduler = CreateScheduler(new FakeWorkloadExecutor(), clock, new FakeWorkloadProgressReader());
        await scheduler.StartAsync(CancellationToken.None);
        scheduler.Register(Guid.NewGuid(), [new ExecutionWindow(clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2))]);
        await Task.Delay(SettleDelay);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        var exception = await Record.ExceptionAsync(() => scheduler.StopAsync(timeout.Token));

        // Assert
        Assert.Null(exception);
        Assert.True(scheduler.ExecuteTask!.IsCompleted);
    }

    /// <summary>Shutdown lands while a pause is in flight, and by then the window has already started.</summary>
    [Fact]
    public async Task StopAsync_DuringATransitionWithTheNextBoundaryDue_EndsTheLoop()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        await sut.Scheduler.StartAsync(CancellationToken.None);
        await sut.Scheduler.ExecuteTask!;
        sut.Executor.OnPause = _ =>
        {
            sut.Clock.SetUtcNow(Epoch.AddHours(1));
            sut.Scheduler.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        };

        // Act
        sut.Scheduler.Register(workloadId, [new ExecutionWindow(Epoch.AddHours(1), Epoch.AddHours(2))]);
        await Task.Delay(SettleDelay);

        // Assert
        Assert.Equal([workloadId], sut.Executor.PauseCalls);
        Assert.Empty(sut.Executor.ResumeCalls);
    }

    private sealed record Sut(ExecutionWindowScheduler Scheduler, FakeWorkloadExecutor Executor, ManualTimeProvider Clock, FakeLogRepository LogRepository);

    private static Sut CreateSut(FakeWorkloadProgressReader? progressReader = null)
    {
        var executor = new FakeWorkloadExecutor();
        var clock = new ManualTimeProvider(Epoch);
        var logRepository = new FakeLogRepository();
        return new Sut(CreateScheduler(executor, clock, progressReader ?? new FakeWorkloadProgressReader(), logRepository), executor, clock, logRepository);
    }

    private static ExecutionWindowScheduler CreateScheduler(
        IWorkloadExecutor executor, ManualTimeProvider clock, FakeWorkloadProgressReader progressReader, FakeLogRepository? logRepository = null) =>
        new(executor, clock, progressReader, logRepository ?? new FakeLogRepository(),
            Options.Create(new ExecutionWindowSchedulerOptions
            {
                OverrunReportIntervalSeconds = (int)OverrunReportInterval.TotalSeconds,
                TransitionAttempts = TransitionAttempts,
                TransitionRetryDelaySeconds = (int)TransitionRetryDelay.TotalSeconds,
                TransitionRetryIntervalSeconds = (int)TransitionRetryInterval.TotalSeconds,
            }),
            NullLogger<ExecutionWindowScheduler>.Instance);

    /// <summary>Lets the first series of attempts run to its end: the first attempt fails at once, the
    /// others after the doubling retry delays.</summary>
    private static async Task FailFirstSeriesOfAttemptsAsync(ManualTimeProvider clock)
    {
        await Task.Delay(SettleDelay);
        await AdvanceAsync(clock, TransitionRetryDelay);
        await AdvanceAsync(clock, TransitionRetryDelay * 2);
    }

    private static List<StatusChangedEvent> RecordReports(ExecutionWindowScheduler scheduler)
    {
        var reports = new List<StatusChangedEvent>();
        scheduler.StatusReported += (_, statusChangedEvent) => reports.Add(statusChangedEvent);
        return reports;
    }

    /// <summary>Moves the clock forward, then lets the loops' continuations run.</summary>
    private static async Task AdvanceAsync(ManualTimeProvider clock, TimeSpan by)
    {
        clock.Advance(by);
        await Task.Delay(SettleDelay);
    }

    private sealed class ThrowingOnPauseWorkloadExecutor(Guid throwingWorkloadId) : IWorkloadExecutor
    {
        public List<Guid> PauseCalls { get; } = [];

#pragma warning disable CS0067 // required by IWorkloadExecutor; this fake never raises it
        public event EventHandler<StatusChangedEvent>? StatusChanged;
#pragma warning restore CS0067

        public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task PauseAsync(Guid workloadId, CancellationToken cancellationToken)
        {
            PauseCalls.Add(workloadId);
            return workloadId == throwingWorkloadId
                ? throw new InvalidOperationException("simulated Docker failure")
                : Task.CompletedTask;
        }

        public Task ResumeAsync(Guid workloadId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(Guid workloadId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
