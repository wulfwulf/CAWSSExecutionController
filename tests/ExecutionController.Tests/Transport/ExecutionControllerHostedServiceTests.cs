using System.Text.Json;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Transport;

/// <summary>
/// Drives the service through StartAsync/StopAsync, with LoopbackWebSocketServer for successful
/// connections and a refused local port for retries.
/// </summary>
public sealed class ExecutionControllerHostedServiceTests
{
    private const string UnreachableUrl = "ws://127.0.0.1:1/never-started";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>A free loopback port refuses promptly, exercising the retry path.</summary>
    [Fact]
    public async Task StopAsync_AfterRefusedConnectionRetries_CompletesCleanly()
    {
        // Arrange
        var service = CreateService(new FakeWorkloadExecutor(), RefusedUrl());
        await service.StartAsync(CancellationToken.None);
        // A refused connect takes about 2 s; wait for at least one full retry cycle.
        await Task.Delay(TimeSpan.FromSeconds(3));
        using var timeout = new CancellationTokenSource(Timeout);

        // Act
        var exception = await Record.ExceptionAsync(() => service.StopAsync(timeout.Token));

        // Assert
        Assert.Null(exception);
        Assert.True(service.ExecuteTask!.IsCompleted);
    }

    /// <summary>A dropped connection makes RunAsync return normally, then a reconnect starts that StopAsync cancels.</summary>
    [Fact]
    public async Task StopAsync_AfterTheConnectionDropped_CompletesWithoutFaulting()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var service = CreateService(executor, server.WsUrl);
        await service.StartAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        server.DropConnection();
        executor.RaiseStatusChanged(NewEvent(Guid.NewGuid(), StatusCode.Running));
        await Task.Delay(1500);
        using var timeout = new CancellationTokenSource(Timeout);

        // Act
        var exception = await Record.ExceptionAsync(() => service.StopAsync(timeout.Token));

        // Assert
        Assert.Null(exception);
        Assert.True(service.ExecuteTask!.IsCompleted);
        Assert.False(service.ExecuteTask.IsFaulted);
    }

    [Fact]
    public async Task StopAsync_WhileConnected_CompletesWithoutFaulting()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var service = CreateService(new FakeWorkloadExecutor(), server.WsUrl);
        await service.StartAsync(CancellationToken.None);
        await server.WaitForConnectionAsync(Timeout);
        using var timeout = new CancellationTokenSource(Timeout);

        // Act
        var exception = await Record.ExceptionAsync(() => service.StopAsync(timeout.Token));

        // Assert
        Assert.Null(exception);
        Assert.True(service.ExecuteTask!.IsCompleted);
        Assert.False(service.ExecuteTask.IsFaulted);
    }

    /// <summary>Requests from the Backend API arrive over the same connection the events go out on.</summary>
    [Fact]
    public async Task StartAsync_StopRequestFromBackendApi_StopsTheWorkloadAndRepliesAccepted()
    {
        // Arrange
        var executor = new FakeWorkloadExecutor();
        await using var server = new LoopbackWebSocketServer();
        var service = CreateService(executor, server.WsUrl);
        var workloadId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await service.StartAsync(CancellationToken.None);

        // Act
        await server.SendTextAsync(
            JsonSerializer.Serialize(new ExecutionMessage(ExecutionMessageType.Stop, requestId, WorkloadId: workloadId), JsonOptions), Timeout);
        var reply = JsonSerializer.Deserialize<ExecutionMessage>(await server.ReceiveTextAsync(Timeout), JsonOptions)!;
        await service.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal((requestId, ExecutionReplyResult.Accepted), (reply.RequestId!.Value, reply.Result));
        Assert.Equal([workloadId], executor.StopCalls);
    }

    [Fact]
    public async Task StopAsync_RightAfterStart_CompletesWithoutConnecting()
    {
        // Arrange
        var service = CreateService(new FakeWorkloadExecutor(), RefusedUrl());
        await service.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(Timeout);

        // Act
        var exception = await Record.ExceptionAsync(() => service.StopAsync(timeout.Token));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Events raised while the Backend API is unreachable are queued and sent after connecting.</summary>
    [Fact]
    public async Task StartAsync_EventsRaisedBeforeConnecting_SendsThemInOrderOnceConnected()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var service = CreateService(executor, server.WsUrl);
        var workloadId = Guid.NewGuid();
        executor.RaiseStatusChanged(NewEvent(workloadId, StatusCode.Running));
        executor.RaiseStatusChanged(NewEvent(workloadId, StatusCode.Completed));

        // Act
        await service.StartAsync(CancellationToken.None);
        var first = Deserialize(await server.ReceiveTextAsync(Timeout));
        var second = Deserialize(await server.ReceiveTextAsync(Timeout));

        // Assert
        Assert.Equal(StatusCode.Running, first.StatusCode);
        Assert.Equal(StatusCode.Completed, second.StatusCode);
        Assert.Equal(workloadId, second.WorkloadId);
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(StatusCode.Failed, LogSeverity.Error)]
    [InlineData(StatusCode.Running, LogSeverity.Info)]
    public async Task StatusChanged_WhileDisconnected_WritesItToTheLog(string statusCode, string expectedLevel)
    {
        // Arrange
        const string statusText = "boom";
        var logRepository = new FakeLogRepository();
        var executor = new FakeWorkloadExecutor();
        _ = CreateService(executor, UnreachableUrl, logRepository: logRepository);
        var workloadId = Guid.NewGuid();

        // Act
        executor.RaiseStatusChanged(new StatusChangedEvent(workloadId, statusCode, statusText, DateTimeOffset.UtcNow));
        await WaitUntilAsync(() => !logRepository.WrittenEntries.IsEmpty);

        // Assert
        var entry = Assert.Single(logRepository.WrittenEntries);
        Assert.Equal(workloadId.ToString(), entry.WorkloadId);
        Assert.Equal(expectedLevel, entry.Level);
        Assert.Equal("execution-controller", entry.Source);
        Assert.Equal(statusText, entry.Message);
    }

    /// <summary>R.2: a CouchDB failure must not escape into the executor's StatusChanged invocation.</summary>
    [Fact]
    public void StatusChanged_LogRepositoryFails_LogsAWarningInsteadOfThrowing()
    {
        // Arrange
        var logger = new CapturingLogger();
        var executor = new FakeWorkloadExecutor();
        _ = CreateService(executor, UnreachableUrl, logRepository: new FakeLogRepository { Failure = new HttpRequestException("CouchDB unreachable") }, logger: logger);

        // Act
        var exception = Record.Exception(() => executor.RaiseStatusChanged(NewEvent(Guid.NewGuid(), StatusCode.Failed)));

        // Assert
        Assert.Null(exception);
        Assert.Contains(LogLevel.Warning, logger.Levels);
    }

    [Fact]
    public async Task StatusReported_SchedulerOverrunReport_RelaysItWithItsProgress()
    {
        // Arrange
        await using var server = new LoopbackWebSocketServer();
        var executor = new FakeWorkloadExecutor();
        var scheduler = CreateScheduler(executor, new FakeWorkloadProgressReader { Progress = 42m });
        var service = CreateService(executor, server.WsUrl, scheduler: scheduler);
        await service.StartAsync(CancellationToken.None);
        var workloadId = Guid.NewGuid();

        // Act
        // No windows left, so the workload is overrunning and reports at once.
        scheduler.Register(workloadId, []);
        var received = Deserialize(await server.ReceiveTextAsync(Timeout));

        // Assert
        Assert.Equal(workloadId, received.WorkloadId);
        Assert.Equal(StatusCode.Running, received.StatusCode);
        Assert.Equal(42m, received.ProgressPercent);
        await service.StopAsync(CancellationToken.None);
    }

    private static string RefusedUrl() => $"ws://127.0.0.1:{LoopbackWebSocketServer.GetFreeLoopbackPort()}/refused";

    private static StatusChangedEvent NewEvent(Guid workloadId, string statusCode) =>
        new(workloadId, statusCode, statusCode, DateTimeOffset.UtcNow);

    private static StatusChangedEvent Deserialize(string json) => JsonSerializer.Deserialize<ExecutionMessage>(json, JsonOptions)!.Event!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private static ExecutionWindowScheduler CreateScheduler(FakeWorkloadExecutor executor, FakeWorkloadProgressReader progressReader) =>
        new(executor, TimeProvider.System, progressReader,
            Options.Create(new ExecutionWindowSchedulerOptions()),
            NullLogger<ExecutionWindowScheduler>.Instance);

    private static ExecutionControllerHostedService CreateService(
        FakeWorkloadExecutor executor, string backendWebSocketUrl,
        ILogRepository? logRepository = null, ExecutionWindowScheduler? scheduler = null,
        ILogger<ExecutionControllerHostedService>? logger = null) =>
        CreateService(executor, backendWebSocketUrl, scheduler ?? CreateScheduler(executor, new FakeWorkloadProgressReader()), logRepository, logger);

    private static ExecutionControllerHostedService CreateService(
        FakeWorkloadExecutor executor, string backendWebSocketUrl, ExecutionWindowScheduler scheduler,
        ILogRepository? logRepository, ILogger<ExecutionControllerHostedService>? logger) =>
        new(executor,
            scheduler,
            new WorkloadStarter(
                executor, scheduler,
                new DiskSpaceGuard(Options.Create(new DiskSpaceGuardOptions()), NullLogger<DiskSpaceGuard>.Instance, _ => long.MaxValue)),
            new FakeWorkloadOutputStore(),
            new StatusDelivery(),
            Options.Create(new WebSocketTransportOptions
            {
                BackendWebSocketUrl = backendWebSocketUrl,
                SharedSecret = "shared-secret",
                ReconnectDelaySeconds = 0,
            }),
            logRepository ?? new FakeLogRepository(),
            NullLoggerFactory.Instance,
            logger ?? NullLogger<ExecutionControllerHostedService>.Instance);

    private sealed class CapturingLogger : ILogger<ExecutionControllerHostedService>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}
