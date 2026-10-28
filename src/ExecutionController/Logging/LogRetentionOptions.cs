namespace ExecutionController.Logging;

/// <summary>How long log entries are kept in CouchDB (LOG_RETENTION_DAYS) and how often old ones are deleted
/// (config section "LogRetention").</summary>
public sealed class LogRetentionOptions
{
    public const string SectionName = "LogRetention";

    public int RetentionDays { get; set; } = 30;

    public int SweepIntervalHours { get; set; } = 24;
}
