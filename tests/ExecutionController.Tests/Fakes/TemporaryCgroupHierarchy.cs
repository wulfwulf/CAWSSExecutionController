namespace ExecutionController.Tests.Fakes;

/// <summary>A temporary directory laid out like the host's cgroup v2 hierarchy, deleted on dispose.</summary>
public sealed class TemporaryCgroupHierarchy : IDisposable
{
    public string CgroupPath { get; } = Path.Combine(Path.GetTempPath(), $"cgroup-tests-{Guid.NewGuid()}");

    /// <summary>Writes the container's memory.peak where Docker's systemd cgroup driver puts it, or its
    /// cgroupfs driver if <paramref name="systemdDriver"/> is false.</summary>
    public void WriteMemoryPeak(string containerId, string content, bool systemdDriver = true)
    {
        var directory = systemdDriver
            ? Path.Combine(CgroupPath, "system.slice", $"docker-{containerId}.scope")
            : Path.Combine(CgroupPath, "docker", containerId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "memory.peak"), content);
    }

    public void Dispose()
    {
        if (Directory.Exists(CgroupPath))
        {
            Directory.Delete(CgroupPath, recursive: true);
        }
    }
}
