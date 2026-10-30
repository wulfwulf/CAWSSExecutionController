using System.Threading.Channels;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// Frees what finished workloads hold on the execution node, never the Backend API's history:
/// - Once a workload's completed/failed status has reached the Backend API (<see cref="StatusDelivery"/>),
///   its container's log is saved to the <see cref="WorkloadArchive"/>, its <see cref="WorkloadRecord"/> is
///   written, and the container is removed. If the log can't be saved, the container is kept.
/// - At startup and then every <see cref="WorkloadRetentionOptions.SweepIntervalMinutes"/>, output volumes
///   whose workload finished more than <see cref="WorkloadRetentionOptions.RetentionDays"/> ago are
///   deleted with the workload's remaining containers, record and saved log, so nothing of it is left. A
///   container whose final status was never delivered is left until then, so it can still be adopted and
///   reported.
/// Failures are logged and retried by the next event or sweep (R.2).
/// </summary>
public sealed class WorkloadCleanup : BackgroundService
{
    private readonly IContainerOperations _containers;
    private readonly IVolumeOperations _volumes;
    private readonly WorkloadArchive _archive;
    private readonly TimeProvider _timeProvider;
    private readonly WorkloadRetentionOptions _options;
    private readonly ILogger<WorkloadCleanup> _logger;
    private readonly Channel<StatusChangedEvent> _finished = Channel.CreateUnbounded<StatusChangedEvent>();

    public WorkloadCleanup(
        StatusDelivery statusDelivery,
        IContainerOperations containers,
        IVolumeOperations volumes,
        WorkloadArchive archive,
        TimeProvider timeProvider,
        IOptions<WorkloadRetentionOptions> options,
        ILogger<WorkloadCleanup> logger)
    {
        _containers = containers;
        _volumes = volumes;
        _archive = archive;
        _timeProvider = timeProvider;
        _options = options.Value;
        _logger = logger;
        statusDelivery.Delivered += OnDelivered;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var sweepTimer = new PeriodicTimer(TimeSpan.FromMinutes(_options.SweepIntervalMinutes), _timeProvider);
        // Ends both loops when the host shuts down.
        using var shutdown = stoppingToken.Register(() =>
        {
            _finished.Writer.TryComplete();
            sweepTimer.Dispose();
        });

        await Task.WhenAll(CleanUpFinishedAsync(stoppingToken), SweepPeriodicallyAsync(sweepTimer, stoppingToken));
    }

    private void OnDelivered(object? sender, StatusChangedEvent statusChangedEvent)
    {
        if (statusChangedEvent.StatusCode is StatusCode.Completed or StatusCode.Failed)
        {
            _finished.Writer.TryWrite(statusChangedEvent);
        }
    }

    private async Task CleanUpFinishedAsync(CancellationToken stoppingToken)
    {
        await foreach (var finished in _finished.Reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                await CleanUpAsync(finished, stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Cleaning up finished workload {WorkloadId} failed", finished.WorkloadId);
            }
        }
    }

    private async Task SweepPeriodicallyAsync(PeriodicTimer sweepTimer, CancellationToken stoppingToken)
    {
        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Sweeping expired output volumes failed");
            }
        }
        while (await sweepTimer.WaitForNextTickAsync(CancellationToken.None));
    }

    /// <summary>Saves the finished workload's container log, records its final status and removes the
    /// container. Does nothing if the workload already has a record, e.g. for a status reported again.</summary>
    internal async Task CleanUpAsync(StatusChangedEvent finished, CancellationToken cancellationToken)
    {
        var workloadId = finished.WorkloadId;
        if (await _archive.FindRecordAsync(workloadId, cancellationToken) is not null)
        {
            return;
        }

        var containerId = await _containers.FindNewestWorkloadContainerIdAsync(workloadId, cancellationToken);
        if (containerId is not null)
        {
            try
            {
                await _archive.SaveLogAsync(
                    workloadId,
                    (destination, token) => DockerWorkloadOutputStore.CopyContainerLogsAsync(_containers, containerId, destination, token),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Could not save the log of workload {WorkloadId}; keeping its container", workloadId);
                return;
            }
        }

        await _archive.SaveRecordAsync(
            new WorkloadRecord(
                workloadId, finished.TimestampUtc, finished.StatusCode, finished.StatusText, finished.PeakMemoryMb, finished.CpuSeconds, finished.EnergyWh),
            cancellationToken);

        if (containerId is not null)
        {
            await _containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true }, cancellationToken);
            _logger.LogInformation("Removed container {ContainerId} of finished workload {WorkloadId}", containerId, workloadId);
        }
    }

    /// <summary>Deletes the output volume, record and saved log of every workload that finished at least
    /// RetentionDays ago, including records whose workload never got a volume.</summary>
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        var outputVolumes = await _volumes.ListAsync(new VolumesListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [WorkloadContainerLookup.WorkloadIdLabel] = true },
            },
        }, cancellationToken);

        var volumesByWorkload = new Dictionary<Guid, VolumeResponse>();
        foreach (var volume in outputVolumes.Volumes ?? [])
        {
            if (Guid.TryParse(volume.Labels?[WorkloadContainerLookup.WorkloadIdLabel], out var workloadId))
            {
                volumesByWorkload[workloadId] = volume;
            }
        }

        foreach (var workloadId in volumesByWorkload.Keys.Union(_archive.ListRecordedWorkloadIds()))
        {
            try
            {
                await DeleteIfExpiredAsync(workloadId, volumesByWorkload.GetValueOrDefault(workloadId), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // R.2: one workload whose output can't be deleted doesn't stop the others.
                _logger.LogError(exception, "Deleting the output of workload {WorkloadId} failed", workloadId);
            }
        }
    }

    private async Task DeleteIfExpiredAsync(Guid workloadId, VolumeResponse? volume, CancellationToken cancellationToken)
    {
        var record = await _archive.FindRecordAsync(workloadId, cancellationToken);
        var finishedAt = record?.FinishedAtUtc
            ?? (volume is null ? null : await FindFinishTimeInDockerAsync(workloadId, volume, cancellationToken));
        if (finishedAt is null || _timeProvider.GetUtcNow() - finishedAt.Value < TimeSpan.FromDays(_options.RetentionDays))
        {
            return;
        }

        foreach (var containerId in await _containers.FindWorkloadContainerIdsAsync(workloadId, cancellationToken))
        {
            await _containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters { Force = true }, cancellationToken);
        }

        // Before the volume: if removing it fails, the next sweep finds it expired by its creation time.
        _archive.Delete(workloadId);
        if (volume is not null)
        {
            await _volumes.RemoveAsync(volume.Name, force: false, cancellationToken);
        }

        _logger.LogInformation("Deleted the output of workload {WorkloadId}, which finished at {FinishedAt}", workloadId, finishedAt);
    }

    /// <summary>When the newest container exited, or the volume's creation time if there is no container;
    /// null while a container hasn't exited.</summary>
    private async Task<DateTimeOffset?> FindFinishTimeInDockerAsync(Guid workloadId, VolumeResponse volume, CancellationToken cancellationToken)
    {
        var containerId = await _containers.FindNewestWorkloadContainerIdAsync(workloadId, cancellationToken);
        if (containerId is null)
        {
            return DockerTimestamp.Parse(volume.CreatedAt);
        }

        var state = (await _containers.InspectContainerAsync(containerId, cancellationToken)).State;
        return state?.Status is "exited" or "dead" ? DockerTimestamp.Parse(state.FinishedAt) ?? DockerTimestamp.Parse(volume.CreatedAt) : null;
    }
}
