namespace ExecutionController.Execution;

public sealed class DockerWorkloadExecutorOptions
{
    public const string SectionName = "DockerWorkloadExecutor";

    /// <summary>Grace period Docker waits after SIGTERM before SIGKILL on StopAsync.</summary>
    public int StopGraceSeconds { get; set; } = 10;

    /// <summary>How long the exit watcher waits before reporting a container killed by SIGKILL/SIGTERM, so
    /// a host or daemon shutdown stops this service before it reports the workload failed.</summary>
    public int KilledExitReportDelaySeconds { get; set; } = 5;

    /// <summary>Block I/O weight of workload containers, 10-1000 (Docker's default is 500), or 0 for
    /// Docker's default. Lower means a workload's disk I/O yields to the platform's own.</summary>
    public ushort BlkioWeight { get; set; } = 100;

    /// <summary>Most processes and threads a workload container may run, so a fork bomb can't exhaust the host's.</summary>
    public long PidsLimit { get; set; } = 512;

    /// <summary>The non-root user and group workload containers run as, whatever the image sets.</summary>
    public string User { get; set; } = "65534:65534";

    /// <summary>The system registry as users push to it (DOCKER_REGISTRY_PUBLIC_URL), e.g.
    /// https://host:5443. Images under its host are pulled with the credentials below; others anonymously.</summary>
    public string? RegistryUrl { get; set; }

    public string? RegistryUsername { get; set; }
    public string? RegistryPassword { get; set; }
}
