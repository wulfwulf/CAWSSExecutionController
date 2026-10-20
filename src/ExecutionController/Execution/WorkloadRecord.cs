namespace ExecutionController.Execution;

/// <summary>A finished workload's delivered final status, kept after its container is removed until its
/// output volume is deleted.</summary>
/// <param name="PeakMemoryMb">The peak memory sent with the final status; null if it wasn't known.</param>
public sealed record WorkloadRecord(
    Guid WorkloadId,
    DateTimeOffset FinishedAtUtc,
    string StatusCode,
    string StatusText,
    int? PeakMemoryMb = null);
