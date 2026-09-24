using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ExecutionController.Execution;

/// <summary>
/// Creates a dedicated schema and role per workload in the System Database's Postgres server. The
/// workload's own program creates its tables inside the schema.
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

        // Generated per workload; never logged or returned except in the connection string.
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

        return new ExecutionDatabaseHandle(
            connectionStringBuilder.ConnectionString, BuildUrl(connectionStringBuilder, roleName, password));
    }

    /// <summary>libpq URL for the same role/database. No search_path in it: the role's own
    /// `ALTER ROLE ... SET search_path` (BuildProvisioningSql) already puts it in its schema.</summary>
    internal static string BuildUrl(NpgsqlConnectionStringBuilder target, string roleName, string password) =>
        $"postgresql://{Uri.EscapeDataString(roleName)}:{Uri.EscapeDataString(password)}@{target.Host}:{target.Port}/{Uri.EscapeDataString(target.Database ?? "postgres")}";

    /// <summary>"N" format (no hyphens) keeps these valid, unquoted-style Postgres identifier bodies once
    /// prefixed with a letter — Postgres identifiers can't start with a digit, and a raw Guid's string
    /// form can.</summary>
    internal static (string SchemaName, string RoleName) NamesFor(Guid workloadId)
    {
        var suffix = workloadId.ToString("N");
        return ($"execdb_{suffix}", $"execdb_user_{suffix}");
    }

    /// <summary>DDL creating the schema and a role with only USAGE+CREATE on it. Interpolation is safe:
    /// names come from a Guid and the password is hex, so nothing needs escaping.</summary>
    internal static string BuildProvisioningSql(string schemaName, string roleName, string password) => $"""
        CREATE SCHEMA IF NOT EXISTS "{schemaName}";
        CREATE ROLE "{roleName}" WITH LOGIN PASSWORD '{password}';
        GRANT USAGE, CREATE ON SCHEMA "{schemaName}" TO "{roleName}";
        ALTER ROLE "{roleName}" SET search_path = "{schemaName}";
        """;

    private static string GeneratePassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}
