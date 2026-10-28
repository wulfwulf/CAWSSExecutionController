using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

public sealed class WorkloadStarterTests
{
    private const long OneGigabyte = 1024L * 1024 * 1024;

    [Fact]
    public async Task StartAsync_EnoughDiskSpace_StartsTheWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var command = NewCommand();

        // Act
        var refusal = await sut.Starter.StartAsync(command, adoptOnly: false, CancellationToken.None);

        // Assert
        Assert.Null(refusal);
        Assert.Equal([command], sut.Executor.StartCalls);
    }

    /// <summary>R.2: no container is created once the output volumes' disk is nearly full.</summary>
    [Fact]
    public async Task StartAsync_TooLittleDiskSpace_RefusesWithoutStarting()
    {
        // Arrange
        var sut = CreateSut(freeDiskBytes: OneGigabyte);

        // Act
        var refusal = await sut.Starter.StartAsync(NewCommand(), adoptOnly: false, CancellationToken.None);

        // Assert
        Assert.False(refusal!.FreeSpaceUnknown);
        Assert.Empty(sut.Executor.StartCalls);
    }

    /// <summary>Adopting an existing container needs no new disk space, so it isn't refused.</summary>
    [Fact]
    public async Task StartAsync_AdoptOnlyWithTooLittleDiskSpace_Adopts()
    {
        // Arrange
        var sut = CreateSut(freeDiskBytes: OneGigabyte);
        var command = NewCommand();

        // Act
        var refusal = await sut.Starter.StartAsync(command, adoptOnly: true, CancellationToken.None);

        // Assert
        Assert.Null(refusal);
        Assert.Equal([command], sut.Executor.AdoptCalls);
        Assert.Empty(sut.Executor.StartCalls);
    }

    /// <summary>P.1: the windows go to the scheduler, which pauses a workload started outside them.</summary>
    [Fact]
    public async Task StartAsync_OutsideTheFirstWindow_SchedulerPausesTheWorkload()
    {
        // Arrange
        var sut = CreateSut();
        var command = NewCommand(startsInHours: 1);

        // Act
        await sut.Starter.StartAsync(command, adoptOnly: false, CancellationToken.None);
        await WaitUntilAsync(() => sut.Executor.PauseCalls.Count > 0);

        // Assert
        Assert.Equal([command.WorkloadId], sut.Executor.PauseCalls);
    }

    /// <summary>A start that produced no container isn't registered, so it is never paused or resumed.</summary>
    [Fact]
    public async Task StartAsync_NoContainer_DoesNotRegisterWithTheScheduler()
    {
        // Arrange
        var sut = CreateSut();
        sut.Executor.OnStart = command => new ExecutionHandle(command.WorkloadId, string.Empty);
        var command = NewCommand(startsInHours: 1);

        // Act
        await sut.Starter.StartAsync(command, adoptOnly: false, CancellationToken.None);

        // Assert
        Assert.False(sut.Scheduler.IsRegistered(command.WorkloadId));
    }

    private sealed record Sut(WorkloadStarter Starter, FakeWorkloadExecutor Executor, ExecutionWindowScheduler Scheduler);

    private static Sut CreateSut(long freeDiskBytes = long.MaxValue)
    {
        var executor = new FakeWorkloadExecutor();
        var scheduler = new ExecutionWindowScheduler(executor, TimeProvider.System, new FakeWorkloadProgressReader(),
            Options.Create(new ExecutionWindowSchedulerOptions()), NullLogger<ExecutionWindowScheduler>.Instance);
        var diskSpaceGuard = new DiskSpaceGuard(
            Options.Create(new DiskSpaceGuardOptions { ReadRetryDelayMilliseconds = 0 }), NullLogger<DiskSpaceGuard>.Instance, _ => freeDiskBytes);
        return new Sut(new WorkloadStarter(executor, scheduler, diskSpaceGuard), executor, scheduler);
    }

    private static StartCommand NewCommand(int startsInHours = 0) => new(
        Guid.NewGuid(), "example/workload:latest", VCpu: 0.5m, RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow.AddHours(startsInHours), DateTimeOffset.UtcNow.AddHours(startsInHours + 1))]);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
