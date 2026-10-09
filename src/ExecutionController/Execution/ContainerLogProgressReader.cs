using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Execution;

/// <summary>Scans the stdout of the workload's newest container for its progress lines. Any failure
/// means "not reported".</summary>
public sealed class ContainerLogProgressReader(
    IContainerOperations containers,
    ILogger<ContainerLogProgressReader> logger) : IWorkloadProgressReader
{
    public async Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        try
        {
            var containerId = await containers.FindNewestWorkloadContainerIdAsync(workloadId, cancellationToken);
            if (containerId is null)
            {
                return null;
            }

            using var logs = await containers.GetContainerLogsAsync(
                containerId, tty: false, new ContainerLogsParameters { ShowStdout = true }, cancellationToken);
            using var scanner = new ProgressLineScanner();
            await logs.CopyOutputToAsync(Stream.Null, scanner, Stream.Null, cancellationToken);
            scanner.Flush();
            return scanner.LatestPercent;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read progress for workload {WorkloadId}", workloadId);
            return null;
        }
    }
}
