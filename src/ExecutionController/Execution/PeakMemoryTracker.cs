using System.Collections.Concurrent;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>
/// Samples the working set of workload containers while they run or are paused, and keeps the highest
/// sample per workload until its final status is reported. The working set is the memory in use minus the
/// inactive file cache, which the kernel reclaims before it kills a container; <c>docker stats</c> shows
/// the same. Unlike <c>memory.peak</c>, it doesn't count the cache of files a workload writes, but spikes
/// between samples are missed. A sample is read from the container's cgroup on the host
/// (<c>memory.current</c> and <c>memory.stat</c>), or from Docker's stats API where that can't be read
/// (cgroup v1, no <see cref="PeakMemoryTrackerOptions.CgroupPath"/> mount). A failed sample is skipped and
/// never affects the workload (R.2).
/// </summary>
public sealed class PeakMemoryTracker(
    IContainerOperations containers,
    TimeProvider timeProvider,
    IOptions<PeakMemoryTrackerOptions> options,
    ILogger<PeakMemoryTracker> logger)
{
    private const long BytesPerMegabyte = 1024 * 1024;
    private const string InactiveFileStat = "inactive_file";

    // What Docker's stats call inactive_file on cgroup v1.
    private const string CgroupV1InactiveFileStat = "total_inactive_file";

    private readonly string _cgroupPath = options.Value.CgroupPath;
    private readonly TimeSpan _sampleInterval = TimeSpan.FromSeconds(options.Value.SampleIntervalSeconds);
    private readonly ConcurrentDictionary<Guid, PeakBytes> _peaksByWorkload = new();
    private int _statsFallbackLogged;

    /// <summary>Samples the container now and then every SampleIntervalSeconds until cancelled. Never throws.</summary>
    public async Task SampleUntilCancelledAsync(Guid workloadId, string containerId, CancellationToken cancellationToken)
    {
        // Kept across samplers, so an adopted or restarted container adds to the same peak.
        var peak = _peaksByWorkload.GetOrAdd(workloadId, _ => new PeakBytes());
        var failureLogged = false;
        try
        {
            while (true)
            {
                if (await SampleBytesAsync(containerId, cancellationToken) is { } bytes)
                {
                    peak.Raise(bytes);
                }
                else if (!failureLogged)
                {
                    logger.LogWarning("Could not sample the memory of container {ContainerId} of workload {WorkloadId}", containerId, workloadId);
                    failureLogged = true;
                }

                await Task.Delay(_sampleInterval, timeProvider, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // The container exited or its final status was reported.
        }
    }

    /// <summary>Forgets the workload's peak.</summary>
    /// <returns>Its highest sample in MB, rounded up, or null if none succeeded.</returns>
    public int? TakePeakMegabytes(Guid workloadId) =>
        _peaksByWorkload.TryRemove(workloadId, out var peak) && peak.Value > 0
            ? (int)((peak.Value + BytesPerMegabyte - 1) / BytesPerMegabyte)
            : null;

    private async Task<long?> SampleBytesAsync(string containerId, CancellationToken cancellationToken)
    {
        if (ReadCgroupWorkingSetBytes(containerId) is { } workingSetBytes)
        {
            return workingSetBytes;
        }

        if (Interlocked.Exchange(ref _statsFallbackLogged, 1) == 0)
        {
            logger.LogWarning(
                "The memory of workload containers isn't readable under {CgroupPath}; sampling Docker's stats instead",
                _cgroupPath);
        }

        return await ReadStatsWorkingSetBytesAsync(containerId, cancellationToken);
    }

    /// <returns>The container cgroup's memory.current minus its inactive_file, or null if it can't be read.</returns>
    private long? ReadCgroupWorkingSetBytes(string containerId)
    {
        // The systemd cgroup driver's location first, then the cgroupfs driver's.
        string[] candidates =
        [
            Path.Combine(_cgroupPath, "system.slice", $"docker-{containerId}.scope"),
            Path.Combine(_cgroupPath, "docker", containerId),
        ];

        foreach (var directory in candidates)
        {
            try
            {
                if (long.TryParse(File.ReadAllText(Path.Combine(directory, "memory.current")).Trim(), out var currentBytes))
                {
                    return WorkingSet(currentBytes, ReadInactiveFileBytes(Path.Combine(directory, "memory.stat")));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not this driver's location, or the container just exited.
            }
        }

        return null;
    }

    /// <returns>The inactive_file line of memory.stat, or 0 if it has none.</returns>
    private static long ReadInactiveFileBytes(string memoryStatPath)
    {
        var line = File.ReadLines(memoryStatPath).FirstOrDefault(candidate => candidate.StartsWith(InactiveFileStat + " ", StringComparison.Ordinal));
        return long.TryParse(line?[(InactiveFileStat.Length + 1)..].Trim(), out var bytes) ? bytes : 0;
    }

    /// <returns>The container's working set from Docker's stats API, or null if it has no memory usage.</returns>
    private async Task<long?> ReadStatsWorkingSetBytesAsync(string containerId, CancellationToken cancellationToken)
    {
        try
        {
            var recorder = new StatsRecorder();
            await containers.GetContainerStatsAsync(
                containerId, new ContainerStatsParameters { Stream = false, OneShot = true }, recorder, cancellationToken);
            var memory = recorder.Memory;
            if (memory is null || memory.Usage == 0)
            {
                return null;
            }

            var stats = memory.Stats ?? new Dictionary<string, ulong>();
            var inactiveFileBytes = stats.TryGetValue(InactiveFileStat, out var bytes) || stats.TryGetValue(CgroupV1InactiveFileStat, out bytes)
                ? bytes
                : 0;
            return WorkingSet((long)memory.Usage, (long)inactiveFileBytes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Docker stats failed for container {ContainerId}", containerId);
            return null;
        }
    }

    private static long WorkingSet(long usageBytes, long inactiveFileBytes) => Math.Max(0, usageBytes - inactiveFileBytes);

    private sealed class PeakBytes
    {
        private readonly Lock _lock = new();
        private long _value;

        public long Value
        {
            get
            {
                lock (_lock)
                {
                    return _value;
                }
            }
        }

        public void Raise(long bytes)
        {
            lock (_lock)
            {
                _value = Math.Max(_value, bytes);
            }
        }
    }

    /// <summary>Keeps the reported memory stats. Reports synchronously, unlike Progress&lt;T&gt;, so they are set
    /// when GetContainerStatsAsync returns.</summary>
    private sealed class StatsRecorder : IProgress<ContainerStatsResponse>
    {
        public MemoryStats? Memory { get; private set; }

        public void Report(ContainerStatsResponse value) => Memory = value.MemoryStats;
    }
}
