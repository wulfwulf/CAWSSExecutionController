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

/// <param name="ConnectionString">Npgsql/.NET keyword format (EXECUTION_DB_CONNECTION_STRING).</param>
/// <param name="Url">Same target as a standard libpq `postgresql://` URL (EXECUTION_DB_URL, added
/// 24/09/2026) - the keyword format above is .NET-specific and e.g. Python's psycopg2 rejects it.</param>
public sealed record ExecutionDatabaseHandle(string ConnectionString, string? Url = null);
