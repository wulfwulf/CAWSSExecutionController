using Microsoft.Extensions.Hosting;

namespace ExecutionController.Logging;

/// <summary>Writes the entries <see cref="CouchDbLoggerProvider"/> queues to the log database, in order.</summary>
public sealed class CouchDbLogWriter(CouchDbLogQueue queue, ILogRepository logRepository) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ends by throwing OperationCanceledException on shutdown; the queue is never completed.
        while (true)
        {
            var entry = await queue.Reader.ReadAsync(stoppingToken);
            // CouchDbLogRepository never throws; it logs its own failures.
            await logRepository.WriteAsync(entry, CancellationToken.None);
        }
    }
}
