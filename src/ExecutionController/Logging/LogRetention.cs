using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Logging;

/// <summary>Deletes log entries older than <see cref="LogRetentionOptions.RetentionDays"/> at startup and then
/// every <see cref="LogRetentionOptions.SweepIntervalHours"/>.</summary>
public sealed class LogRetention(
    ILogRepository logRepository,
    IOptions<LogRetentionOptions> options,
    TimeProvider timeProvider,
    ILogger<LogRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ends by throwing OperationCanceledException on shutdown.
        while (true)
        {
            var cutoff = timeProvider.GetUtcNow().AddDays(-options.Value.RetentionDays);
            var deletedCount = await logRepository.DeleteOlderThanAsync(cutoff, stoppingToken);
            logger.LogInformation("Deleted {DeletedCount} log entries from before {Cutoff:O}", deletedCount, cutoff);
            await Task.Delay(TimeSpan.FromHours(options.Value.SweepIntervalHours), timeProvider, stoppingToken);
        }
    }
}
