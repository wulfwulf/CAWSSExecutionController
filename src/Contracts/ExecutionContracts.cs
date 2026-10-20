namespace Contracts;

public sealed record ExecutionWindow(DateTimeOffset StartUtc, DateTimeOffset EndUtc);

/// <param name="OutputPath">Where the workload's output volume is mounted in its container (US 4.7); null
/// means <see cref="OutputVolume.DefaultPath"/>.</param>
public sealed record StartCommand(
    Guid WorkloadId,
    string DockerImage,
    decimal VCpu,
    int RamMb,
    IReadOnlyList<ExecutionWindow> ExecutionWindows,
    string? OutputPath = null);

public static class OutputVolume
{
    public const string DefaultPath = "/data/output";
}

public sealed record ExecutionHandle(Guid WorkloadId, string ContainerId);

public static class StatusCode
{
    public const string Created = "created";
    public const string Scheduled = "scheduled";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

/// <summary>Sent on every status change. While a workload runs past its last planned window it is also
/// re-sent periodically as "running", so the Backend API can re-estimate the finish time.</summary>
/// <param name="ProgressPercent">0-100 as reported by the workload itself (see contracts.md). Only set on
/// the periodic reports after the last planned window; null otherwise.</param>
public sealed record StatusChangedEvent(
    Guid WorkloadId,
    string StatusCode,
    string StatusText,
    DateTimeOffset TimestampUtc,
    decimal? ProgressPercent = null,
    int? PeakMemoryMb = null);
