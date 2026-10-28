namespace ExecutionController.Logging;

/// <summary>Log document (docs/architecture/database-schema.md), same shape as Backend API's.</summary>
public sealed record LogEntry(
    string WorkloadId,
    DateTimeOffset TimestampUtc,
    string Level,
    string Source,
    string Message);

/// <summary>Named LogSeverity (not LogLevel) to avoid colliding with Microsoft.Extensions.Logging.LogLevel.</summary>
public static class LogSeverity
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";
}

/// <summary>Execution Controller's log database in the shared CouchDB instance. Used for
/// troubleshooting, never as a source of system data.</summary>
public interface ILogRepository
{
    Task WriteAsync(LogEntry entry, CancellationToken cancellationToken);

    /// <summary>Deletes every entry with a timestamp before <paramref name="cutoff"/>.</summary>
    /// <returns>How many entries were deleted.</returns>
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}
