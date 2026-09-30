namespace ExecutionController.Execution;

/// <summary>Runs DDL batches on the System Database's Postgres server.</summary>
public interface ISystemDatabaseAdmin
{
    Task ExecuteAsync(string sql, CancellationToken ct);
}
