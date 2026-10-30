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
        var directory = ContainerDirectory(containerId, systemdDriver);
        File.WriteAllText(Path.Combine(directory, "memory.current"), memoryCurrent);
        File.WriteAllText(Path.Combine(directory, "memory.stat"), memoryStat);
    }

    /// <summary>Writes the container's cpu.stat with that usage_usec, where the driver puts it.</summary>
    public void WriteCpuUsage(string containerId, long usageMicroseconds, bool systemdDriver = true) =>
        File.WriteAllText(Path.Combine(ContainerDirectory(containerId, systemdDriver), "cpu.stat"), CpuStat(usageMicroseconds));

    /// <summary>Writes the root cgroup's cpu.stat: the CPU time of the whole host.</summary>
    public void WriteHostCpuUsage(long usageMicroseconds)
    {
        Directory.CreateDirectory(CgroupPath);
        File.WriteAllText(Path.Combine(CgroupPath, "cpu.stat"), CpuStat(usageMicroseconds));
    }

    private string ContainerDirectory(string containerId, bool systemdDriver)
    {
        var directory = systemdDriver
            ? Path.Combine(CgroupPath, "system.slice", $"docker-{containerId}.scope")
            : Path.Combine(CgroupPath, "docker", containerId);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string CpuStat(long usageMicroseconds) =>
        $"usage_usec {usageMicroseconds}\nuser_usec {usageMicroseconds}\nsystem_usec 0\nnr_periods 0\n";

    public void Dispose()
    {
        if (Directory.Exists(CgroupPath))
        {
            Directory.Delete(CgroupPath, recursive: true);
        }
    }
}
