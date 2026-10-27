using Contracts;

namespace ExecutionController.Execution;

/// <summary>
/// Starts or adopts a workload: a new container only when <see cref="DiskSpaceGuard"/> allows it, and the
/// windows of whatever container results registered with <see cref="ExecutionWindowScheduler"/>.
/// </summary>
public sealed class WorkloadStarter(IWorkloadExecutor executor, ExecutionWindowScheduler scheduler, DiskSpaceGuard diskSpaceGuard)
{
    /// <param name="adoptOnly">Only adopt the workload's existing container, never create one.</param>
    /// <returns>Why the start was refused, or null if it went ahead.</returns>
    public async Task<DiskSpaceRefusal?> StartAsync(StartCommand command, bool adoptOnly, CancellationToken cancellationToken)
    {
        // Adopting an existing container needs no new disk space.
        if (!adoptOnly && await diskSpaceGuard.CheckAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        var handle = adoptOnly
            ? await executor.AdoptAsync(command, cancellationToken)
            : await executor.StartAsync(command, cancellationToken);
        if (!string.IsNullOrEmpty(handle.ContainerId))
        {
            // Only registered once a container exists, so a failed start isn't resumed later.
            scheduler.Register(command.WorkloadId, command.ExecutionWindows);
        }

        return null;
    }
}
