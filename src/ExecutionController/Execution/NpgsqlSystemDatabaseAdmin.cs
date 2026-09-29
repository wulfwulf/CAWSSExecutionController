using Npgsql;

namespace ExecutionController.Execution;

/// <summary>Opens an admin connection per call and runs the DDL.</summary>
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
