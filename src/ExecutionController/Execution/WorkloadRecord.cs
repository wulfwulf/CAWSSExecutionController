namespace ExecutionController.Execution;

/// <summary>A finished workload's delivered final status, kept after its container is removed until its
/// output volume is deleted.</summary>
public sealed record WorkloadRecord(
    Guid WorkloadId,
    DateTimeOffset FinishedAtUtc,
    string StatusCode,
    string StatusText);
