using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

public sealed class PeakMemoryTrackerTests : IDisposable
{
    private const string ContainerId = "container-1";
    private const string OtherContainerId = "container-2";
    private const int SampleIntervalSeconds = 10;
    private const long BytesPerMegabyte = 1024 * 1024;
    private const int SampleMb = 250;
    private const int UsageMb = 900;
    private const int InactiveFileMb = 200;
    private const int WorkingSetMb = UsageMb - InactiveFileMb;
    private const string InactiveFileStat = "inactive_file";
    private const string CgroupV1InactiveFileStat = "total_inactive_file";
    private const string FallbackWarning = "sampling Docker's stats instead";
    private const string SampleFailedWarning = "Could not sample the memory";

    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(SampleIntervalSeconds);

    private readonly TemporaryCgroupHierarchy _cgroup = new();

    public void Dispose() => _cgroup.Dispose();

    /// <summary>The working set leaves out the inactive file cache, which the kernel reclaims first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakePeakMegabytes_CgroupOfEitherDriver_ReturnsTheWorkingSetInMegabytes(bool systemdDriver)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemory(ContainerId, UsageMb * BytesPerMegabyte, InactiveFileMb * BytesPerMegabyte, systemdDriver);
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(WorkingSetMb, peak);
    }

    /// <summary>A workload that used all of its RAM reports exactly its limit, never one MB less.</summary>
    [Fact]
    public async Task TakePeakMegabytes_PartialMegabyte_RoundsUp()
    {
        // Arrange
        const int wholeMegabytes = 511;
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemory(ContainerId, wholeMegabytes * BytesPerMegabyte + 1, inactiveFileBytes: 0);
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(wholeMegabytes + 1, peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_MemoryStatWithoutInactiveFile_ReturnsAllOfMemoryCurrent()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemoryFiles(ContainerId, $"{UsageMb * BytesPerMegabyte}\n", "anon 0\n");
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(UsageMb, peak);
    }

    /// <summary>The working set is clamped at zero, so it never counts as a sample.</summary>
    [Fact]
    public async Task TakePeakMegabytes_InactiveFileAboveMemoryCurrent_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemory(ContainerId, InactiveFileMb * BytesPerMegabyte, UsageMb * BytesPerMegabyte);
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Null(peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_WorkingSetGrewBetweenSamples_ReturnsTheLatest()
    {
        // Arrange
        const int firstWorkingSetMb = 100;
        const int latestWorkingSetMb = 400;
        var workloadId = Guid.NewGuid();
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _cgroup.WriteMemory(ContainerId, firstWorkingSetMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var tracker = CreateTracker(new FakeContainerOperations(), timeProvider);
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
        _cgroup.WriteMemory(ContainerId, latestWorkingSetMb * BytesPerMegabyte, inactiveFileBytes: 0);
        await TakeOneMoreSampleAndStopAsync(timeProvider, stopSampling, sampling);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(latestWorkingSetMb, peak);
    }

    /// <summary>The working set falls again when the workload frees memory.</summary>
    [Fact]
    public async Task TakePeakMegabytes_WorkingSetFellBetweenSamples_ReturnsTheHighestSample()
    {
        // Arrange
        const int highestWorkingSetMb = 300;
        const int laterWorkingSetMb = 100;
        var workloadId = Guid.NewGuid();
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _cgroup.WriteMemory(ContainerId, highestWorkingSetMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var tracker = CreateTracker(new FakeContainerOperations(), timeProvider);
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
        _cgroup.WriteMemory(ContainerId, laterWorkingSetMb * BytesPerMegabyte, inactiveFileBytes: 0);
        await TakeOneMoreSampleAndStopAsync(timeProvider, stopSampling, sampling);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(highestWorkingSetMb, peak);
    }

    /// <summary>E.g. no cgroup mount, or cgroup v1: Docker's stats are the fallback, with the same definition.</summary>
    [Theory]
    [InlineData(InactiveFileStat)]
    [InlineData(CgroupV1InactiveFileStat)]
    public async Task TakePeakMegabytes_NoCgroupFiles_ReturnsTheWorkingSetFromDockerStats(string inactiveFileStat)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnStats = _ => StatsWith(UsageMb * BytesPerMegabyte, new Dictionary<string, ulong> { [inactiveFileStat] = InactiveFileMb * BytesPerMegabyte }),
        };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(WorkingSetMb, peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_DockerStatsWithoutInactiveFile_ReturnsTheirWholeUsage()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnStats = _ => StatsWith(SampleMb * BytesPerMegabyte, stats: null) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(SampleMb, peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_UnparseableMemoryCurrent_ReturnsTheWorkingSetFromDockerStats()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemoryFiles(ContainerId, string.Empty, string.Empty);
        var containers = new FakeContainerOperations { OnStats = _ => StatsWith(SampleMb * BytesPerMegabyte, stats: null) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(SampleMb, peak);
    }

    /// <summary>An exited container's stats have no memory usage.</summary>
    [Theory]
    [MemberData(nameof(StatsWithoutUsage))]
    public async Task TakePeakMegabytes_DockerStatsWithoutUsage_ReturnsNull(ContainerStatsResponse stats)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnStats = _ => stats };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Null(peak);
    }

    public static TheoryData<ContainerStatsResponse> StatsWithoutUsage() => [new() { MemoryStats = new() }, new()];

    [Fact]
    public async Task TakePeakMegabytes_NoSampleSucceeded_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Null(peak);
    }

    [Fact]
    public void TakePeakMegabytes_WorkloadNeverSampled_ReturnsNull()
    {
        // Arrange
        var tracker = CreateTracker(new FakeContainerOperations());

        // Act
        var peak = tracker.TakePeakMegabytes(Guid.NewGuid());

        // Assert
        Assert.Null(peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_AlreadyTaken_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemory(ContainerId, SampleMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);
        tracker.TakePeakMegabytes(workloadId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Null(peak);
    }

    /// <summary>A container adopted after its watcher ended keeps the peak sampled before.</summary>
    [Fact]
    public async Task TakePeakMegabytes_SampledAgainWithALowerValue_KeepsTheEarlierPeak()
    {
        // Arrange
        const int earlierWorkingSetMb = 500;
        const int laterWorkingSetMb = 200;
        var workloadId = Guid.NewGuid();
        var workingSetsMb = new Queue<int>([earlierWorkingSetMb, laterWorkingSetMb]);
        var containers = new FakeContainerOperations { OnStats = _ => StatsWith((ulong)(workingSetsMb.Dequeue() * BytesPerMegabyte), stats: null) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(earlierWorkingSetMb, peak);
    }

    [Fact]
    public async Task SampleUntilCancelledAsync_Cancelled_CompletesWithoutThrowing()
    {
        // Arrange
        var tracker = CreateTracker(new FakeContainerOperations());
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(Guid.NewGuid(), ContainerId, stopSampling.Token);

        // Act
        await stopSampling.CancelAsync();

        // Assert
        Assert.Null(await Record.ExceptionAsync(() => sampling));
    }

    /// <summary>A missing cgroup mount is a configuration problem, so it is logged, but only once.</summary>
    [Fact]
    public async Task SampleUntilCancelledAsync_NoCgroupFilesForTwoContainers_LogsTheFallbackOnce()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnStats = _ => StatsWith(BytesPerMegabyte, stats: null) };
        var logger = new CapturingLogger<PeakMemoryTracker>();
        var tracker = CreateTracker(containers, logger: logger);

        // Act
        await SampleOnceAsync(tracker, Guid.NewGuid(), ContainerId);
        await SampleOnceAsync(tracker, Guid.NewGuid(), OtherContainerId);

        // Assert
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(FallbackWarning));
    }

    [Fact]
    public async Task SampleUntilCancelledAsync_NoSampleSucceeds_LogsAWarning()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var logger = new CapturingLogger<PeakMemoryTracker>();
        var tracker = CreateTracker(new FakeContainerOperations(), logger: logger);

        // Act
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Assert
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains(SampleFailedWarning) && entry.Message.Contains(workloadId.ToString()));
    }

    private PeakMemoryTracker CreateTracker(
        FakeContainerOperations containers, TimeProvider? timeProvider = null, ILogger<PeakMemoryTracker>? logger = null) =>
        new(containers,
            timeProvider ?? TimeProvider.System,
            Options.Create(new PeakMemoryTrackerOptions { CgroupPath = _cgroup.CgroupPath, SampleIntervalSeconds = SampleIntervalSeconds }),
            logger ?? NullLogger<PeakMemoryTracker>.Instance);

    /// <summary>Takes the first sample, which happens at once, and stops.</summary>
    private static async Task SampleOnceAsync(PeakMemoryTracker tracker, Guid workloadId, string containerId)
    {
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, containerId, stopSampling.Token);
        await stopSampling.CancelAsync();
        await sampling;
    }

    /// <summary>Ends the interval, so the sampler takes its next sample before it sees the cancellation.</summary>
    private static async Task TakeOneMoreSampleAndStopAsync(ManualTimeProvider timeProvider, CancellationTokenSource stopSampling, Task sampling)
    {
        timeProvider.Advance(SampleInterval);
        await stopSampling.CancelAsync();
        await sampling;
    }

    private static ContainerStatsResponse StatsWith(ulong usageBytes, IDictionary<string, ulong>? stats) =>
        new() { MemoryStats = new() { Usage = usageBytes, Stats = stats } };
}
