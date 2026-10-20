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
    private const string FallbackWarning = "sampling Docker's memory usage instead";
    private const string SampleFailedWarning = "Could not sample the memory";

    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(SampleIntervalSeconds);

    private readonly TemporaryCgroupHierarchy _cgroup = new();

    public void Dispose() => _cgroup.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakePeakMegabytes_MemoryPeakOfEitherCgroupDriver_ReturnsItInMegabytes(bool systemdDriver)
    {
        // Arrange
        const int peakMb = 700;
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemoryPeak(ContainerId, $"{peakMb * BytesPerMegabyte}\n", systemdDriver);
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(peakMb, peak);
    }

    /// <summary>A workload that used all of its RAM reports exactly its limit, never one MB less.</summary>
    [Fact]
    public async Task TakePeakMegabytes_PartialMegabyte_RoundsUp()
    {
        // Arrange
        const int wholeMegabytes = 511;
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemoryPeak(ContainerId, $"{wholeMegabytes * BytesPerMegabyte + 1}");
        var tracker = CreateTracker(new FakeContainerOperations());
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(wholeMegabytes + 1, peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_MemoryPeakGrewBetweenSamples_ReturnsTheLatest()
    {
        // Arrange
        const int firstPeakMb = 100;
        const int latestPeakMb = 400;
        var workloadId = Guid.NewGuid();
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        _cgroup.WriteMemoryPeak(ContainerId, $"{firstPeakMb * BytesPerMegabyte}");
        var tracker = CreateTracker(new FakeContainerOperations(), timeProvider);
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
        _cgroup.WriteMemoryPeak(ContainerId, $"{latestPeakMb * BytesPerMegabyte}");
        await TakeOneMoreSampleAndStopAsync(timeProvider, stopSampling, sampling);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(latestPeakMb, peak);
    }

    /// <summary>Docker's usage, unlike memory.peak, falls again when the workload frees memory.</summary>
    [Fact]
    public async Task TakePeakMegabytes_StatsUsageFellBetweenSamples_ReturnsTheHighestSample()
    {
        // Arrange
        const int highestUsageMb = 300;
        const int laterUsageMb = 100;
        var workloadId = Guid.NewGuid();
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var usagesMb = new Queue<int>([highestUsageMb, laterUsageMb]);
        var containers = new FakeContainerOperations { OnStats = _ => StatsWithUsage((ulong)(usagesMb.Dequeue() * BytesPerMegabyte)) };
        var tracker = CreateTracker(containers, timeProvider);
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
        await TakeOneMoreSampleAndStopAsync(timeProvider, stopSampling, sampling);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(highestUsageMb, peak);
    }

    /// <summary>E.g. no cgroup mount, or cgroup v1: the stats API's usage is the fallback.</summary>
    [Fact]
    public async Task TakePeakMegabytes_NoMemoryPeakFile_ReturnsDockerStatsUsage()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnStats = _ => StatsWithUsage(SampleMb * BytesPerMegabyte) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(SampleMb, peak);
    }

    [Fact]
    public async Task TakePeakMegabytes_UnparseableMemoryPeak_ReturnsDockerStatsUsage()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteMemoryPeak(ContainerId, string.Empty);
        var containers = new FakeContainerOperations { OnStats = _ => StatsWithUsage(SampleMb * BytesPerMegabyte) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(SampleMb, peak);
    }

    /// <summary>An exited container's stats have no memory usage.</summary>
    [Fact]
    public async Task TakePeakMegabytes_StatsWithoutUsage_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnStats = _ => new ContainerStatsResponse { MemoryStats = new() } };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Null(peak);
    }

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
        _cgroup.WriteMemoryPeak(ContainerId, $"{SampleMb * BytesPerMegabyte}");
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
        const int earlierUsageMb = 500;
        const int laterUsageMb = 200;
        var workloadId = Guid.NewGuid();
        var usagesMb = new Queue<int>([earlierUsageMb, laterUsageMb]);
        var containers = new FakeContainerOperations { OnStats = _ => StatsWithUsage((ulong)(usagesMb.Dequeue() * BytesPerMegabyte)) };
        var tracker = CreateTracker(containers);
        await SampleOnceAsync(tracker, workloadId, ContainerId);
        await SampleOnceAsync(tracker, workloadId, ContainerId);

        // Act
        var peak = tracker.TakePeakMegabytes(workloadId);

        // Assert
        Assert.Equal(earlierUsageMb, peak);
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
    public async Task SampleUntilCancelledAsync_NoMemoryPeakForTwoContainers_LogsTheFallbackOnce()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnStats = _ => StatsWithUsage(BytesPerMegabyte) };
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

    private static ContainerStatsResponse StatsWithUsage(ulong usageBytes) =>
        new() { MemoryStats = new() { Usage = usageBytes } };
}
