namespace ExecutionController.Execution;

/// <summary>Naming of a workload's output volume (US 4.2), the Docker volume mounted at its OutputPath.</summary>
public static class WorkloadOutputVolume
{
    public static string NameFor(Guid workloadId) => $"cawss-output-{workloadId}";
}
