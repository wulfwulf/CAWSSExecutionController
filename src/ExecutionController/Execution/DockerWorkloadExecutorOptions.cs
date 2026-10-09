namespace ExecutionController.Execution;

public sealed class DockerWorkloadExecutorOptions
{
    public const string SectionName = "DockerWorkloadExecutor";

    /// <summary>Grace period Docker waits after SIGTERM before SIGKILL on StopAsync.</summary>
    public int StopGraceSeconds { get; set; } = 10;

    /// <summary>How long the exit watcher waits before reporting a container killed by SIGKILL/SIGTERM, so
    /// a host or daemon shutdown stops this service before it reports the workload failed.</summary>
    public int KilledExitReportDelaySeconds { get; set; } = 5;

    /// <summary>Network workload containers join (EXECUTION_WORKLOAD_NETWORK). It should contain only
    /// Postgres. Unset = Docker's default bridge, where Postgres can't be reached.</summary>
    public string? WorkloadNetwork { get; set; }

    /// <summary>The system registry as users push to it (DOCKER_REGISTRY_PUBLIC_URL), e.g.
    /// https://host:5443. Images under its host are pulled with the credentials below; others anonymously.</summary>
    public string? RegistryUrl { get; set; }

    public string? RegistryUsername { get; set; }
    public string? RegistryPassword { get; set; }
}
