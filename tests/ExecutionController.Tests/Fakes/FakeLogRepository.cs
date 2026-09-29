using System.Collections.Concurrent;
using ExecutionController.Logging;

namespace ExecutionController.Tests.Fakes;

/// <summary>In-memory fake of ILogRepository.</summary>
public sealed class FakeLogRepository : ILogRepository
{
    public ConcurrentQueue<LogEntry> WrittenEntries { get; } = new();

    public Task WriteAsync(LogEntry entry, CancellationToken ct)
    {
        WrittenEntries.Enqueue(entry);
        return Task.CompletedTask;
    }
}
