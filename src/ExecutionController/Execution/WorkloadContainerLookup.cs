using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Execution;

/// <summary>Finds a workload's Docker objects by the label that carries its id.</summary>
public static class WorkloadContainerLookup
{
    /// <summary>Label on workload containers and output volumes; its value is the workload id.</summary>
    public const string WorkloadIdLabel = "workload-id";

    /// <summary>The workload's newest container, found by its label, or null if it has none.</summary>
    public static async Task<string?> FindNewestWorkloadContainerIdAsync(
        this IContainerOperations containers, Guid workloadId, CancellationToken cancellationToken) =>
        (await containers.FindWorkloadContainerIdsAsync(workloadId, cancellationToken)).FirstOrDefault();

    /// <summary>All of the workload's containers, found by their label, newest first.</summary>
    public static async Task<IReadOnlyList<string>> FindWorkloadContainerIdsAsync(
        this IContainerOperations containers, Guid workloadId, CancellationToken cancellationToken)
    {
        var workloadContainers = await containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{WorkloadIdLabel}={workloadId}"] = true },
            },
        }, cancellationToken);

        return workloadContainers.OrderByDescending(container => container.Created).Select(container => container.ID).ToList();
    }
}
