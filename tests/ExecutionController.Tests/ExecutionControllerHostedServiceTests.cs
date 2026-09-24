using System.Text.Json;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// Drives the service through StartAsync/StopAsync, with LoopbackWebSocketServer for successful
/// connections and a refused local port for retries.
/// </summary>
public sealed class ExecutionControllerHostedServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static ExecutionWindowScheduler CreateScheduler(FakeWorkloadExecutor executor, FakeWorkloadProgressReader progress) =>
        new(executor, TimeProvider.System, progress,
            Options.Create(new ExecutionWindowSchedulerOptions()),
            NullLogger<ExecutionWindowScheduler>.Instance);

    private static ExecutionControllerHostedService CreateSut(
        FakeWorkloadExecutor executor, string backendWebSocketUrl, int reconnectDelaySeconds = 0,
        FakeLogRepository? logRepository = null, ExecutionWindowScheduler? scheduler = null) =>
        new(executor,
            scheduler ?? CreateScheduler(executor, new FakeWorkloadProgressReader()),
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
        // A free loopback port refuses promptly, exercising the catch and reconnect delay.
        var refusedPort = LoopbackWebSocketServer.GetFreeLoopbackPort();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, $"ws://127.0.0.1:{refusedPort}/refused", reconnectDelaySeconds: 0);

        await sut.StartAsync(CancellationToken.None);
        // A refused connect takes about 2s; wait for at least one full retry cycle.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var stopException = await Record.ExceptionAsync(() => sut.StopAsync(new CancellationTokenSource(Timeout).Token));

        Assert.Null(stopException);
        Assert.NotNull(sut.ExecuteTask);
        Assert.True(sut.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task StartAsync_WhenTheActiveConnectionFaults_ReturnsFromTheWaitLoopAndRetries()
    {
        // A dropped connection makes RunAsync return normally, followed by a reconnect attempt that
        // StopAsync cancels.
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var sut = CreateSut(executor, server.WsUrl, reconnectDelaySeconds: 0);

        await sut.StartAsync(CancellationToken.None);
        var serverSocket = await server.WaitForConnectionAsync(Timeout);

        serverSocket.Abort(); // breaks the connection; the adapter's receive loop or next send notices
        executor.RaiseStatusChanged(new Contracts.StatusChangedEvent(
            Guid.NewGuid(), Contracts.StatusCode.Running, "x", DateTimeOffset.UtcNow));

        // Let the adapter notice and the reconnect attempt start.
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
        // Events raised while Backend API is unreachable are queued and sent after connecting.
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
    public async Task SchedulerOverrunReports_AreRelayedToBackendApi_WithTheirProgress()
    {
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var scheduler = CreateScheduler(executor, new FakeWorkloadProgressReader { Progress = 42m });
        var sut = CreateSut(executor, server.WsUrl, scheduler: scheduler);
        await sut.StartAsync(CancellationToken.None);
        var workloadId = Guid.NewGuid();

        scheduler.Register(workloadId, []); // no windows left -> overrun -> immediate progress report

        var received = JsonSerializer.Deserialize<StatusChangedEvent>(await server.ReceiveTextAsync(Timeout), JsonOptions)!;
        Assert.Equal(workloadId, received.WorkloadId);
        Assert.Equal(StatusCode.Running, received.StatusCode);
        Assert.Equal(42m, received.ProgressPercent);

        await sut.StopAsync(new CancellationTokenSource(Timeout).Token);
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
