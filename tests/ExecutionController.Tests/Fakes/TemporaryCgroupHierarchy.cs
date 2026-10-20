namespace ExecutionController.Tests.Fakes;

/// <summary>A temporary directory laid out like the host's cgroup v2 hierarchy, deleted on dispose.</summary>
public sealed class TemporaryCgroupHierarchy : IDisposable
{
    public string CgroupPath { get; } = Path.Combine(Path.GetTempPath(), $"cgroup-tests-{Guid.NewGuid()}");

    /// <summary>Writes the container's memory.current and a memory.stat with that inactive_file.</summary>
    public void WriteMemory(string containerId, long currentBytes, long inactiveFileBytes, bool systemdDriver = true) =>
        WriteMemoryFiles(
            containerId,
            $"{currentBytes}\n",
            $"anon {currentBytes}\nfile {inactiveFileBytes}\ninactive_anon 0\nactive_anon {currentBytes}\ninactive_file {inactiveFileBytes}\nactive_file 0\n",
            systemdDriver);

    /// <summary>Writes the container's memory.current and memory.stat where Docker's systemd cgroup driver puts
    /// them, or its cgroupfs driver if <paramref name="systemdDriver"/> is false.</summary>
    public void WriteMemoryFiles(string containerId, string memoryCurrent, string memoryStat, bool systemdDriver = true)
    {
        var directory = systemdDriver
            ? Path.Combine(CgroupPath, "system.slice", $"docker-{containerId}.scope")
            : Path.Combine(CgroupPath, "docker", containerId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "memory.current"), memoryCurrent);
        File.WriteAllText(Path.Combine(directory, "memory.stat"), memoryStat);
    }

    public void Dispose()
    {
        if (Directory.Exists(CgroupPath))
        {
            Directory.Delete(CgroupPath, recursive: true);
        }
    }
}
