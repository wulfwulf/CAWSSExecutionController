namespace ExecutionController.Execution;

public sealed class ExecutionWindowSchedulerOptions
{
    public const string SectionName = "ExecutionWindowScheduler";

    /// <summary>How often progress is reported while a workload runs past its last window.</summary>
    public int OverrunReportIntervalSeconds { get; set; } = 60;
}
