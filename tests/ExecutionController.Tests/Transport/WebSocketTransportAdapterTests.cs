using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Transport;

/// <summary>Tests against LoopbackWebSocketServer, with a plain Channel as the outbox.</summary>
public sealed class WebSocketTransportAdapterTests
{
    private const string NeverConnectedUrl = "ws://127.0.0.1:1/never-connected";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConnectAsync_Secret_SendsItAsHandshakeHeader()
    {
        // Arrange
        const string secret = "super-secret-value";
        await using var server = new LoopbackWebSocketServer();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, secret);

        // Act
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        // Assert
        Assert.Equal(secret, server.LastHandshakeHeaders?["X-Execution-Controller-Secret"]);
    }

    [Fact]
    public async Task RunAsync_QueuedEvents_SendsThemInOrderAndEmptiesTheOutbox()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        await using var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var workloadId = Guid.NewGuid();
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Running));
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Completed));
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var first = Deserialize(await server.ReceiveTextAsync(Timeout));
        var second = Deserialize(await server.ReceiveTextAsync(Timeout));

        // Assert
        Assert.Equal(workloadId, first.WorkloadId);
        Assert.Equal([StatusCode.Running, StatusCode.Completed], new[] { first.StatusCode, second.StatusCode });
        Assert.Equal(0, outbox.Reader.Count);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>The Backend API reads the peak memory as peakMemoryMb (contracts.md).</summary>
    [Fact]
    public async Task RunAsync_EventWithPeakMemory_SendsItAsPeakMemoryMb()
    {
        // Arrange
        const int peakMemoryMb = 640;
        await using var server = new LoopbackWebSocketServer();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        await using var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Completed) with { PeakMemoryMb = peakMemoryMb });
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        using var sent = JsonDocument.Parse(await server.ReceiveTextAsync(Timeout));

        // Assert
        Assert.Equal(peakMemoryMb, sent.RootElement.GetProperty("peakMemoryMb").GetInt32());
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>What was sent may be cleaned up, so the cleanup learns about it.</summary>
    [Fact]
    public async Task RunAsync_EventSent_ReportsItAsDelivered()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var statusDelivery = new StatusDelivery();
        var delivered = new List<StatusChangedEvent>();
        statusDelivery.Delivered += (_, statusChangedEvent) => delivered.Add(statusChangedEvent);
        await using var adapter = CreateAdapter(outbox, server.WsUrl, statusDelivery: statusDelivery);
        await adapter.ConnectAsync(CancellationToken.None);
        var completed = NewEvent(Guid.NewGuid(), StatusCode.Completed);
        outbox.Writer.TryWrite(completed);
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        await server.ReceiveTextAsync(Timeout);
        await WaitUntilAsync(() => delivered.Count > 0);

        // Assert
        Assert.Equal([completed], delivered);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>An event that wasn't sent never lets the workload be cleaned up.</summary>
    [Fact]
    public async Task RunAsync_SendFails_ReportsNothingAsDelivered()
    {
        // Arrange
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Completed));
        var statusDelivery = new StatusDelivery();
        var delivered = new List<StatusChangedEvent>();
        statusDelivery.Delivered += (_, statusChangedEvent) => delivered.Add(statusChangedEvent);
        await using var adapter = CreateAdapter(outbox, NeverConnectedUrl, statusDelivery: statusDelivery);

        // Act
        await adapter.RunAsync(CancellationToken.None).WaitAsync(Timeout);

        // Assert
        Assert.Empty(delivered);
    }

    /// <summary>RunAsync notices a dropped connection even without anything to send.</summary>
    [Fact]
    public async Task RunAsync_ServerClosesTheConnection_ReturnsNormally()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);
        var runTask = adapter.RunAsync(CancellationToken.None);

        // Act
        await serverSocket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", CancellationToken.None);
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(runTask, completed);
        Assert.True(runTask.IsCompletedSuccessfully);
    }

    /// <summary>A connection dropped without a close handshake makes the pending receive throw; RunAsync
    /// logs it as lost and returns, so the hosted service reconnects.</summary>
    [Fact]
    public async Task RunAsync_ConnectionDropped_LogsItAsLostAndReturnsNormally()
    {
        // Arrange
        var logger = new CapturingLogger();
        await using var server = new LoopbackWebSocketServer();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, logger: logger);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        var runTask = adapter.RunAsync(CancellationToken.None);

        // Act
        server.DropConnection();
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(runTask, completed);
        Assert.True(runTask.IsCompletedSuccessfully);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Exception is not null);
    }

    /// <summary>A failed send ends this connection's run without losing the event, so the next
    /// connection sends it.</summary>
    [Fact]
    public async Task RunAsync_SendFails_KeepsTheEventInTheOutbox()
    {
        // Arrange
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Completed));
        await using var adapter = CreateAdapter(outbox, NeverConnectedUrl);

        // Act
        var runTask = adapter.RunAsync(CancellationToken.None);
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(runTask, completed);
        Assert.True(runTask.IsCompletedSuccessfully);
        Assert.Equal(1, outbox.Reader.Count);
    }

    [Fact]
    public async Task RunAsync_Cancelled_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Act
        var act = () => adapter.RunAsync(cancellationTokenSource.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
    }

    [Fact]
    public async Task DisposeAsync_NeverConnected_DoesNotThrow()
    {
        // Arrange
        var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), NeverConnectedUrl);

        // Act
        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        // Assert
        Assert.Null(exception);
    }

    /// <summary>The client socket still reports Open after the drop, so the close itself fails.</summary>
    [Fact]
    public async Task DisposeAsync_BrokenConnection_DoesNotThrow()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        server.DropConnection();

        // Act
        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        // Assert
        Assert.Null(exception);
    }

    private static WebSocketTransportAdapter CreateAdapter(
        Channel<StatusChangedEvent> outbox, string webSocketUrl, string secret = "shared-secret",
        StatusDelivery? statusDelivery = null, ILogger<WebSocketTransportAdapter>? logger = null) =>
        new(outbox.Reader,
            statusDelivery ?? new StatusDelivery(),
            Options.Create(new WebSocketTransportOptions { BackendWebSocketUrl = webSocketUrl, SharedSecret = secret }),
            logger ?? NullLogger<WebSocketTransportAdapter>.Instance);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private static StatusChangedEvent NewEvent(Guid workloadId, string statusCode) =>
        new(workloadId, statusCode, statusCode, DateTimeOffset.UtcNow);

    private static StatusChangedEvent Deserialize(string json) =>
        JsonSerializer.Deserialize<StatusChangedEvent>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private sealed class CapturingLogger : ILogger<WebSocketTransportAdapter>
    {
        private readonly List<(LogLevel Level, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, Exception? Exception)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add((logLevel, exception));
            }
        }
    }
}
