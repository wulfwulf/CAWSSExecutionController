using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ExecutionController.Execution;

/// <summary>
/// Provisions a per-workload, logically isolated persistence target inside the System Database's own
/// Postgres server — a dedicated schema + role — instead of spawning a whole new Postgres CONTAINER per
/// workload (architects' decision, 22/09/2026: also closes the unbounded-container-growth retention
/// question backlog.md #4 originally flagged, since there is no longer a container to ever tear down —
/// the schema/role retention question itself is still open, just against a cheaper resource). The
/// workload's own program still decides what tables to create inside its schema — Execution Controller
/// only creates the schema/role, exactly as it previously only created an empty database container.
/// </summary>
public sealed class ExecutionDatabaseProvisioner : IExecutionDatabaseProvisioner
{
    private readonly ISystemDatabaseAdmin _admin;
    private readonly string _connectionString;
    private readonly ILogger _logger;

    public ExecutionDatabaseProvisioner(IOptions<ExecutionDatabaseProvisionerOptions> options, ILogger logger)
        : this(
            new NpgsqlSystemDatabaseAdmin(options.Value.SystemDatabaseConnectionString),
            options.Value.SystemDatabaseConnectionString,
            logger)
    {
    }

    internal ExecutionDatabaseProvisioner(ISystemDatabaseAdmin admin, string connectionString, ILogger logger)
    {
        _admin = admin;
        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException("POSTGRES_CONNECTION_STRING is not configured");
        }

        var (schemaName, roleName) = NamesFor(workloadId);

        // Generated fresh per workload, never hardcoded, never logged, never returned to the caller
        // beyond the connection string itself (CLAUDE.md §8, same principle as KA-04's registry password).
        var password = GeneratePassword();

        await _admin.ExecuteAsync(BuildProvisioningSql(schemaName, roleName, password), ct);

        _logger.LogInformation(
            "Provisioned Execution Database schema {SchemaName} for workload {WorkloadId}", schemaName, workloadId);

        var connectionStringBuilder = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Username = roleName,
            Password = password,
            SearchPath = schemaName,
        };

        return new ExecutionDatabaseHandle(connectionStringBuilder.ConnectionString);
    }

    /// <summary>"N" format (no hyphens) keeps these valid, unquoted-style Postgres identifier bodies once
    /// prefixed with a letter — Postgres identifiers can't start with a digit, and a raw Guid's string
    /// form can.</summary>
    internal static (string SchemaName, string RoleName) NamesFor(Guid workloadId)
    {
        var suffix = workloadId.ToString("N");
        return ($"execdb_{suffix}", $"execdb_user_{suffix}");
    }

    /// <summary>Builds the DDL batch that creates a workload's isolated schema and a role scoped to only
    /// that schema (USAGE+CREATE there, nothing else — no grants on `public` or any other schema).
    /// Identifiers are derived purely from a Guid's hex digits (system-generated, never user input) and
    /// the password is hex-encoded (GeneratePassword) — neither can contain characters ('"', "'", ';')
    /// that would need escaping, so string interpolation here is safe (Postgres DDL doesn't support
    /// parameterized identifiers/CREATE ROLE ... PASSWORD values anyway).</summary>
    internal static string BuildProvisioningSql(string schemaName, string roleName, string password) => $"""
        CREATE SCHEMA IF NOT EXISTS "{schemaName}";
        CREATE ROLE "{roleName}" WITH LOGIN PASSWORD '{password}';
        GRANT USAGE, CREATE ON SCHEMA "{schemaName}" TO "{roleName}";
        ALTER ROLE "{roleName}" SET search_path = "{schemaName}";
        """;

    private static string GeneratePassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}
