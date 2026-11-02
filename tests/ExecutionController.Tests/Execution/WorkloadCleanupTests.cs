using System.Net;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

/// <summary>
/// A finished workload's container is removed once its final status was delivered, and its output
/// volume and saved log are deleted RetentionDays after it finished. The Backend API's history is never
/// touched from here.
/// </summary>
public sealed class WorkloadCleanupTests : IDisposable
{
    private const string ContainerId = "container-1";
    private const string ContainerLog = "step 1/1 complete\n";
    private const string SecondContainerId = "container-2";
    private const string FailingContainerId = "container-failing";
    private const string RunningState = "running";
    private const string ExitedState = "exited";
    private const string DeadState = "dead";
    private const string UnsetDockerTimestamp = "0001-01-01T00:00:00Z";
    private const int RetentionDays = 7;
    private const int SweepIntervalMinutes = 60;
    private static readonly DateTimeOffset Now = new(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeContainerOperations _containers = new();
    private readonly FakeVolumeOperations _volumes = new();
    private readonly TemporaryWorkloadArchive _archive = new();
    private readonly StatusDelivery _statusDelivery = new();
    private readonly ManualTimeProvider _timeProvider = new(Now);

    public void Dispose() => _archive.Dispose();

    [Fact]
    public async Task CleanUpAsync_CompletedWorkload_SavesItsLog()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ContainerLog, await File.ReadAllTextAsync(_archive.LogPath(workloadId)));
    }

    [Fact]
    public async Task CleanUpAsync_CompletedWorkload_RemovesItsContainer()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], _containers.Removed);
    }

    /// <summary>R.3: the final status outlives the container, for a Backend API that missed it.</summary>
    [Fact]
    public async Task CleanUpAsync_FailedWorkload_RecordsItsFinalStatus()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        var finished = new StatusChangedEvent(workloadId, StatusCode.Failed, "Container exited with code 1", Now.AddMinutes(-5));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(finished, CancellationToken.None);

        // Assert
        Assert.Equal(
            new WorkloadRecord(workloadId, finished.TimestampUtc, StatusCode.Failed, finished.StatusText),
            await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None));
    }

    /// <summary>R.3: a final status reported again carries the peak memory it was first sent with.</summary>
    [Fact]
    public async Task CleanUpAsync_FinishedWithPeakMemory_RecordsIt()
    {
        // Arrange
        const int peakMemoryMb = 640;
        var workloadId = AddExitedContainer();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId) with { PeakMemoryMb = peakMemoryMb }, CancellationToken.None);

        // Assert
        Assert.Equal(peakMemoryMb, (await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None))!.PeakMemoryMb);
    }

    /// <summary>R.3: a final status reported again carries the CPU time and energy it was first sent with.</summary>
    [Fact]
    public async Task CleanUpAsync_FinishedWithEnergy_RecordsIt()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId) with { CpuSeconds = 120.5m, EnergyWh = 0.0833m }, CancellationToken.None);

        // Assert
        var record = await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None);
        Assert.Equal((120.5m, 0.0833m), (record!.CpuSeconds, record.EnergyWh));
    }

    /// <summary>The logs are only in the container, so it stays until they can be saved.</summary>
    [Fact]
    public async Task CleanUpAsync_LogCannotBeSaved_KeepsTheContainer()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        _containers.Logs.Clear();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId), CancellationToken.None);

        // Assert
        Assert.Empty(_containers.Removed);
        Assert.Null(await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None));
    }

    /// <summary>A final status reported again, e.g. for an adoption, doesn't overwrite the first record.</summary>
    [Fact]
    public async Task CleanUpAsync_AlreadyRecorded_KeepsTheFirstRecord()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var firstRecord = new WorkloadRecord(workloadId, Now.AddDays(-1), StatusCode.Completed, "Container exited on its own");
        await _archive.Archive.SaveRecordAsync(firstRecord, CancellationToken.None);
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(firstRecord, await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None));
    }

    /// <summary>E.g. a start that failed before Docker created a container.</summary>
    [Fact]
    public async Task CleanUpAsync_NoContainer_RecordsTheFinalStatus()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var cleanup = CreateCleanup();

        // Act
        await cleanup.CleanUpAsync(Finished(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Completed, (await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None))!.StatusCode);
    }

    [Fact]
    public async Task Delivered_CompletedStatus_RemovesTheContainer()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        using var cleanup = await StartCleanupAsync();

        // Act
        _statusDelivery.Report(Finished(workloadId));
        await WaitUntilAsync(() => _containers.Removed.Count > 0);

        // Assert
        Assert.Equal([ContainerId], _containers.Removed);
    }

    /// <summary>Only a final status triggers the cleanup; events are handled in delivery order.</summary>
    [Fact]
    public async Task Delivered_RunningStatus_KeepsTheContainer()
    {
        // Arrange
        var runningWorkloadId = AddExitedContainer();
        var finishedWorkloadId = AddExitedContainer(SecondContainerId);
        using var cleanup = await StartCleanupAsync();

        // Act
        _statusDelivery.Report(new StatusChangedEvent(runningWorkloadId, StatusCode.Running, "Container started", Now));
        _statusDelivery.Report(Finished(finishedWorkloadId));
        await WaitUntilAsync(() => _containers.Removed.Count > 0);

        // Assert
        Assert.Equal([SecondContainerId], _containers.Removed);
    }

    /// <summary>R.2: one workload's failed cleanup doesn't stop the next one's.</summary>
    [Fact]
    public async Task Delivered_CleanupOfOneWorkloadFails_StillCleansUpTheNext()
    {
        // Arrange
        var failingWorkloadId = AddExitedContainer(FailingContainerId);
        _containers.FailingRemovals.Add(FailingContainerId);
        var workloadId = AddExitedContainer();
        using var cleanup = await StartCleanupAsync();

        // Act
        _statusDelivery.Report(Finished(failingWorkloadId));
        _statusDelivery.Report(Finished(workloadId));
        await WaitUntilAsync(() => _containers.Removed.Count > 0);

        // Assert
        Assert.Equal([ContainerId], _containers.Removed);
    }

    [Fact]
    public async Task SweepAsync_FinishedLongerAgoThanTheRetention_DeletesTheVolumeContainerAndLog()
    {
        // Arrange
        var workloadId = AddExitedContainer();
        AddVolume(workloadId, createdAt: Now.AddDays(-10));
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-RetentionDays).AddMinutes(-1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
        Assert.Equal([ContainerId], _containers.Removed);
        Assert.False(File.Exists(_archive.LogPath(workloadId)));
    }

    /// <summary>The deadline counts from the final status, not from the volume's creation or a download.</summary>
    [Fact]
    public async Task SweepAsync_FinishedWithinTheRetention_KeepsTheVolume()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-10));
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-RetentionDays).AddMinutes(1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_volumes.Removed);
        Assert.True(File.Exists(_archive.LogPath(workloadId)));
    }

    /// <summary>The record goes with the volume: the Backend API answers 410 for a finished workload itself.</summary>
    [Fact]
    public async Task SweepAsync_Expired_DeletesTheRecord()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-10));
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-RetentionDays - 1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Null(await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None));
    }

    /// <summary>E.g. a workload whose start failed before its volume was created.</summary>
    [Fact]
    public async Task SweepAsync_RecordWithoutVolumeFinishedLongerAgoThanTheRetention_DeletesTheRecordAndLog()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-RetentionDays - 1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_archive.Archive.ListRecordedWorkloadIds());
        Assert.False(File.Exists(_archive.LogPath(workloadId)));
    }

    [Fact]
    public async Task SweepAsync_RecordWithoutVolumeFinishedWithinTheRetention_KeepsIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([workloadId], _archive.Archive.ListRecordedWorkloadIds());
    }

    /// <summary>A final status that was never delivered leaves the exited container until the deadline.</summary>
    [Fact]
    public async Task SweepAsync_NoRecordAndContainerExitedLongAgo_UsesTheContainersFinishTime()
    {
        // Arrange
        var workloadId = AddExitedContainer(finishedAt: Now.AddDays(-RetentionDays - 1));
        AddVolume(workloadId, createdAt: Now.AddDays(-1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], _containers.Removed);
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    [Fact]
    public async Task SweepAsync_NoRecordAndContainerExitedRecently_KeepsTheContainerAndVolume()
    {
        // Arrange
        var workloadId = AddExitedContainer(finishedAt: Now.AddDays(-1));
        AddVolume(workloadId, createdAt: Now.AddDays(-30));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_containers.Removed);
        Assert.Empty(_volumes.Removed);
    }

    /// <summary>A workload that runs longer than the retention period keeps its output.</summary>
    [Fact]
    public async Task SweepAsync_NoRecordAndContainerStillRunning_KeepsTheVolume()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        AddVolume(workloadId, createdAt: Now.AddDays(-30));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_volumes.Removed);
    }

    [Fact]
    public async Task SweepAsync_NoRecordAndExitedContainerWithoutFinishTime_UsesTheVolumesCreationTime()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = DeadState, FinishedAt = UnsetDockerTimestamp });
        AddVolume(workloadId, createdAt: Now.AddDays(-RetentionDays - 1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    /// <summary>E.g. a volume whose container creation failed.</summary>
    [Fact]
    public async Task SweepAsync_NoRecordAndNoContainer_UsesTheVolumesCreationTime()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-RetentionDays - 1));
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    [Fact]
    public async Task SweepAsync_VolumeLabelIsNotAWorkloadId_LeavesIt()
    {
        // Arrange
        const string volumeName = "not-a-workload";
        const string labelThatIsNotAWorkloadId = "abc";
        _volumes.Volumes[volumeName] = new VolumeResponse
        {
            Name = volumeName,
            CreatedAt = Now.AddDays(-30).ToString("O"),
            Labels = new Dictionary<string, string> { [WorkloadContainerLookup.WorkloadIdLabel] = labelThatIsNotAWorkloadId },
        };
        var cleanup = CreateCleanup();

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Empty(_volumes.Removed);
    }

    /// <summary>The record is already gone, so the next sweep finds the volume expired by its creation time.</summary>
    [Fact]
    public async Task SweepAsync_VolumeCouldNotBeRemoved_RemovesItAtTheNextSweep()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-30));
        await SaveLogAndRecordAsync(workloadId, finishedAt: Now.AddDays(-RetentionDays - 1));
        _volumes.RemoveFailure = new DockerApiException(HttpStatusCode.Conflict, "volume is in use");
        var cleanup = CreateCleanup();
        await cleanup.SweepAsync(CancellationToken.None);
        _volumes.RemoveFailure = null;

        // Act
        await cleanup.SweepAsync(CancellationToken.None);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    [Fact]
    public async Task ExecuteAsync_Started_SweepsAtOnce()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-30));

        // Act
        using var cleanup = await StartCleanupAsync();
        await WaitUntilAsync(() => _volumes.Removed.Count > 0);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    [Fact]
    public async Task ExecuteAsync_SweepIntervalPassed_SweepsAgain()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        AddVolume(workloadId, createdAt: Now.AddDays(-RetentionDays).AddMinutes(30));
        using var cleanup = await StartCleanupAsync();

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(SweepIntervalMinutes));
        await WaitUntilAsync(() => _volumes.Removed.Count > 0);

        // Assert
        Assert.Equal([WorkloadOutputVolume.NameFor(workloadId)], _volumes.Removed);
    }

    /// <summary>R.2: a failed sweep doesn't stop the cleanup of delivered workloads.</summary>
    [Fact]
    public async Task ExecuteAsync_SweepFails_StillCleansUpDeliveredWorkloads()
    {
        // Arrange
        _volumes.ListFailure = new DockerApiException(HttpStatusCode.InternalServerError, "daemon error");
        var workloadId = AddExitedContainer();
        using var cleanup = await StartCleanupAsync();

        // Act
        _statusDelivery.Report(Finished(workloadId));
        await WaitUntilAsync(() => _containers.Removed.Count > 0);

        // Assert
        Assert.Equal([ContainerId], _containers.Removed);
    }

    [Fact]
    public async Task StopAsync_Running_EndsWithoutAnError()
    {
        // Arrange
        using var cleanup = await StartCleanupAsync();

        // Act
        await cleanup.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(cleanup.ExecuteTask!.IsCompletedSuccessfully);
    }

    private WorkloadCleanup CreateCleanup() =>
        new(_statusDelivery, _containers, _volumes, _archive.Archive, _timeProvider,
            Options.Create(new WorkloadRetentionOptions { RetentionDays = RetentionDays, SweepIntervalMinutes = SweepIntervalMinutes }),
            NullLogger<WorkloadCleanup>.Instance);

    /// <summary>Starts the service and waits for its startup sweep, so it is running.</summary>
    private async Task<WorkloadCleanup> StartCleanupAsync()
    {
        var cleanup = CreateCleanup();
        await cleanup.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => _volumes.ListCalls > 0);
        return cleanup;
    }

    private Guid AddExitedContainer(string containerId = ContainerId, DateTimeOffset? finishedAt = null)
    {
        var workloadId = Guid.NewGuid();
        _containers.AddExisting(containerId, workloadId, new ContainerState
        {
            Status = ExitedState,
            FinishedAt = (finishedAt ?? Now.AddMinutes(-1)).ToString("O"),
        });
        _containers.Logs[containerId] = ContainerLog;
        return workloadId;
    }

    private void AddVolume(Guid workloadId, DateTimeOffset createdAt)
    {
        var name = WorkloadOutputVolume.NameFor(workloadId);
        _volumes.Volumes[name] = new VolumeResponse
        {
            Name = name,
            CreatedAt = createdAt.ToString("O"),
            Labels = new Dictionary<string, string> { [WorkloadContainerLookup.WorkloadIdLabel] = workloadId.ToString() },
        };
    }

    private async Task SaveLogAndRecordAsync(Guid workloadId, DateTimeOffset finishedAt)
    {
        await _archive.Archive.SaveLogAsync(
            workloadId, (destination, token) => destination.WriteAsync("log"u8.ToArray(), token).AsTask(), CancellationToken.None);
        await _archive.Archive.SaveRecordAsync(
            new WorkloadRecord(workloadId, finishedAt, StatusCode.Completed, StatusCode.Completed), CancellationToken.None);
    }

    private static StatusChangedEvent Finished(Guid workloadId) =>
        new(workloadId, StatusCode.Completed, StatusCode.Completed, Now);

    /// <summary>The service works on background tasks; waits up to <see cref="Timeout"/> for them.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }
}
