namespace ExecutionController.Execution;

public sealed class WorkloadRetentionOptions
{
    public const string SectionName = "WorkloadRetention";

    /// <summary>The Execution Controller's own data directory (EXECUTION_CONTROLLER_DATA_PATH), on a volume
    /// that outlives its container.</summary>
    public string DataPath { get; set; } = "/var/lib/execution-controller";

    /// <summary>Days after a workload's final status until its output volume and saved log are deleted
    /// (OUTPUT_RETENTION_DAYS).</summary>
    public int RetentionDays { get; set; } = 7;

    public int SweepIntervalMinutes { get; set; } = 60;
}
