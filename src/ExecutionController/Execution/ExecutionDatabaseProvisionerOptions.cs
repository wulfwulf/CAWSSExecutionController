namespace ExecutionController.Execution;

public sealed class ExecutionDatabaseProvisionerOptions
{
    public const string SectionName = "ExecutionDatabaseProvisioner";

    /// <summary>POSTGRES_CONNECTION_STRING, the same server as Backend API. Needs privileges to
    /// CREATE SCHEMA/ROLE.</summary>
    public string SystemDatabaseConnectionString { get; set; } = string.Empty;
}
