namespace ExecutionController.Execution;

/// <summary>
/// Reads a workload's progress from the optional `progress` table in its schema (contracts.md).
/// </summary>
public interface IWorkloadProgressReader
{
    /// <returns>0-100, or null if the workload doesn't report progress (no table, no row, or unreadable).</returns>
    Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken ct);
}
