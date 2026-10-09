using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

public sealed class FakeWorkloadProgressReader : IWorkloadProgressReader
{
    public decimal? Progress { get; set; }

    /// <summary>When set, reads fail with this instead of returning <see cref="Progress"/>.</summary>
    public Exception? Failure { get; set; }

    public Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken cancellationToken) =>
        Failure is null ? Task.FromResult(Progress) : Task.FromException<decimal?>(Failure);
}
