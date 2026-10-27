using ExecutionController.Logging;

namespace ExecutionController.Tests.Logging;

public class CouchDbLogQueueTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    /// <summary>An unreachable CouchDB can't exhaust memory: the oldest entries go first.</summary>
    [Fact]
    public void Enqueue_QueueFull_DropsTheOldestEntry()
    {
        // Arrange
        var queue = FilledQueue();

        // Act
        queue.Enqueue(Entry("newest"));

        // Assert
        Assert.True(queue.Reader.TryRead(out var oldest));
        Assert.Equal("entry 1", oldest.Message);
    }

    /// <summary>A queue holding Capacity entries, "entry 0" the oldest.</summary>
    private static CouchDbLogQueue FilledQueue()
    {
        var queue = new CouchDbLogQueue();
        foreach (var index in Enumerable.Range(0, CouchDbLogQueue.Capacity))
        {
            queue.Enqueue(Entry($"entry {index}"));
        }

        return queue;
    }

    private static LogEntry Entry(string message) => new("n/a", Now, LogSeverity.Info, "execution-controller", message);
}
