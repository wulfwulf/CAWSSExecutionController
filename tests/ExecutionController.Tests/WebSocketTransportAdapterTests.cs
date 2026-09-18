using System.Text.Json;
using Contracts;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// WebSocketTransportAdapter is the thin send-only translation layer described in CLAUDE.md §9's
/// mitigation: it must have zero Docker/orchestration knowledge, only translate IWorkloadExecutor's
/// StatusChanged event to/from the wire. Tested against a real loopback WebSocket server
/// (LoopbackWebSocketServer, built from BCL types only) instead of a live Backend API, plus
/// FakeWorkloadExecutor/FakeLogRepository for the two things it depends on.
/// </summary>
public sealed class WebSocketTransportAdapterTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static WebSocketTransportAdapter CreateSut(
        FakeWorkloadExecutor executor, FakeLogRepository logRepository, string wsUrl, string secret = "shared-secret") =>
        new(executor,
            Options.Create(new WebSocketTransportOptions { BackendWebSocketUrl = wsUrl, SharedSecret = secret }),
            logRepository,
            NullLogger<WebSocketTransportAdapter>.Instance);

    [Fact]
    public async Task ConnectAsync_SendsTheSharedSecretAsAHandshakeHeader()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var adapter = CreateSut(executor, new FakeLogRepository(), server.WsUrl, secret: "super-secret-value");

        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        Assert.Equal("super-secret-value", server.LastHandshakeHeaders?["X-Execution-Controller-Secret"]);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task StatusChanged_SendsSerializedEventOverTheSocket()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var adapter = CreateSut(executor, new FakeLogRepository(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);

        var workloadId = Guid.NewGuid();
        var receiveTask = server.ReceiveTextAsync(Timeout);
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Running, "Container started", DateTimeOffset.UtcNow));
        var json = await receiveTask;

        var received = JsonSerializer.Deserialize<StatusChangedEvent>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(received);
        Assert.Equal(workloadId, received!.WorkloadId);
        Assert.Equal(StatusCode.Running, received.StatusCode);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task StatusChanged_AlwaysMirrorsTheEventIntoTheLogRepository()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var logRepository = new FakeLogRepository();
        var adapter = CreateSut(executor, logRepository, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        var workloadId = Guid.NewGuid();
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Failed, "boom", DateTimeOffset.UtcNow));

        var entry = await WaitForEntryAsync(logRepository, workloadId);
        Assert.Equal(LogSeverity.Error, entry.Level);
        Assert.Equal("execution-controller", entry.Source);
        Assert.Equal("boom", entry.Message);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task StatusChanged_ForNonFailedStatus_LogsAtInfoLevel()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var logRepository = new FakeLogRepository();
        var adapter = CreateSut(executor, logRepository, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        var workloadId = Guid.NewGuid();
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Running, "ok", DateTimeOffset.UtcNow));

        var entry = await WaitForEntryAsync(logRepository, workloadId);
        Assert.Equal(LogSeverity.Info, entry.Level);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task StatusChanged_WhenNeverConnected_MarksAdapterFaulted_ButStillLogs()
    {
        // No ConnectAsync call at all: the underlying ClientWebSocket is still in state "None", so
        // SendAsync must throw - the adapter must catch that itself (never let it escape into the
        // executor's StatusChanged invocation, which could otherwise crash unrelated workloads, R.2).
        var executor = new FakeWorkloadExecutor();
        var logRepository = new FakeLogRepository();
        var adapter = CreateSut(executor, logRepository, "ws://127.0.0.1:1/never-connected");

        var workloadId = Guid.NewGuid();
        var exception = Record.Exception(() =>
            executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Running, "x", DateTimeOffset.UtcNow)));

        Assert.Null(exception);
        await WaitForEntryAsync(logRepository, workloadId);
        await WaitUntilAsync(() => adapter.IsFaulted, Timeout);
        Assert.True(adapter.IsFaulted);
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WhenNeverConnected_DoesNotThrow()
    {
        var adapter = CreateSut(new FakeWorkloadExecutor(), new FakeLogRepository(), "ws://127.0.0.1:1/never-connected");

        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task DisposeAsync_AfterConnecting_UnsubscribesFromStatusChanged()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var logRepository = new FakeLogRepository();
        var adapter = CreateSut(executor, logRepository, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        await adapter.DisposeAsync();

        // After disposal, the adapter must no longer react to StatusChanged - nothing should be
        // written to the log repository for an event raised after teardown.
        executor.RaiseStatusChanged(new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, "after dispose", DateTimeOffset.UtcNow));
        await Task.Delay(200);
        Assert.DoesNotContain(logRepository.WrittenEntries, e => e.Message == "after dispose");
    }

    [Fact]
    public async Task WaitWhileConnectedAsync_ReturnsNormally_OnceTheAdapterBecomesFaulted()
    {
        // Covers the loop exiting via its own condition (IsFaulted becoming true) rather than via
        // Task.Delay being cancelled - the two are different code paths in WaitWhileConnectedAsync.
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var logRepository = new FakeLogRepository();
        var adapter = CreateSut(executor, logRepository, server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // breaks the connection so the client's next SendAsync fails
        var workloadId = Guid.NewGuid();
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Running, "x", DateTimeOffset.UtcNow));
        await WaitUntilAsync(() => adapter.IsFaulted, Timeout);

        var waitTask = adapter.WaitWhileConnectedAsync(CancellationToken.None);
        var completed = await Task.WhenAny(waitTask, Task.Delay(Timeout));

        Assert.Same(waitTask, completed);
        await waitTask; // must complete normally, not throw
    }

    [Fact]
    public async Task DisposeAsync_WhenCloseFails_SwallowsTheException()
    {
        // The DisposeAsync doc comment calls this "best-effort close during shutdown" - if the
        // connection is already broken, CloseAsync throwing must not prevent cleanup or escape to the
        // caller (this runs during host shutdown, so it must never itself become a crash).
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var adapter = CreateSut(executor, new FakeLogRepository(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // connection is now broken, but the client socket still reports Open
        var exception = await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task WaitWhileConnectedAsync_ReturnsWhenCancelled()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var adapter = CreateSut(executor, new FakeLogRepository(), server.WsUrl);
        await adapter.ConnectAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var exception = await Record.ExceptionAsync(() => adapter.WaitWhileConnectedAsync(cts.Token));

        Assert.IsType<TaskCanceledException>(exception);
        await adapter.DisposeAsync();
    }

    private static async Task<LogEntry> WaitForEntryAsync(FakeLogRepository repository, Guid workloadId)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (repository.WrittenEntries.Any(e => e.WorkloadId == workloadId.ToString()))
            {
                return repository.WrittenEntries.First(e => e.WorkloadId == workloadId.ToString());
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"No log entry written for workload {workloadId} in time.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Condition was not met in time.");
    }
}
