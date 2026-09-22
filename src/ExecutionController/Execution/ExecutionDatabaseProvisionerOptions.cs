namespace ExecutionController.Execution;

public sealed class ExecutionDatabaseProvisionerOptions
{
    public const string SectionName = "ExecutionDatabaseProvisioner";

    /// <summary>POSTGRES_CONNECTION_STRING (env-vars.md) — the SAME System Database Postgres server
    /// Backend API uses (architects' decision, 22/09/2026: per-workload data now lives in its own
    /// schema inside the System Database instead of a separately spawned Postgres container). Must
    /// carry enough privilege to CREATE SCHEMA/ROLE — same admin-level credential Backend API's EF Core
    /// migrations already use.</summary>
    public string SystemDatabaseConnectionString { get; set; } = string.Empty;
}
