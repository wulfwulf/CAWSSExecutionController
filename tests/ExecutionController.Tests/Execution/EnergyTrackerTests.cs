using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

public sealed class EnergyTrackerTests : IDisposable
{
    private const string ContainerId = "container-1";
    // Named like intel-rapl:1 on the host; see TemporaryRaplZones.
    private const string PsysZone = "intel-rapl-1";
    private const string PackageZone = "intel-rapl-0";
    private const string CoreZone = "intel-rapl-0/intel-rapl-0-0";
    private const string PsysZoneName = "psys";
    private const string PackageZoneName = "package-0";
    private const string CoreZoneName = "core";
    private const int SampleIntervalSeconds = 10;
    private const double IdlePowerWatts = 5;
    private const long MicrosecondsPerSecond = 1_000_000;
    private const long MicrojoulesPerJoule = 1_000_000;
    private const long StartEnergyMicrojoules = 1_000 * MicrojoulesPerJoule;
    private const string NoIdlePowerWarning = "HOST_IDLE_POWER_WATTS isn't set";
    private const string NoRaplZoneWarning = "No readable RAPL zone";
    private const string NoCpuTimeWarning = "Could not read the CPU time";

    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(SampleIntervalSeconds);

    private readonly TemporaryCgroupHierarchy _cgroup = new();
    private readonly TemporaryRaplZones _rapl = new();
    private readonly ManualTimeProvider _timeProvider = new(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        _cgroup.Dispose();
        _rapl.Dispose();
    }

    /// <summary>The host used 200 J in 10 s, 150 J above its 5 W idle power, and the container half of the CPU
    /// time, so it caused 75 J.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeUsage_CgroupOfEitherDriver_SharesTheEnergyAboveIdleByCpuTime(bool systemdDriver)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();

        // Act
        await SampleOneIntervalAsync(
            tracker, workloadId,
            containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200, systemdDriver: systemdDriver);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 1.0m, EnergyWh: Math.Round(75m / 3600, 4)), usage);
    }

    /// <summary>A container can't cause more energy than the host used above idle.</summary>
    [Fact]
    public async Task TakeUsage_ContainerReportsMoreCpuTimeThanTheHost_GetsAllOfTheEnergyAboveIdle()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 3, hostCpuSeconds: 2, energyJoules: 200);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(Math.Round(150m / 3600, 4), usage!.EnergyWh);
    }

    [Fact]
    public async Task TakeUsage_HostBelowIdlePower_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 40);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(0m, usage!.EnergyWh);
    }

    /// <summary>A paused container uses no CPU time, so it causes no energy.</summary>
    [Fact]
    public async Task TakeUsage_NoCpuTimeOnTheHost_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 0, hostCpuSeconds: 0, energyJoules: 200);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 0m, EnergyWh: 0m), usage);
    }

    /// <summary>The counter starts again from 0 after max_energy_range_uj.</summary>
    [Fact]
    public async Task TakeUsage_EnergyCounterWrappedAround_CountsTheEnergyAcrossTheWrap()
    {
        // Arrange
        const long maxRangeMicrojoules = 1_000 * MicrojoulesPerJoule;
        const long beforeWrapMicrojoules = maxRangeMicrojoules - 50 * MicrojoulesPerJoule;
        var workloadId = Guid.NewGuid();
        _rapl.WriteZone(PsysZone, PsysZoneName, beforeWrapMicrojoules, maxRangeMicrojoules);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () =>
        {
            WriteCpuUsage(containerSeconds: 1, hostSeconds: 1);
            _rapl.WriteEnergy(PsysZone, 150 * MicrojoulesPerJoule);
        });
        var usage = tracker.TakeUsage(workloadId);

        // Assert: 200 J, 150 J above idle, all of it the container's.
        Assert.Equal(Math.Round(150m / 3600, 4), usage!.EnergyWh);
    }

    /// <summary>The zone is found among the subzones too, e.g. a package's core.</summary>
    [Fact]
    public async Task TakeUsage_ZoneIsASubzone_ReadsItsEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _rapl.WriteZone(PackageZone, PackageZoneName, StartEnergyMicrojoules);
        _rapl.WriteZone(CoreZone, CoreZoneName, StartEnergyMicrojoules);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker(raplZone: CoreZoneName);

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () =>
        {
            WriteCpuUsage(containerSeconds: 1, hostSeconds: 1);
            _rapl.WriteEnergy(CoreZone, StartEnergyMicrojoules + 200 * MicrojoulesPerJoule);
        });
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(Math.Round(150m / 3600, 4), usage!.EnergyWh);
    }

    /// <summary>Directories without a name file, like power, aren't zones.</summary>
    [Fact]
    public async Task TakeUsage_DirectoryWithoutNameBesideTheZone_SkipsIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(_rapl.RaplPath, "power"));
        var tracker = CreateTracker();

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 1, energyJoules: 200);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(Math.Round(150m / 3600, 4), usage!.EnergyWh);
    }

    /// <summary>sysfs links back up the tree (e.g. subsystem), so symlinked directories aren't followed.</summary>
    [LinuxFact]
    public async Task TakeUsage_ZoneOnlyBehindASymlink_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        using var elsewhere = new TemporaryRaplZones();
        elsewhere.WriteZone(PsysZone, PsysZoneName, StartEnergyMicrojoules);
        Directory.CreateDirectory(_rapl.RaplPath);
        Directory.CreateSymbolicLink(Path.Combine(_rapl.RaplPath, "subsystem"), elsewhere.RaplPath);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => WriteCpuUsage(containerSeconds: 1, hostSeconds: 1));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage!.EnergyWh);
    }

    /// <summary>Without an idle power the energy can't be shared fairly, so only the CPU time is sent.</summary>
    [Fact]
    public async Task TakeUsage_NoIdlePower_ReportsCpuTimeWithoutEnergyAndLogsOnce()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var logger = new CapturingLogger<EnergyTracker>();
        var tracker = CreateTracker(idlePowerWatts: null, logger: logger);
        await SampleOneIntervalAsync(tracker, Guid.NewGuid(), containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200);

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 1.0m, EnergyWh: null), usage);
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(NoIdlePowerWarning));
    }

    [Fact]
    public async Task TakeUsage_NoRaplZones_ReportsCpuTimeWithoutEnergyAndLogsIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var logger = new CapturingLogger<EnergyTracker>();
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker(logger: logger);

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => WriteCpuUsage(containerSeconds: 1, hostSeconds: 2));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 1.0m, EnergyWh: null), usage);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(NoRaplZoneWarning));
    }

    [Fact]
    public async Task TakeUsage_OnlyAnotherZone_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _rapl.WriteZone(PackageZone, PackageZoneName, StartEnergyMicrojoules);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => WriteCpuUsage(containerSeconds: 1, hostSeconds: 2));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage!.EnergyWh);
    }

    [Fact]
    public async Task TakeUsage_PsysZoneWithoutEnergyCounter_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _rapl.WriteZone(PsysZone, PsysZoneName, StartEnergyMicrojoules);
        _rapl.DeleteEnergy(PsysZone);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => WriteCpuUsage(containerSeconds: 1, hostSeconds: 2));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage!.EnergyWh);
    }

    /// <summary>An interval without energy would make the total too low, so none is sent.</summary>
    [Fact]
    public async Task TakeUsage_EnergyUnreadableInAnInterval_ReportsNoEnergy()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _rapl.WriteZone(PsysZone, PsysZoneName, StartEnergyMicrojoules);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () =>
        {
            WriteCpuUsage(containerSeconds: 1, hostSeconds: 2);
            _rapl.DeleteEnergy(PsysZone);
        });
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 1.0m, EnergyWh: null), usage);
    }

    /// <summary>An adopted or restarted container adds to what was measured before.</summary>
    [Fact]
    public async Task TakeUsage_TwoSamplersForTheWorkload_AddsBothIntervals()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200);

        // Act
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200);
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Equal(new EnergyUsage(CpuSeconds: 2.0m, EnergyWh: Math.Round(150m / 3600, 4)), usage);
    }

    /// <summary>A counter that went down was reset, so the interval says nothing.</summary>
    [Fact]
    public async Task TakeUsage_ContainerCpuTimeWentDown_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        WriteCpuUsage(containerSeconds: 5, hostSeconds: 10);
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => WriteCpuUsage(containerSeconds: 1, hostSeconds: 20));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage);
    }

    [Fact]
    public async Task TakeUsage_TakenTwice_ReturnsNullTheSecondTime()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var tracker = CreateTracker();
        await SampleOneIntervalAsync(tracker, workloadId, containerCpuSeconds: 1, hostCpuSeconds: 2, energyJoules: 200);
        tracker.TakeUsage(workloadId);

        // Act
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage);
    }

    /// <summary>A missing cgroup mount is logged, and nothing is measured.</summary>
    [Fact]
    public async Task SampleUntilCancelledAsync_NoCgroup_LogsAWarningAndMeasuresNothing()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var logger = new CapturingLogger<EnergyTracker>();
        var tracker = CreateTracker(logger: logger);

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => { });

        // Assert
        Assert.Null(tracker.TakeUsage(workloadId));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains(NoCpuTimeWarning) && entry.Message.Contains(workloadId.ToString()));
    }

    /// <summary>A cpu.stat without usage_usec can't be read either.</summary>
    [Fact]
    public async Task TakeUsage_HostCpuStatWithoutUsage_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        _cgroup.WriteCpuUsage(ContainerId, 0);
        File.WriteAllText(Path.Combine(_cgroup.CgroupPath, "cpu.stat"), "nr_periods 0\n");
        var tracker = CreateTracker();

        // Act
        await SampleOneMoreAfterAsync(tracker, workloadId, () => _cgroup.WriteCpuUsage(ContainerId, MicrosecondsPerSecond));
        var usage = tracker.TakeUsage(workloadId);

        // Assert
        Assert.Null(usage);
    }

    private EnergyTracker CreateTracker(
        double? idlePowerWatts = IdlePowerWatts, string raplZone = PsysZoneName, ILogger<EnergyTracker>? logger = null) =>
        new(_timeProvider,
            Options.Create(new EnergyTrackerOptions
            {
                CgroupPath = _cgroup.CgroupPath,
                RaplPath = _rapl.RaplPath,
                RaplZone = raplZone,
                IdlePowerWatts = idlePowerWatts,
                SampleIntervalSeconds = SampleIntervalSeconds,
            }),
            logger ?? NullLogger<EnergyTracker>.Instance);

    /// <summary>Measures one interval of the psys zone in which the container, the host and the zone's counter
    /// went up by these amounts.</summary>
    private async Task SampleOneIntervalAsync(
        EnergyTracker tracker, Guid workloadId, double containerCpuSeconds, double hostCpuSeconds, long energyJoules,
        bool systemdDriver = true)
    {
        _rapl.WriteZone(PsysZone, PsysZoneName, StartEnergyMicrojoules);
        WriteCpuUsage(containerSeconds: 0, hostSeconds: 0, systemdDriver);
        await SampleOneMoreAfterAsync(tracker, workloadId, () =>
        {
            WriteCpuUsage(containerCpuSeconds, hostCpuSeconds, systemdDriver);
            _rapl.WriteEnergy(PsysZone, StartEnergyMicrojoules + energyJoules * MicrojoulesPerJoule);
        });
    }

    /// <summary>Takes the first sample at once, changes the files, then ends the interval, so the sampler takes
    /// its next sample before it sees the cancellation.</summary>
    private async Task SampleOneMoreAfterAsync(EnergyTracker tracker, Guid workloadId, Action changeFiles)
    {
        using var stopSampling = new CancellationTokenSource();
        var sampling = tracker.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
        changeFiles();
        _timeProvider.Advance(SampleInterval);
        await stopSampling.CancelAsync();
        await sampling;
    }

    private void WriteCpuUsage(double containerSeconds, double hostSeconds, bool systemdDriver = true)
    {
        _cgroup.WriteCpuUsage(ContainerId, (long)(containerSeconds * MicrosecondsPerSecond), systemdDriver);
        _cgroup.WriteHostCpuUsage((long)(hostSeconds * MicrosecondsPerSecond));
    }
}
