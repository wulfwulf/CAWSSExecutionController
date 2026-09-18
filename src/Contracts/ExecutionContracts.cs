namespace Contracts;

public sealed record ExecutionWindow(DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed record StartCommand(
    Guid WorkloadId,
    string DockerImage,
    int VCpu,
    int RamMb,
    IReadOnlyList<ExecutionWindow> ExecutionWindows);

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

public sealed record StatusChangedEvent(
    Guid WorkloadId,
    string StatusCode,
    string StatusText,
    DateTimeOffset TimestampUtc);
