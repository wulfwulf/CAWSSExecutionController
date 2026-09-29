namespace ExecutionController.Execution;

public sealed class DockerWorkloadExecutorOptions
{
    public const string SectionName = "DockerWorkloadExecutor";

    /// <summary>Grace period Docker waits after SIGTERM before SIGKILL on StopAsync.</summary>
    public int StopGraceSeconds { get; set; } = 10;

    /// <summary>Network workload containers join (EXECUTION_WORKLOAD_NETWORK). It should contain only
    /// Postgres. Unset = Docker's default bridge, where Postgres can't be reached.</summary>
    public string? WorkloadNetwork { get; set; }
}
