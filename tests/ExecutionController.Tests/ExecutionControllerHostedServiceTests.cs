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

    private static ExecutionControllerHostedService CreateSut(
        FakeWorkloadExecutor executor, string backendWebSocketUrl, int reconnectDelaySeconds = 0) =>
        new(executor,
            Options.Create(new WebSocketTransportOptions
            {
                BackendWebSocketUrl = backendWebSocketUrl,
                SharedSecret = "shared-secret",
                ReconnectDelaySeconds = reconnectDelaySeconds,
            }),
            new FakeLogRepository(),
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
        // WaitWhileConnectedAsync can return *normally* (not by throwing) once the adapter notices it
        // is faulted - a different code path from the OperationCanceledException-on-stop case covered
        // by StartAsync_ConnectsSuccessfully_ThenStopsCleanlyOnCancellation. Forcing that here also
        // exercises the reconnect attempt that follows, which then gets cancelled by StopAsync since
        // this fake server only ever accepts one connection.
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, server.WsUrl, reconnectDelaySeconds: 0);

        await sut.StartAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // breaks the connection so the adapter's next send fails and it faults
        executor.RaiseStatusChanged(new Contracts.StatusChangedEvent(
            Guid.NewGuid(), Contracts.StatusCode.Running, "x", DateTimeOffset.UtcNow));

        // Give WaitWhileConnectedAsync's 1s poll loop time to notice IsFaulted and fall through, and
        // the subsequent reconnect attempt time to start (and then hang, since nothing accepts it).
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
