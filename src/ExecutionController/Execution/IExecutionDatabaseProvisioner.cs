namespace ExecutionController.Execution;

/// <summary>
/// Per-workload PostgreSQL "Execution Database" (CLAUDE.md §3/§4, component-design.md). Owned entirely
/// by Execution Controller — the connection string this returns is only ever given to (a) the
/// workload's own container as an env var and (b) DockerWorkloadExecutor's in-memory tracking. It must
/// never reach Backend API or be logged.
/// </summary>
public interface IExecutionDatabaseProvisioner
{
    Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct);
}

public sealed record ExecutionDatabaseHandle(string ContainerId, string ConnectionString);
