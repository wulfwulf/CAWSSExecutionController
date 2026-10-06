namespace ExecutionController.Execution;

/// <summary>Writes content to a destination such as an HTTP response body.</summary>
public delegate Task ContentWriter(Stream destination, CancellationToken cancellationToken);

/// <summary>What a workload leaves behind (US 4.7): the files in its output volume, and its container's
/// stdout/stderr, which are never part of the volume.</summary>
public interface IWorkloadOutputStore
{
    /// <returns>A writer of the output volume's files as a zip, or null if the workload has no output volume.</returns>
    Task<ContentWriter?> FindOutputAsync(Guid workloadId, CancellationToken cancellationToken);

    /// <returns>A writer of the container's stdout and stderr, or null if the workload has no container.</returns>
    Task<ContentWriter?> FindLogsAsync(Guid workloadId, CancellationToken cancellationToken);
}
