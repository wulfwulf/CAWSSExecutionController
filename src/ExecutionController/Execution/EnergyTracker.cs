using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>A workload's CPU time and the energy it caused, sent with its final status.</summary>
/// <param name="EnergyWh">Null if the host's energy couldn't be read for every interval.</param>
public sealed record EnergyUsage(decimal CpuSeconds, decimal? EnergyWh);

/// <summary>
/// Measures the CPU time of workload containers while they run or are paused, and the energy each causes on
/// the host, and keeps the totals per workload until its final status is reported. Every sample interval it
/// reads the container's CPU time (<c>usage_usec</c> in its cgroup's <c>cpu.stat</c>), the CPU time of the
/// whole host (the root cgroup's <c>cpu.stat</c>) and the host's energy counter (<c>energy_uj</c> of the RAPL
/// zone <see cref="EnergyTrackerOptions.RaplZone"/>). The energy the host used above its idle power in the
/// interval is shared out by CPU time: the container gets the fraction of all CPU time that it used, so the
/// Backend API, the databases and other workloads keep theirs. The last interval before the container exits
/// is missed, since its cgroup is gone by then. A failed sample is skipped and never affects the workload
/// (R.2).
/// </summary>
public sealed class EnergyTracker(
    TimeProvider timeProvider,
    IOptions<EnergyTrackerOptions> options,
    ILogger<EnergyTracker> logger)
{
    private const string UsageStat = "usage_usec";
    private const double MicrosecondsPerSecond = 1_000_000;
    private const double MicrojoulesPerJoule = 1_000_000;
    private const double JoulesPerWattHour = 3600;

    private readonly EnergyTrackerOptions _options = options.Value;
    private readonly TimeSpan _sampleInterval = TimeSpan.FromSeconds(options.Value.SampleIntervalSeconds);
    private readonly ConcurrentDictionary<Guid, Totals> _totalsByWorkload = new();
    private readonly Lock _raplLock = new();
    private RaplCounter? _rapl;
    private bool _raplResolved;

    /// <summary>Samples now and then every SampleIntervalSeconds until cancelled. Never throws.</summary>
    public async Task SampleUntilCancelledAsync(Guid workloadId, string containerId, CancellationToken cancellationToken)
    {
        // Kept across samplers, so an adopted or restarted container adds to the same totals.
        var totals = _totalsByWorkload.GetOrAdd(workloadId, _ => new Totals());
        var previous = TakeSample(containerId);
        if (previous is null)
        {
            logger.LogWarning("Could not read the CPU time of container {ContainerId} of workload {WorkloadId}", containerId, workloadId);
        }

        try
        {
            while (true)
            {
                await Task.Delay(_sampleInterval, timeProvider, cancellationToken);
                var current = TakeSample(containerId);
                if (previous is not null && current is not null)
                {
                    totals.Add(previous, current, _rapl?.MaxRangeMicrojoules ?? 0, _options.IdlePowerWatts ?? 0);
                }

                previous = current;
            }
        }
        catch (OperationCanceledException)
        {
            // The container exited or its final status was reported.
        }
    }

    /// <summary>Forgets the workload's totals.</summary>
    /// <returns>Its CPU time and energy, or null if no interval was measured.</returns>
    public EnergyUsage? TakeUsage(Guid workloadId) =>
        _totalsByWorkload.TryRemove(workloadId, out var totals) ? totals.ToUsage() : null;

    private Sample? TakeSample(string containerId)
    {
        if (ReadContainerUsageMicroseconds(containerId) is not { } containerUsage
            || ReadUsageMicroseconds(Path.Combine(_options.CgroupPath, "cpu.stat")) is not { } hostUsage)
        {
            return null;
        }

        return new Sample(timeProvider.GetUtcNow(), containerUsage, hostUsage, ReadEnergyMicrojoules());
    }

    private long? ReadContainerUsageMicroseconds(string containerId)
    {
        // The systemd cgroup driver's location first, then the cgroupfs driver's.
        string[] candidates =
        [
            Path.Combine(_options.CgroupPath, "system.slice", $"docker-{containerId}.scope", "cpu.stat"),
            Path.Combine(_options.CgroupPath, "docker", containerId, "cpu.stat"),
        ];

        return candidates.Select(ReadUsageMicroseconds).FirstOrDefault(usage => usage is not null);
    }

    /// <returns>The usage_usec line of a cpu.stat file, or null if it can't be read.</returns>
    private static long? ReadUsageMicroseconds(string cpuStatPath)
    {
        try
        {
            var line = File.ReadLines(cpuStatPath).FirstOrDefault(candidate => candidate.StartsWith(UsageStat + " ", StringComparison.Ordinal));
            return long.TryParse(line?[(UsageStat.Length + 1)..].Trim(), out var microseconds) ? microseconds : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not this driver's location, or the container just exited.
            return null;
        }
    }

    /// <returns>The RAPL zone's energy counter, or null if it can't be read or no idle power is set.</returns>
    private long? ReadEnergyMicrojoules()
    {
        if (ResolveRapl() is not { } rapl)
        {
            return null;
        }

        try
        {
            return long.TryParse(File.ReadAllText(rapl.EnergyPath).Trim(), out var microjoules) ? microjoules : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Finds the RAPL zone once, and logs once why energy isn't measured.</summary>
    private RaplCounter? ResolveRapl()
    {
        lock (_raplLock)
        {
            if (!_raplResolved)
            {
                _raplResolved = true;
                if (_options.IdlePowerWatts is null)
                {
                    logger.LogWarning("HOST_IDLE_POWER_WATTS isn't set, so the energy of workloads isn't measured");
                }
                else
                {
                    _rapl = FindRaplZone();
                    if (_rapl is null)
                    {
                        logger.LogWarning(
                            "No readable RAPL zone {RaplZone} under {RaplPath}, so the energy of workloads isn't measured",
                            _options.RaplZone, _options.RaplPath);
                    }
                }
            }

            return _rapl;
        }
    }

    /// <returns>The zone named RaplZone among the zones and their subzones, or null if none can be read. A zone
    /// is a directory with a name file (intel-rapl:0, intel-rapl:0:0, ...); others, like power, are skipped.</returns>
    private RaplCounter? FindRaplZone()
    {
        try
        {
            var zones = RealSubdirectories(_options.RaplPath).SelectMany(zone => RealSubdirectories(zone).Prepend(zone));
            foreach (var zone in zones)
            {
                var namePath = Path.Combine(zone, "name");
                if (File.Exists(namePath)
                    && File.ReadAllText(namePath).Trim() == _options.RaplZone
                    && long.TryParse(File.ReadAllText(Path.Combine(zone, "max_energy_range_uj")).Trim(), out var maxRange))
                {
                    var energyPath = Path.Combine(zone, "energy_uj");
                    File.ReadAllText(energyPath);
                    return new RaplCounter(energyPath, maxRange);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Could not read the RAPL zones under {RaplPath}", _options.RaplPath);
        }

        return null;
    }

    /// <summary>Not a recursive search, and symlinks are left out: sysfs directories link back up the tree.</summary>
    private static IEnumerable<string> RealSubdirectories(string path) =>
        new DirectoryInfo(path).EnumerateDirectories()
            .Where(directory => directory.LinkTarget is null)
            .Select(directory => directory.FullName);

    private sealed record Sample(DateTimeOffset TakenAtUtc, long ContainerMicroseconds, long HostMicroseconds, long? EnergyMicrojoules);

    private sealed record RaplCounter(string EnergyPath, long MaxRangeMicrojoules);

    private sealed class Totals
    {
        private readonly Lock _lock = new();
        private long _cpuMicroseconds;
        private double _energyJoules;
        private bool _energyMissed;
        private bool _measured;

        /// <summary>Adds the interval between two samples.</summary>
        public void Add(Sample previous, Sample current, long maxRangeMicrojoules, double idlePowerWatts)
        {
            var containerMicroseconds = current.ContainerMicroseconds - previous.ContainerMicroseconds;
            var hostMicroseconds = current.HostMicroseconds - previous.HostMicroseconds;
            if (containerMicroseconds < 0 || hostMicroseconds < 0)
            {
                // A counter was reset, so the interval can't be measured.
                return;
            }

            double? energyJoules = null;
            if (previous.EnergyMicrojoules is { } previousEnergy && current.EnergyMicrojoules is { } currentEnergy)
            {
                // The counter wraps around at max_energy_range_uj.
                var microjoules = currentEnergy - previousEnergy;
                if (microjoules < 0)
                {
                    microjoules += maxRangeMicrojoules;
                }

                var seconds = (current.TakenAtUtc - previous.TakenAtUtc).TotalSeconds;
                var aboveIdleJoules = Math.Max(0, microjoules / MicrojoulesPerJoule - idlePowerWatts * seconds);
                var cpuShare = hostMicroseconds == 0 ? 0 : Math.Min(1, (double)containerMicroseconds / hostMicroseconds);
                energyJoules = cpuShare * aboveIdleJoules;
            }

            lock (_lock)
            {
                _measured = true;
                _cpuMicroseconds += containerMicroseconds;
                _energyJoules += energyJoules ?? 0;
                _energyMissed |= energyJoules is null;
            }
        }

        public EnergyUsage? ToUsage()
        {
            lock (_lock)
            {
                return _measured
                    ? new EnergyUsage(
                        Math.Round((decimal)(_cpuMicroseconds / MicrosecondsPerSecond), 1),
                        _energyMissed ? null : Math.Round((decimal)(_energyJoules / JoulesPerWattHour), 4))
                    : null;
            }
        }
    }
}
