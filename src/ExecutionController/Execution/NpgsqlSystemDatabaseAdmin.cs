using Npgsql;

namespace ExecutionController.Execution;

/// <summary>Real ISystemDatabaseAdmin — opens a fresh admin connection per call and runs the given DDL.
/// Not itself unit tested (a thin SDK wrapper with no branching logic), same as DockerClientConfiguration
/// isn't - ExecutionDatabaseProvisioner's own logic is what the tests exercise, via a fake.</summary>
public sealed class NpgsqlSystemDatabaseAdmin(string connectionString) : ISystemDatabaseAdmin
{
    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
