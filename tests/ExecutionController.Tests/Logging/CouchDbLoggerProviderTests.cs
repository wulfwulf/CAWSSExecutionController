using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExecutionController.Tests.Logging;

public class CouchDbLoggerProviderTests
{
    private const string OwnCategory = "ExecutionController.Execution.WorkloadCleanup";
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Log_OwnCategory_QueuesTheFormattedMessage()
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logger = CreateProvider(queue).CreateLogger(OwnCategory);

        // Act
        logger.LogInformation("Deleted the output of {Count} workloads", 2);

        // Assert
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal(
            new LogEntry(CouchDbLoggerProvider.NoWorkloadId, Now, LogSeverity.Info, "execution-controller", "Deleted the output of 2 workloads"),
            entry);
    }

    [Fact]
    public void Log_MessageWithAWorkloadIdParameter_UsesItAsTheWorkloadId()
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logger = CreateProvider(queue).CreateLogger(OwnCategory);
        var workloadId = Guid.NewGuid();

        // Act
        logger.LogInformation("Removed the container of workload {WorkloadId}", workloadId);

        // Assert
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal(workloadId.ToString(), entry.WorkloadId);
    }

    [Fact]
    public void Log_WithAnException_AppendsItsTypeAndMessage()
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logger = CreateProvider(queue).CreateLogger(OwnCategory);

        // Act
        logger.LogError(new IOException("disk full"), "Sweeping expired output volumes failed");

        // Assert
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal("Sweeping expired output volumes failed (IOException: disk full)", entry.Message);
    }

    [Theory]
    [InlineData(LogLevel.Information, LogSeverity.Info)]
    [InlineData(LogLevel.Warning, LogSeverity.Warning)]
    [InlineData(LogLevel.Error, LogSeverity.Error)]
    [InlineData(LogLevel.Critical, LogSeverity.Error)]
    public void Log_ForwardedLevel_MapsToTheSeverity(LogLevel level, string expectedSeverity)
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logger = CreateProvider(queue).CreateLogger(OwnCategory);

        // Act
        logger.Log(level, "Something happened");

        // Assert
        Assert.True(queue.Reader.TryRead(out var entry));
        Assert.Equal(expectedSeverity, entry.Level);
    }

    [Theory]
    [InlineData(LogLevel.Trace)]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.None)]
    public void Log_LevelNotForwarded_QueuesNothing(LogLevel level)
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var logger = CreateProvider(queue).CreateLogger(OwnCategory);

        // Act
        logger.Log(level, "Docker stats failed");

        // Assert
        Assert.False(queue.Reader.TryRead(out _));
    }

    /// <summary>Framework categories, and the log repository's own failures, which would loop back.</summary>
    [Theory]
    [InlineData("Microsoft.Hosting.Lifetime")]
    [InlineData("System.Net.Http.HttpClient.ILogRepository.LogicalHandler")]
    [InlineData("ExecutionController.Logging.CouchDbLogRepository")]
    public void CreateLogger_CategoryNotForwarded_ReturnsTheNullLogger(string category)
    {
        // Arrange
        var provider = CreateProvider(new CouchDbLogQueue());

        // Act
        var logger = provider.CreateLogger(category);

        // Assert
        Assert.Same(NullLogger.Instance, logger);
    }

    [Fact]
    public void BeginScope_OwnCategory_ReturnsNoScope()
    {
        // Arrange
        var logger = CreateProvider(new CouchDbLogQueue()).CreateLogger(OwnCategory);

        // Act
        var scope = logger.BeginScope("workload");

        // Assert
        Assert.Null(scope);
    }

    [Fact]
    public void Dispose_Always_LeavesTheQueueOpen()
    {
        // Arrange
        var queue = new CouchDbLogQueue();
        var provider = CreateProvider(queue);

        // Act
        provider.Dispose();

        // Assert
        Assert.False(queue.Reader.Completion.IsCompleted);
    }

    private static CouchDbLoggerProvider CreateProvider(CouchDbLogQueue queue) => new(queue, new ManualTimeProvider(Now));
}
