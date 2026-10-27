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
/// <param name="PeakMemoryMb">The container's peak memory use in MB. Only set on the final
/// "completed"/"failed" event; null otherwise or when unknown.</param>
public sealed record StatusChangedEvent(
    Guid WorkloadId,
    string StatusCode,
    string StatusText,
    DateTimeOffset TimestampUtc,
    decimal? ProgressPercent = null,
    int? PeakMemoryMb = null);

/// <summary>The kinds of text message on the WebSocket connection the Execution Controller opens to the
/// Backend API (contracts.md). Start, Stop, Output, Logs, Read and Cancel go to the Execution Controller;
/// Status and Reply come back.</summary>
public static class ExecutionMessageType
{
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Output = "output";
    public const string Logs = "logs";
    public const string Read = "read";
    public const string Cancel = "cancel";
    public const string Status = "status";
    public const string Reply = "reply";
}

/// <summary>One text message on the connection; which fields are set depends on <see cref="Type"/>.</summary>
/// <param name="RequestId">Pairs a request with its reply, and a download with its chunks.</param>
/// <param name="AdoptOnly">For "start": only adopt the workload's existing container, never create one.</param>
/// <param name="Result">For "reply": one of <see cref="ExecutionReplyResult"/>.</param>
/// <param name="Detail">For "reply": why a request was refused or failed.</param>
public sealed record ExecutionMessage(
    string Type,
    Guid? RequestId = null,
    StartCommand? Command = null,
    bool AdoptOnly = false,
    Guid? WorkloadId = null,
    StatusChangedEvent? Event = null,
    string? Result = null,
    string? Detail = null);

public static class ExecutionReplyResult
{
    public const string Accepted = "accepted";

    /// <summary>Too little free disk space for output volumes; no container was created.</summary>
    public const string InsufficientStorage = "insufficient-storage";

    /// <summary>The free disk space couldn't be read; no container was created.</summary>
    public const string DiskSpaceUnknown = "disk-space-unknown";

    /// <summary>An "output"/"logs" download follows as chunks.</summary>
    public const string Found = "found";

    /// <summary>Nothing stored for the workload, whether not yet or no longer.</summary>
    public const string NotFound = "not-found";

    public const string Failed = "failed";
}

/// <summary>A binary message carrying part of a download: the request's id (16 bytes) and then the data.
/// No data marks the end of the download.</summary>
public static class ExecutionChunk
{
    public const int HeaderLength = 16;

    /// <summary>Size of the data in one chunk at most.</summary>
    public const int MaxDataLength = 64 * 1024;

    public static byte[] Encode(Guid requestId, ReadOnlySpan<byte> data)
    {
        var message = new byte[HeaderLength + data.Length];
        requestId.TryWriteBytes(message);
        data.CopyTo(message.AsSpan(HeaderLength));
        return message;
    }

    /// <returns>false if the message is too short to hold a request id.</returns>
    public static bool TryDecode(ReadOnlyMemory<byte> message, out Guid requestId, out ReadOnlyMemory<byte> data)
    {
        if (message.Length < HeaderLength)
        {
            requestId = Guid.Empty;
            data = ReadOnlyMemory<byte>.Empty;
            return false;
        }

        requestId = new Guid(message.Span[..HeaderLength]);
        data = message[HeaderLength..];
        return true;
    }
}
