namespace ExecutionController.Execution;

/// <summary>
/// Reads how far a workload reports it has come, from the optional `progress` table in its own
/// Execution Database schema (contracts.md, "Workload progress convention"). Used only while a workload
/// runs past its last planned window, so Backend API can re-estimate its finish time.
/// </summary>
public interface IWorkloadProgressReader
{
    /// <returns>0-100, or null if the workload doesn't report progress (no table, no row, or unreadable).</returns>
    Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken ct);
}
