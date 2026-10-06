namespace ExecutionController.Execution;

public sealed class DiskSpaceGuardOptions
{
    public const string SectionName = "DiskSpaceGuard";

    /// <summary>The host's Docker volume directory as mounted into this container (DOCKER_VOLUMES_PATH);
    /// output volumes take their space from its file system.</summary>
    public string VolumesPath { get; set; } = "/var/lib/docker/volumes";

    /// <summary>A start is refused below this much free space at <see cref="VolumesPath"/>.</summary>
    public double MinimumFreeGigabytes { get; set; } = 5;
}
