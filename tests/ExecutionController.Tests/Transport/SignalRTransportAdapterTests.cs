using System.Text;
using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Transport;

/// <summary>Tests against LoopbackHubServer, a real SignalR hub, with a plain Channel as the outbox.</summary>
public sealed class SignalRTransportAdapterTests
{
    private const string NeverConnectedUrl = "ws://127.0.0.1:1/never-connected";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConnectAsync_Secret_SendsItAsHandshakeHeader()
    {
        // Arrange
        const string secret = "super-secret-value";
        await using var server = await LoopbackHubServer.StartAsync();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, secret);

        // Act
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        // Assert
        Assert.Equal(secret, server.LastHandshakeHeaders?["X-Execution-Controller-Secret"]);
    }

    [Fact]
    public async Task RunAsync_QueuedEvents_ReportsThemInOrderAndEmptiesTheOutbox()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        await using var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var workloadId = Guid.NewGuid();
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Running));
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Completed));
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var first = await server.ReceiveStatusAsync(Timeout);
        var second = await server.ReceiveStatusAsync(Timeout);
        await WaitUntilAsync(() => outbox.Reader.Count == 0);

        // Assert
        Assert.Equal(workloadId, first.WorkloadId);
        Assert.Equal([StatusCode.Running, StatusCode.Completed], new[] { first.StatusCode, second.StatusCode });
        Assert.Equal(0, outbox.Reader.Count);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>The hub binds the event to its own StatusChangedEvent, e.g. the peak memory (contracts.md).</summary>
    [Fact]
    public async Task RunAsync_EventWithEveryField_ReachesTheHubUnchanged()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        await using var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var statusChangedEvent = NewEvent(Guid.NewGuid(), StatusCode.Completed) with
        {
            ProgressPercent = 99.5m,
            PeakMemoryMb = 640,
            CpuSeconds = 120.5m,
            EnergyWh = 0.0833m,
        };
        outbox.Writer.TryWrite(statusChangedEvent);
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var received = await server.ReceiveStatusAsync(Timeout);

        // Assert
        Assert.Equal(statusChangedEvent, received);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>What the hub acknowledged may be cleaned up, so the cleanup learns about it.</summary>
    [Fact]
    public async Task RunAsync_HubAcknowledgesTheEvent_RemovesItAndReportsItAsDelivered()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var acknowledgement = new TaskCompletionSource();
        server.ReportStatusGate = acknowledgement.Task;
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var statusDelivery = new StatusDelivery();
        var delivered = new List<StatusChangedEvent>();
        statusDelivery.Delivered += (_, statusChangedEvent) => delivered.Add(statusChangedEvent);
        await using var adapter = CreateAdapter(outbox, server.WsUrl, statusDelivery: statusDelivery);
        await adapter.ConnectAsync(CancellationToken.None);
        var completed = NewEvent(Guid.NewGuid(), StatusCode.Completed);
        outbox.Writer.TryWrite(completed);
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        await server.ReceiveStatusAsync(Timeout);

        // Act
        acknowledgement.SetResult();
        await WaitUntilAsync(() => delivered.Count > 0);

        // Assert
        Assert.Equal([completed], delivered);
        Assert.Equal(0, outbox.Reader.Count);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>Having sent the event isn't enough: until the hub acknowledges it, it may still be lost.</summary>
    [Fact]
    public async Task RunAsync_EventNotAcknowledgedYet_KeepsItAndReportsNothingAsDelivered()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var acknowledgement = new TaskCompletionSource();
        server.ReportStatusGate = acknowledgement.Task;
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var statusDelivery = new StatusDelivery();
        var delivered = new List<StatusChangedEvent>();
        statusDelivery.Delivered += (_, statusChangedEvent) => delivered.Add(statusChangedEvent);
        await using var adapter = CreateAdapter(outbox, server.WsUrl, statusDelivery: statusDelivery);
        await adapter.ConnectAsync(CancellationToken.None);
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Completed));
        using var cancellationTokenSource = new CancellationTokenSource();

        // Act
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        await server.ReceiveStatusAsync(Timeout);
        await Task.Delay(200);

        // Assert
        Assert.Empty(delivered);
        Assert.Equal(1, outbox.Reader.Count);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
        acknowledgement.SetResult();
    }

    /// <summary>A connection lost before the acknowledgement ends this connection's run without losing the
    /// event, so the next connection reports it again.</summary>
    [Fact]
    public async Task RunAsync_ConnectionLostBeforeTheAcknowledgement_KeepsTheEventAndReturnsNormally()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var acknowledgement = new TaskCompletionSource();
        server.ReportStatusGate = acknowledgement.Task;
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var statusDelivery = new StatusDelivery();
        var delivered = new List<StatusChangedEvent>();
        statusDelivery.Delivered += (_, statusChangedEvent) => delivered.Add(statusChangedEvent);
        await using var adapter = CreateAdapter(outbox, server.WsUrl, statusDelivery: statusDelivery);
        await adapter.ConnectAsync(CancellationToken.None);
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Completed));
        var runTask = adapter.RunAsync(CancellationToken.None);
        await server.ReceiveStatusAsync(Timeout);

        // Act
        server.DropConnection();
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(runTask, completed);
        Assert.True(runTask.IsCompletedSuccessfully);
        Assert.Equal(1, outbox.Reader.Count);
        Assert.Empty(delivered);
        acknowledgement.SetResult();
    }

    /// <summary>An event that can't be reported stays queued and never lets the workload be cleaned up.</summary>
    [Fact]
    public async Task RunAsync_NotConnected_KeepsTheEventAndReportsNothingAsDelivered()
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
        Assert.Equal(1, outbox.Reader.Count);
        Assert.Empty(delivered);
    }

    /// <summary>RunAsync notices a closed connection even without anything to send.</summary>
    [Fact]
    public async Task RunAsync_HubClosesTheConnection_ReturnsNormally()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        var runTask = adapter.RunAsync(CancellationToken.None);

        // Act
        server.CloseConnection();
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(runTask, completed);
        Assert.True(runTask.IsCompletedSuccessfully);
    }

    /// <summary>A connection dropped without a close handshake is logged as closed and RunAsync returns, so the
    /// hosted service reconnects. Whether the SignalR client passes an exception along depends on how its
    /// transport notices the drop, so the warning is all that is asserted.</summary>
    [Fact]
    public async Task RunAsync_ConnectionDropped_LogsItAndReturnsNormally()
    {
        // Arrange
        var logger = new CapturingLogger();
        await using var server = await LoopbackHubServer.StartAsync();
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
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task RunAsync_Cancelled_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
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
    public async Task RunAsync_RequestFromBackendApi_SendsTheReply()
    {
        // Arrange
        var executor = new FakeWorkloadExecutor();
        await using var server = await LoopbackHubServer.StartAsync();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, executor: executor);
        await adapter.ConnectAsync(CancellationToken.None);
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var requestId = Guid.NewGuid();

        // Act
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Stop, requestId, WorkloadId: Guid.NewGuid()), Timeout);
        var reply = await server.ReceiveReplyAsync(Timeout);

        // Assert
        Assert.Equal(new ExecutionMessage(ExecutionMessageType.Reply, requestId, Result: ExecutionReplyResult.Accepted), reply);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>A report waiting for its acknowledgement holds up neither the requests nor their replies.</summary>
    [Fact]
    public async Task RunAsync_RequestWhileAReportAwaitsItsAcknowledgement_SendsTheReply()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var acknowledgement = new TaskCompletionSource();
        server.ReportStatusGate = acknowledgement.Task;
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        await using var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Running));
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        await server.ReceiveStatusAsync(Timeout);
        var requestId = Guid.NewGuid();

        // Act
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Stop, requestId, WorkloadId: Guid.NewGuid()), Timeout);
        var reply = await server.ReceiveReplyAsync(Timeout);

        // Assert
        Assert.Equal(requestId, reply.RequestId);
        Assert.Equal(1, outbox.Reader.Count);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
        acknowledgement.SetResult();
    }

    /// <summary>A "read" is answered with the hub method Chunk: the request's id and the raw data.</summary>
    [Fact]
    public async Task RunAsync_ReadRequestForAnOpenDownload_SendsTheChunk()
    {
        // Arrange
        const string content = "zip bytes";
        var workloadId = Guid.NewGuid();
        var outputStore = new FakeWorkloadOutputStore();
        outputStore.Outputs[workloadId] = content;
        await using var server = await LoopbackHubServer.StartAsync();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, outputStore: outputStore);
        await adapter.ConnectAsync(CancellationToken.None);
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var requestId = Guid.NewGuid();
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Output, requestId, WorkloadId: workloadId), Timeout);
        var found = await server.ReceiveReplyAsync(Timeout);

        // Act
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Read, requestId), Timeout);
        var chunk = await server.ReceiveChunkAsync(Timeout);
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Read, requestId), Timeout);
        var end = await server.ReceiveChunkAsync(Timeout);

        // Assert
        Assert.Equal(ExecutionReplyResult.Found, found.Result);
        Assert.Equal((requestId, content), (chunk.RequestId, Encoding.UTF8.GetString(chunk.Data)));
        Assert.Equal((requestId, 0), (end.RequestId, end.Data.Length));
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>R.2: a "Request" that isn't one (SignalR drops what doesn't bind to ExecutionMessage), or one that
    /// gets no answer, doesn't end the connection.</summary>
    [Theory]
    [InlineData("not a request")]
    [InlineData(null)]
    [InlineData(ExecutionMessageType.Cancel)]
    public async Task RunAsync_RequestWithoutAnAnswer_GoesOnAnsweringTheNextRequest(string? request)
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        await using var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        var requestId = Guid.NewGuid();
        await server.SendRequestAsync(
            request == ExecutionMessageType.Cancel ? new ExecutionMessage(ExecutionMessageType.Cancel, Guid.NewGuid()) : request,
            Timeout);

        // Act
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Stop, requestId, WorkloadId: Guid.NewGuid()), Timeout);
        var reply = await server.ReceiveReplyAsync(Timeout);

        // Assert
        Assert.Equal(requestId, reply.RequestId);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    /// <summary>A request that finishes after its connection is gone only logs that its answer was lost.</summary>
    [Fact]
    public async Task RunAsync_RequestFinishesAfterTheConnectionWasDisposed_LogsAWarning()
    {
        // Arrange
        var stopGate = new TaskCompletionSource();
        var executor = new FakeWorkloadExecutor { StopGate = stopGate.Task };
        var logger = new CapturingLogger();
        await using var server = await LoopbackHubServer.StartAsync();
        var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, logger: logger, executor: executor);
        await adapter.ConnectAsync(CancellationToken.None);
        var runTask = adapter.RunAsync(CancellationToken.None);
        await server.SendRequestAsync(new ExecutionMessage(ExecutionMessageType.Stop, Guid.NewGuid(), WorkloadId: Guid.NewGuid()), Timeout);
        await WaitUntilAsync(() => executor.StopCalls.Count == 1);
        server.DropConnection();
        await runTask.WaitAsync(Timeout);
        await adapter.DisposeAsync();
        var warningsBefore = logger.Entries.Count(entry => entry.Level == LogLevel.Warning);

        // Act
        stopGate.SetResult();
        await WaitUntilAsync(() => logger.Entries.Count(entry => entry.Level == LogLevel.Warning) > warningsBefore);

        // Assert
        Assert.Contains(logger.Entries.Skip(warningsBefore), entry => entry.Level == LogLevel.Warning && entry.Exception is not null);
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

    [Fact]
    public async Task DisposeAsync_BrokenConnection_DoesNotThrow()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var adapter = CreateAdapter(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        server.DropConnection();

        // Act
        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        // Assert
        Assert.Null(exception);
    }

    /// <summary>The hosted service disposes the adapter before reconnecting, so this mustn't wait for the hub.</summary>
    [Fact]
    public async Task DisposeAsync_WhileAReportAwaitsItsAcknowledgement_CompletesWithoutWaitingForIt()
    {
        // Arrange
        await using var server = await LoopbackHubServer.StartAsync();
        var acknowledgement = new TaskCompletionSource();
        server.ReportStatusGate = acknowledgement.Task;
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var adapter = CreateAdapter(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        outbox.Writer.TryWrite(NewEvent(Guid.NewGuid(), StatusCode.Running));
        using var cancellationTokenSource = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cancellationTokenSource.Token);
        await server.ReceiveStatusAsync(Timeout);
        await cancellationTokenSource.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        // Act
        var disposeTask = adapter.DisposeAsync().AsTask();
        var completed = await Task.WhenAny(disposeTask, Task.Delay(Timeout));

        // Assert
        Assert.Same(disposeTask, completed);
        Assert.Equal(1, outbox.Reader.Count);
        acknowledgement.SetResult();
    }

    private static SignalRTransportAdapter CreateAdapter(
        Channel<StatusChangedEvent> outbox, string hubUrl, string secret = "shared-secret",
        StatusDelivery? statusDelivery = null, ILogger<SignalRTransportAdapter>? logger = null,
        FakeWorkloadExecutor? executor = null, FakeWorkloadOutputStore? outputStore = null) =>
        new(outbox.Reader,
            statusDelivery ?? new StatusDelivery(),
            CreateRequestHandler(executor ?? new FakeWorkloadExecutor(), outputStore ?? new FakeWorkloadOutputStore()),
            Options.Create(new WebSocketTransportOptions { BackendWebSocketUrl = hubUrl, SharedSecret = secret }),
            logger ?? NullLogger<SignalRTransportAdapter>.Instance);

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

    private static ExecutionRequestHandler CreateRequestHandler(FakeWorkloadExecutor executor, FakeWorkloadOutputStore outputStore) =>
        new(new WorkloadStarter(
                executor,
                new ExecutionWindowScheduler(executor, TimeProvider.System, new FakeWorkloadProgressReader(),
                    Options.Create(new ExecutionWindowSchedulerOptions()), NullLogger<ExecutionWindowScheduler>.Instance),
                new DiskSpaceGuard(Options.Create(new DiskSpaceGuardOptions()), NullLogger<DiskSpaceGuard>.Instance, _ => long.MaxValue)),
            executor,
            outputStore,
            NullLogger<ExecutionRequestHandler>.Instance);

    private sealed class CapturingLogger : ILogger<SignalRTransportAdapter>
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
