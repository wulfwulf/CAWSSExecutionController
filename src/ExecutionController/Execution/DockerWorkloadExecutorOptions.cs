namespace ExecutionController.Execution;

public sealed class DockerWorkloadExecutorOptions
{
    public const string SectionName = "DockerWorkloadExecutor";

    /// <summary>Grace period Docker waits after SIGTERM before SIGKILL on StopAsync.</summary>
    public int StopGraceSeconds { get; set; } = 10;

    /// <summary>Docker network workload containers are attached to (EXECUTION_WORKLOAD_NETWORK, added
    /// 24/09/2026). It should contain only the System Database's Postgres server, so a workload can reach
    /// its own Execution Database but no other internal service. Unset = Docker's default bridge, where
    /// the Postgres host name doesn't resolve and workloads can't checkpoint at all.</summary>
    public string? WorkloadNetwork { get; set; }
}
