namespace ExecutionController.Execution;

public sealed class EnergyTrackerOptions
{
    public const string SectionName = "EnergyTracker";

    /// <summary>The host's cgroup v2 hierarchy (<c>/sys/fs/cgroup</c>) as mounted read-only into this
    /// container (HOST_CGROUP_PATH), the same mount <see cref="PeakMemoryTracker"/> reads.</summary>
    public string CgroupPath { get; set; } = "/host/sys/fs/cgroup";

    /// <summary>The host's RAPL powercap zones (<c>/sys/devices/virtual/powercap/intel-rapl</c>) as mounted
    /// read-only into this container (HOST_RAPL_PATH).</summary>
    public string RaplPath { get; set; } = "/host/sys/devices/virtual/powercap/intel-rapl";

    /// <summary>The name of the RAPL zone whose energy is shared out; psys is the whole platform.</summary>
    public string RaplZone { get; set; } = "psys";

    /// <summary>The host's power draw in watts while no workload runs (HOST_IDLE_POWER_WATTS), left out
    /// before the energy is shared out. Null: no energy is reported, only CPU time.</summary>
    public double? IdlePowerWatts { get; set; }

    /// <summary>How often a running or paused workload container's CPU time and the host's energy are read.</summary>
    public int SampleIntervalSeconds { get; set; } = 5;
}
