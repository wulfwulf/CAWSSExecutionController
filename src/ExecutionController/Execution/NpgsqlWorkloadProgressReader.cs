using Microsoft.Extensions.Options;
using Npgsql;

namespace ExecutionController.Execution;

/// <summary>Queries the workload's `execdb_*` schema with the admin connection. Any failure means
/// "not reported".</summary>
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
            return null; // no progress reported
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read progress for workload {WorkloadId}", workloadId);
            return null;
        }
    }

    /// <summary>The schema name comes from a Guid, so interpolation is safe. The newest row wins.</summary>
    internal static string BuildQuery(string schemaName) =>
        $"""SELECT percent_complete FROM "{schemaName}".progress ORDER BY updated_at DESC LIMIT 1""";

    internal static decimal Clamp(decimal percent) => Math.Clamp(percent, 0m, 100m);
}
