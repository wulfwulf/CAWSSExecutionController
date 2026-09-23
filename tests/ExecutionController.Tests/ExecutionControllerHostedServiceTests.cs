using System.Text.Json;
using Contracts;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// ExecutionControllerHostedService owns the WebSocket connection's lifetime: (re)connect with
/// backoff, wait while connected, retry on disconnect (see its own doc comment). These tests drive it
/// through the real BackgroundService lifecycle (StartAsync/StopAsync/ExecuteTask) rather than calling
/// the protected ExecuteAsync directly (the class is sealed, so it can't be subclassed for that), using
/// LoopbackWebSocketServer for the success path and a refused local port for the failure/retry path.
/// </summary>
public sealed class ExecutionControllerHostedServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static ExecutionControllerHostedService CreateSut(
        FakeWorkloadExecutor executor, string backendWebSocketUrl, int reconnectDelaySeconds = 0,
        FakeLogRepository? logRepository = null) =>
        new(executor,
            Options.Create(new WebSocketTransportOptions
            {
                BackendWebSocketUrl = backendWebSocketUrl,
                SharedSecret = "shared-secret",
                ReconnectDelaySeconds = reconnectDelaySeconds,
            }),
            logRepository ?? new FakeLogRepository(),
            NullLoggerFactory.Instance,
            NullLogger<ExecutionControllerHostedService>.Instance);

    [Fact]
    public async Task StartAsync_WhenConnectionIsRefused_RetriesWithoutCrashing_AndStopsOnCancellation()
    {
        // A freshly-released loopback port refuses the connection promptly (unlike some low/privileged
        // ports, which some platforms silently filter instead of refusing), exercising the generic
        // catch(Exception) + reconnect-delay branch a few times before we stop the service.
        var refusedPort = LoopbackWebSocketServer.GetFreeLoopbackPort();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, $"ws://127.0.0.1:{refusedPort}/refused", reconnectDelaySeconds: 0);

        await sut.StartAsync(CancellationToken.None);
        // A refused ClientWebSocket connect on loopback takes ~2s to fail on this platform (measured),
        // so this waits comfortably past that for at least one full failed-connect/catch/retry cycle
        // before stopping.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var stopException = await Record.ExceptionAsync(() => sut.StopAsync(new CancellationTokenSource(Timeout).Token));

        Assert.Null(stopException);
        Assert.NotNull(sut.ExecuteTask);
        Assert.True(sut.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task StartAsync_WhenTheActiveConnectionFaults_ReturnsFromTheWaitLoopAndRetries()
    {
        // RunAsync returns *normally* (not by throwing) once the adapter notices the connection dropped
        // - a different code path from the OperationCanceledException-on-stop case covered by
        // StartAsync_ConnectsSuccessfully_ThenStopsCleanlyOnCancellation. Forcing that here also
        // exercises the reconnect attempt that follows, which then gets cancelled by StopAsync since
        // this fake server only ever accepts one connection.
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, server.WsUrl, reconnectDelaySeconds: 0);

        await sut.StartAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // breaks the connection; the adapter's receive loop or next send notices
        executor.RaiseStatusChanged(new Contracts.StatusChangedEvent(
            Guid.NewGuid(), Contracts.StatusCode.Running, "x", DateTimeOffset.UtcNow));

        // Give the adapter time to notice and fall through, and the subsequent reconnect attempt time
        // to start (and then hang, since nothing accepts it).
        await Task.Delay(1500);
        var stopException = await Record.ExceptionAsync(() => sut.StopAsync(new CancellationTokenSource(Timeout).Token));

        Assert.Null(stopException);
        Assert.True(sut.ExecuteTask!.IsCompleted);
        Assert.False(sut.ExecuteTask.IsFaulted);
    }

    [Fact]
    public async Task StartAsync_ConnectsSuccessfully_ThenStopsCleanlyOnCancellation()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, server.WsUrl);

        await sut.StartAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);

        var stopException = await Record.ExceptionAsync(() => sut.StopAsync(new CancellationTokenSource(Timeout).Token));

        Assert.Null(stopException);
        Assert.NotNull(sut.ExecuteTask);
        Assert.True(sut.ExecuteTask!.IsCompleted);
        Assert.False(sut.ExecuteTask.IsFaulted);
    }

    [Fact]
    public async Task StatusChanged_RaisedBeforeAnyConnection_IsDeliveredOnceConnected()
    {
        // Regression (23/09/2026): events raised while Backend API was unreachable used to be dropped,
        // leaving workloads stuck in "scheduled". They must now be queued and sent after (re)connecting.
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, server.WsUrl);
        var workloadId = Guid.NewGuid();

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Running, "started", DateTimeOffset.UtcNow));
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, StatusCode.Completed, "done", DateTimeOffset.UtcNow));
        await sut.StartAsync(CancellationToken.None);

        var first = JsonSerializer.Deserialize<StatusChangedEvent>(await server.ReceiveTextAsync(Timeout), JsonOptions)!;
        var second = JsonSerializer.Deserialize<StatusChangedEvent>(await server.ReceiveTextAsync(Timeout), JsonOptions)!;
        Assert.Equal(StatusCode.Running, first.StatusCode);
        Assert.Equal(StatusCode.Completed, second.StatusCode);
        Assert.Equal(workloadId, second.WorkloadId);

        await sut.StopAsync(new CancellationTokenSource(Timeout).Token);
    }

    [Theory]
    [InlineData(StatusCode.Failed, LogSeverity.Error)]
    [InlineData(StatusCode.Running, LogSeverity.Info)]
    public async Task StatusChanged_IsMirroredIntoTheLogRepository_EvenWhileDisconnected(string statusCode, string expectedLevel)
    {
        var logRepository = new FakeLogRepository();
        var executor = new FakeWorkloadExecutor();
        _ = CreateSut(executor, "ws://127.0.0.1:1/never-started", logRepository: logRepository);
        var workloadId = Guid.NewGuid();

        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, statusCode, "boom", DateTimeOffset.UtcNow));

        var deadline = DateTime.UtcNow + Timeout;
        while (logRepository.WrittenEntries.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        var entry = Assert.Single(logRepository.WrittenEntries);
        Assert.Equal(workloadId.ToString(), entry.WorkloadId);
        Assert.Equal(expectedLevel, entry.Level);
        Assert.Equal("execution-controller", entry.Source);
        Assert.Equal("boom", entry.Message);
    }

    [Fact]
    public async Task StartAsync_ThenImmediateStop_CompletesWithoutEverConnecting()
    {
        var refusedPort = LoopbackWebSocketServer.GetFreeLoopbackPort();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, $"ws://127.0.0.1:{refusedPort}/refused");

        await sut.StartAsync(CancellationToken.None);
        var stopException = await Record.ExceptionAsync(() => sut.StopAsync(new CancellationTokenSource(Timeout).Token));

        Assert.Null(stopException);
    }
}
