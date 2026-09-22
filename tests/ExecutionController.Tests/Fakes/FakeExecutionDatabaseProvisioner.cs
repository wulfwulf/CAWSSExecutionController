using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>Avoids exercising real Postgres schema/role provisioning for the Execution Database in
/// tests that only care about workload container behavior (Pause/Resume/Stop, R.2 isolation, etc.).</summary>
public sealed class FakeExecutionDatabaseProvisioner : IExecutionDatabaseProvisioner
{
    public Func<Guid, ExecutionDatabaseHandle> OnProvision { get; set; } =
        workloadId => new ExecutionDatabaseHandle($"Host=fake;Port=5432;Database=CAWSS;Username=execdb_user_{workloadId:N}");

    public List<Guid> ProvisionedWorkloadIds { get; } = [];

    public Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct)
    {
        ProvisionedWorkloadIds.Add(workloadId);
        return Task.FromResult(OnProvision(workloadId));
    }
}
