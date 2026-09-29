namespace ExecutionController.Execution;

/// <summary>
/// Per-workload Execution Database: a schema and role in the System Database's Postgres server. The
/// connection string is only given to the workload's container and DockerWorkloadExecutor's in-memory
/// tracking; it must never reach Backend API or be logged.
/// </summary>
public interface IExecutionDatabaseProvisioner
{
    Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct);
}

public sealed record ExecutionDatabaseHandle(string ConnectionString);
