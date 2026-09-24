namespace ExecutionController.Execution;

public sealed class ExecutionWindowSchedulerOptions
{
    public const string SectionName = "ExecutionWindowScheduler";

    /// <summary>While a workload runs past its last planned window, how often its progress is read and
    /// reported to Backend API (which re-estimates the finish time from it).</summary>
    public int OverrunReportIntervalSeconds { get; set; } = 60;
}
