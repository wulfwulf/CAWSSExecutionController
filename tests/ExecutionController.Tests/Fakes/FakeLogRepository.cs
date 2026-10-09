using System.Collections.Concurrent;
using ExecutionController.Logging;

namespace ExecutionController.Tests.Fakes;

/// <summary>In-memory fake of ILogRepository.</summary>
public sealed class FakeLogRepository : ILogRepository
{
    public ConcurrentQueue<LogEntry> WrittenEntries { get; } = new();

    /// <summary>When set, WriteAsync throws it instead of storing the entry.</summary>
    public Exception? Failure { get; set; }

    public Task WriteAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        WrittenEntries.Enqueue(entry);
        return Task.CompletedTask;
    }
}
