namespace ExecutionController.Execution;

/// <summary>
/// Per-workload "Execution Database" persistence target — CLAUDE.md §3/§4, execution-controller-
/// component-design.md. Since 22/09/2026 this is a dedicated schema + role inside the System
/// Database's Postgres server (architects' decision), not a separately spawned Postgres container. The
/// connection string this returns is only ever given to (a) the workload's own container as an env var
/// and (b) DockerWorkloadExecutor's in-memory tracking. It must never reach Backend API or be logged.
/// </summary>
public interface IExecutionDatabaseProvisioner
{
    Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct);
}

public sealed record ExecutionDatabaseHandle(string ConnectionString);
