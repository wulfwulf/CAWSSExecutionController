namespace ExecutionController.Execution;

public sealed class ExecutionWindowSchedulerOptions
{
    public const string SectionName = "ExecutionWindowScheduler";

    /// <summary>How often progress is reported while a workload runs past its last window.</summary>
    public int OverrunReportIntervalSeconds { get; set; } = 60;

    /// <summary>Attempts at a pause or resume before waiting TransitionRetryIntervalSeconds. With the
    /// defaults, all three fall within P.1's minute.</summary>
    public int TransitionAttempts { get; set; } = 3;

    /// <summary>Delay before the second attempt; it doubles before each further one.</summary>
    public int TransitionRetryDelaySeconds { get; set; } = 5;

    /// <summary>How long after a series of failed attempts the next series starts, while the container
    /// isn't in the state its windows ask for.</summary>
    public int TransitionRetryIntervalSeconds { get; set; } = 60;
}
