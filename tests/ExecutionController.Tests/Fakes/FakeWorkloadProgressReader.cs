using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

public sealed class FakeWorkloadProgressReader : IWorkloadProgressReader
{
    public decimal? Progress { get; set; }

    public Task<decimal?> ReadProgressPercentAsync(Guid workloadId, CancellationToken ct) => Task.FromResult(Progress);
}
