using System.Collections.Concurrent;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>
/// Samples the memory of workload containers while they run or are paused, and keeps the highest sample
/// per workload until its final status is reported. A sample is the container cgroup's <c>memory.peak</c>
/// on the host, the exact peak since the container last started, spikes included. The cgroup is removed
/// when the container exits, so only growth after the last sample is missed. Where it can't be read
/// (cgroup v1, no <see cref="PeakMemoryTrackerOptions.CgroupPath"/> mount, a kernel before 5.19), the
/// memory usage from Docker's stats API is sampled instead, which misses spikes between samples. A failed
/// sample is skipped and never affects the workload (R.2).
/// </summary>
public sealed class PeakMemoryTracker(
    IContainerOperations containers,
    TimeProvider timeProvider,
    IOptions<PeakMemoryTrackerOptions> options,
    ILogger<PeakMemoryTracker> logger)
{
    private const long BytesPerMegabyte = 1024 * 1024;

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
        if (ReadCgroupPeakBytes(containerId) is { } peakBytes)
        {
            return peakBytes;
        }

        if (Interlocked.Exchange(ref _statsFallbackLogged, 1) == 0)
        {
            logger.LogWarning(
                "memory.peak isn't readable under {CgroupPath}; sampling Docker's memory usage instead, which misses peaks between samples",
                _cgroupPath);
        }

        return await ReadStatsUsageBytesAsync(containerId, cancellationToken);
    }

    /// <returns>The container cgroup's memory.peak, or null if it can't be read.</returns>
    private long? ReadCgroupPeakBytes(string containerId)
    {
        // The systemd cgroup driver's location first, then the cgroupfs driver's.
        string[] candidates =
        [
            Path.Combine(_cgroupPath, "system.slice", $"docker-{containerId}.scope", "memory.peak"),
            Path.Combine(_cgroupPath, "docker", containerId, "memory.peak"),
        ];

        foreach (var path in candidates)
        {
            try
            {
                if (long.TryParse(File.ReadAllText(path).Trim(), out var bytes))
                {
                    return bytes;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not this driver's location, or the container just exited.
            }
        }

        return null;
    }

    /// <returns>The container's current memory usage from Docker's stats API, or null if it has none.</returns>
    private async Task<long?> ReadStatsUsageBytesAsync(string containerId, CancellationToken cancellationToken)
    {
        try
        {
            var recorder = new StatsRecorder();
            await containers.GetContainerStatsAsync(
                containerId, new ContainerStatsParameters { Stream = false, OneShot = true }, recorder, cancellationToken);
            return recorder.UsageBytes > 0 ? (long)recorder.UsageBytes : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Docker stats failed for container {ContainerId}", containerId);
            return null;
        }
    }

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

    /// <summary>Keeps the reported usage. Reports synchronously, unlike Progress&lt;T&gt;, so it is set when
    /// GetContainerStatsAsync returns.</summary>
    private sealed class StatsRecorder : IProgress<ContainerStatsResponse>
    {
        public ulong UsageBytes { get; private set; }

        public void Report(ContainerStatsResponse value) => UsageBytes = value.MemoryStats?.Usage ?? 0;
    }
}
