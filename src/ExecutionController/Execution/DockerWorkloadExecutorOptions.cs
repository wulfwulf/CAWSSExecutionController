namespace ExecutionController.Execution;

public sealed class DockerWorkloadExecutorOptions
{
    public const string SectionName = "DockerWorkloadExecutor";

    /// <summary>Grace period Docker waits after SIGTERM before SIGKILL on StopAsync.</summary>
    public int StopGraceSeconds { get; set; } = 10;

    /// <summary>EXECUTION_DATABASE_POSTGRES_IMAGE (env-vars.md) — image used to provision the
    /// per-workload Execution Database container, e.g. "postgres:16".</summary>
    public string ExecutionDatabasePostgresImage { get; set; } = string.Empty;
}
