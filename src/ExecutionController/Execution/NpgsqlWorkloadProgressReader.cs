using Microsoft.Extensions.Options;
using Npgsql;

namespace ExecutionController.Execution;

/// <summary>Real IWorkloadProgressReader - queries the workload's `execdb_*` schema with the same admin
/// connection ExecutionDatabaseProvisioner uses to create it. Progress is best-effort: any failure (most
/// commonly the workload simply never created the table) means "not reported", never an error.</summary>
public sealed class NpgsqlWorkloadProgressReader(
    IOptions<ExecutionDatabaseProvisionerOptions> options,
    ILogger<NpgsqlWorkloadProgressReader> logger) : IWorkloadProgressReader
{
    public async Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken ct)
    {
        var (schemaName, _) = ExecutionDatabaseProvisioner.NamesFor(workloadId);
        try
        {
            await using var connection = new NpgsqlConnection(options.Value.SystemDatabaseConnectionString);
            await connection.OpenAsync(ct);
            await using var command = new NpgsqlCommand(BuildQuery(schemaName), connection);
            var value = await command.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Clamp(Convert.ToDecimal(value));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null; // the workload doesn't use the progress convention - fine
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read progress for workload {WorkloadId}", workloadId);
            return null;
        }
    }

    /// <summary>Schema name is derived purely from a Guid (see ExecutionDatabaseProvisioner.NamesFor), so
    /// interpolating it is safe. Newest row wins, so both a single upserted row and an append-only log
    /// work.</summary>
    internal static string BuildQuery(string schemaName) =>
        $"""SELECT percent_complete FROM "{schemaName}".progress ORDER BY updated_at DESC LIMIT 1""";

    internal static decimal Clamp(decimal percent) => Math.Clamp(percent, 0m, 100m);
}
