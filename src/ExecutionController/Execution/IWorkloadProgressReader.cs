namespace ExecutionController.Execution;

/// <summary>
/// Reads a workload's progress from the CAWSS_PROGRESS=&lt;0-100&gt; lines it prints on stdout (contracts.md).
/// </summary>
public interface IWorkloadProgressReader
{
    /// <returns>0-100 from the newest progress line, or null if the workload doesn't report progress (no
    /// such line, no container, or unreadable).</returns>
    Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken cancellationToken);
}
