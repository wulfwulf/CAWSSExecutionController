using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Execution;

/// <summary>Scans the stdout of the workload's newest container for its progress lines. Any failure
/// means "not reported".</summary>
public sealed class ContainerLogProgressReader(
    IContainerOperations containers,
    ILogger<ContainerLogProgressReader> logger) : IWorkloadProgressReader
{
    public async Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken ct)
    {
        try
        {
            var containerId = await containers.FindNewestWorkloadContainerIdAsync(workloadId, ct);
            if (containerId is null)
            {
                return null;
            }

            using var logs = await containers.GetContainerLogsAsync(
                containerId, tty: false, new ContainerLogsParameters { ShowStdout = true }, ct);
            using var scanner = new ProgressLineScanner();
            await logs.CopyOutputToAsync(Stream.Null, scanner, Stream.Null, ct);
            scanner.Flush();
            return scanner.LatestPercent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read progress for workload {WorkloadId}", workloadId);
            return null;
        }
    }
}
