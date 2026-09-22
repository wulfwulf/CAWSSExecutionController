namespace ExecutionController.Execution;

/// <summary>Thin seam around the System Database's Postgres server for exactly what
/// ExecutionDatabaseProvisioner needs — run a DDL batch — keeping the Npgsql surface a unit test has to
/// fake small. Same reasoning IContainerOperations already follows for Docker.DotNet.</summary>
public interface ISystemDatabaseAdmin
{
    Task ExecuteAsync(string sql, CancellationToken ct);
}
