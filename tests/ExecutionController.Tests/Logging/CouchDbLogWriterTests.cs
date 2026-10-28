using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;

namespace ExecutionController.Tests.Logging;

public class CouchDbLogWriterTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecuteAsync_QueuedEntries_WritesThemInOrder()
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logRepository = new FakeLogRepository();
        using var writer = new CouchDbLogWriter(queue, logRepository);
        queue.Enqueue(Entry("first"));
        queue.Enqueue(Entry("second"));

        // Act
        await writer.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => logRepository.WrittenEntries.Count == 2);
        await writer.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["first", "second"], logRepository.WrittenEntries.Select(entry => entry.Message));
    }

    [Fact]
    public async Task StopAsync_WhileWaitingForEntries_Completes()
    {
        // Arrange
        using var writer = new CouchDbLogWriter(new CouchDbLogQueue(), new FakeLogRepository());
        await writer.StartAsync(CancellationToken.None);

        // Act
        var stop = writer.StopAsync(CancellationToken.None);

        // Assert
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5))));
    }

    private static LogEntry Entry(string message) => new("n/a", Now, LogSeverity.Info, "execution-controller", message);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
