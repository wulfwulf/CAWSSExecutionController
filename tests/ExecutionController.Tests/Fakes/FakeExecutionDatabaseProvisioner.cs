using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>Avoids exercising real Docker.DotNet container creation for the Execution Database in
/// tests that only care about workload container behavior (Pause/Resume/Stop, R.2 isolation, etc.).</summary>
public sealed class FakeExecutionDatabaseProvisioner : IExecutionDatabaseProvisioner
{
    public Func<Guid, ExecutionDatabaseHandle> OnProvision { get; set; } =
        workloadId => new ExecutionDatabaseHandle($"execdb-{workloadId}", "Host=fake;Port=5432;Database=execution_db");

    public List<Guid> ProvisionedWorkloadIds { get; } = [];

    public Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct)
    {
        ProvisionedWorkloadIds.Add(workloadId);
        return Task.FromResult(OnProvision(workloadId));
    }
}
