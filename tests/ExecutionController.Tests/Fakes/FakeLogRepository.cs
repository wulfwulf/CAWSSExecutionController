using System.Collections.Concurrent;
using ExecutionController.Logging;

namespace ExecutionController.Tests.Fakes;

/// <summary>Hand-written fake ILogRepository - avoids a real CouchDB instance for tests that only
/// care about the Transport layer mirroring StatusChanged events into the log.</summary>
public sealed class FakeLogRepository : ILogRepository
{
    public ConcurrentQueue<LogEntry> WrittenEntries { get; } = new();

    public Task WriteAsync(LogEntry entry, CancellationToken ct)
    {
        WrittenEntries.Enqueue(entry);
        return Task.CompletedTask;
    }
}
