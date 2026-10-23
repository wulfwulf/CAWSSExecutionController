namespace ExecutionController.Execution;

public sealed class PeakMemoryTrackerOptions
{
    public const string SectionName = "PeakMemoryTracker";

    /// <summary>The host's cgroup v2 hierarchy (<c>/sys/fs/cgroup</c>) as mounted read-only into this
    /// container (HOST_CGROUP_PATH).</summary>
    public string CgroupPath { get; set; } = "/host/sys/fs/cgroup";

    /// <summary>How often a running or paused workload container's memory is sampled.</summary>
    public int SampleIntervalSeconds { get; set; } = 10;
}
