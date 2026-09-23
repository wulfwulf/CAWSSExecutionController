using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Contracts;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// WebSocketTransportAdapter is the thin send-only translation layer described in CLAUDE.md §9's
/// mitigation: it must have zero Docker/orchestration knowledge, only relay queued StatusChangedEvents
/// onto the wire. Tested against a real loopback WebSocket server (LoopbackWebSocketServer, built from
/// BCL types only) instead of a live Backend API, with a plain Channel standing in for the outbox that
/// ExecutionControllerHostedService owns.
/// </summary>
public sealed class WebSocketTransportAdapterTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static WebSocketTransportAdapter CreateSut(
        Channel<StatusChangedEvent> outbox, string wsUrl, string secret = "shared-secret") =>
        new(outbox.Reader,
            Options.Create(new WebSocketTransportOptions { BackendWebSocketUrl = wsUrl, SharedSecret = secret }),
            NullLogger<WebSocketTransportAdapter>.Instance);

    private static StatusChangedEvent NewEvent(Guid workloadId, string statusCode = StatusCode.Running) =>
        new(workloadId, statusCode, "x", DateTimeOffset.UtcNow);

    [Fact]
    public async Task ConnectAsync_SendsTheSharedSecretAsAHandshakeHeader()
    {
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateSut(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl, secret: "super-secret-value");

        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        Assert.Equal("super-secret-value", server.LastHandshakeHeaders?["X-Execution-Controller-Secret"]);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_SendsQueuedEventsInOrder_AndRemovesThemFromTheOutbox()
    {
        await using var server = new LoopbackWebSocketServer();
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var adapter = CreateSut(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);

        var workloadId = Guid.NewGuid();
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Running));
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Completed));

        using var cts = new CancellationTokenSource();
        var runTask = adapter.RunAsync(cts.Token);

        var first = Deserialize(await server.ReceiveTextAsync(Timeout));
        var second = Deserialize(await server.ReceiveTextAsync(Timeout));
        Assert.Equal(workloadId, first.WorkloadId);
        Assert.Equal(StatusCode.Running, first.StatusCode);
        Assert.Equal(StatusCode.Completed, second.StatusCode);
        Assert.Equal(0, outbox.Reader.Count);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_ReturnsNormally_WhenTheServerDropsTheConnection_EvenWithNothingToSend()
    {
        // The actual bug (23/09/2026): with nothing receiving, a dropped connection was only noticed on
        // the next send - which then lost that event. RunAsync must notice on its own.
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateSut(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        var runTask = adapter.RunAsync(CancellationToken.None);
        await serverSocket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", CancellationToken.None);

        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));
        Assert.Same(runTask, completed);
        await runTask; // must complete normally, not throw
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_WhenSendFails_KeepsTheEventInTheOutbox_ForTheNextConnection()
    {
        var outbox = Channel.CreateUnbounded<StatusChangedEvent>();
        var workloadId = Guid.NewGuid();
        outbox.Writer.TryWrite(NewEvent(workloadId, StatusCode.Completed));

        // Never connected: SendAsync throws, which must end this connection's run without losing the event.
        var brokenAdapter = CreateSut(outbox, "ws://127.0.0.1:1/never-connected");
        var runTask = brokenAdapter.RunAsync(CancellationToken.None);
        var completed = await Task.WhenAny(runTask, Task.Delay(Timeout));
        Assert.Same(runTask, completed);
        await runTask;
        await brokenAdapter.DisposeAsync();
        Assert.Equal(1, outbox.Reader.Count);

        // The next connection delivers it.
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateSut(outbox, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var secondRun = adapter.RunAsync(cts.Token);

        var received = Deserialize(await server.ReceiveTextAsync(Timeout));
        Assert.Equal(workloadId, received.WorkloadId);
        Assert.Equal(StatusCode.Completed, received.StatusCode);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondRun);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_ThrowsWhenCancelled()
    {
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateSut(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.RunAsync(cts.Token));
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WhenNeverConnected_DoesNotThrow()
    {
        var adapter = CreateSut(Channel.CreateUnbounded<StatusChangedEvent>(), "ws://127.0.0.1:1/never-connected");

        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task DisposeAsync_WhenCloseFails_SwallowsTheException()
    {
        // The DisposeAsync doc comment calls this "best-effort close during shutdown" - if the
        // connection is already broken, CloseAsync throwing must not prevent cleanup or escape to the
        // caller (this runs during host shutdown, so it must never itself become a crash).
        await using var server = new LoopbackWebSocketServer();
        var adapter = CreateSut(Channel.CreateUnbounded<StatusChangedEvent>(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // connection is now broken, but the client socket still reports Open
        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    private static StatusChangedEvent Deserialize(string json) =>
        JsonSerializer.Deserialize<StatusChangedEvent>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}
