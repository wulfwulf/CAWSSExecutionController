namespace ExecutionController.Logging;

/// <summary>Document shape fixed by docs/architecture/database-schema.md's CouchDB section — identical
/// in Backend API's and Execution Controller's own (separate) log instances.</summary>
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

/// <summary>Execution Controller's own database in the shared CouchDB instance (database-schema.md: "one
/// shared instance, two separate databases"). Used for troubleshooting/audit (R.2, R.3 verification), never
/// as a source of system data.</summary>
public interface ILogRepository
{
    Task WriteAsync(LogEntry entry, CancellationToken ct);
}
