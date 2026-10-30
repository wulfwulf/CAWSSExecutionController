using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Owns the SignalR connection to the Backend API's hub, the only link to the Backend API: connects with backoff,
/// relays events, answers requests and reconnects on disconnect, with a new connection each time. Also owns the
/// StatusChangedEvent outbox, which outlives each connection, so events raised while Backend API is unreachable
/// are delivered in order later.
/// </summary>
public sealed class ExecutionControllerHostedService : BackgroundService
{
    private readonly IWorkloadExecutor _executor;
    private readonly WorkloadStarter _workloadStarter;
    private readonly IWorkloadOutputStore _outputStore;
    private readonly IOptions<WebSocketTransportOptions> _options;
    private readonly StatusDelivery _statusDelivery;
    private readonly ILogRepository _logRepository;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExecutionControllerHostedService> _logger;
    private readonly Channel<StatusChangedEvent> _outbox = Channel.CreateUnbounded<StatusChangedEvent>();

    public ExecutionControllerHostedService(
        IWorkloadExecutor executor,
        ExecutionWindowScheduler scheduler,
        WorkloadStarter workloadStarter,
        IWorkloadOutputStore outputStore,
        StatusDelivery statusDelivery,
        IOptions<WebSocketTransportOptions> options,
        ILogRepository logRepository,
        ILoggerFactory loggerFactory,
        ILogger<ExecutionControllerHostedService> logger)
    {
        _executor = executor;
        _workloadStarter = workloadStarter;
        _outputStore = outputStore;
        _options = options;
        _statusDelivery = statusDelivery;
        _logRepository = logRepository;
        _loggerFactory = loggerFactory;
        _logger = logger;
        executor.StatusChanged += OnStatusChanged;
        scheduler.StatusReported += OnStatusChanged;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var requestHandler = new ExecutionRequestHandler(
                _workloadStarter, _executor, _outputStore, _loggerFactory.CreateLogger<ExecutionRequestHandler>());
            await using var adapter = new SignalRTransportAdapter(
                _outbox.Reader, _statusDelivery, requestHandler, _options, _loggerFactory.CreateLogger<SignalRTransportAdapter>());

            try
            {
                await adapter.ConnectAsync(stoppingToken);
                _logger.LogInformation("Connected to Backend API execution-status hub");
                await adapter.RunAsync(stoppingToken);
                _logger.LogWarning("Disconnected from Backend API execution-status hub; reconnecting in {Delay}s",
                    _options.Value.ReconnectDelaySeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Connection to Backend API execution-status hub failed; retrying in {Delay}s",
                    _options.Value.ReconnectDelaySeconds);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.Value.ReconnectDelaySeconds), stoppingToken);
            }
        }
    }

    private void OnStatusChanged(object? sender, StatusChangedEvent statusChangedEvent)
    {
        // Unbounded channel: TryWrite only fails once completed, which this never is.
        _outbox.Writer.TryWrite(statusChangedEvent);
        _ = LogAsync(statusChangedEvent);
    }

    private async Task LogAsync(StatusChangedEvent statusChangedEvent)
    {
        var level = statusChangedEvent.StatusCode == StatusCode.Failed ? LogSeverity.Error : LogSeverity.Info;
        var entry = new LogEntry(
            statusChangedEvent.WorkloadId.ToString(),
            statusChangedEvent.TimestampUtc,
            level,
            "execution-controller",
            statusChangedEvent.StatusText);

        try
        {
            await _logRepository.WriteAsync(entry, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // R.2: a CouchDB failure must not escape into the executor's StatusChanged invocation.
            _logger.LogWarning(exception, "Failed to write status log entry for workload {WorkloadId}", statusChangedEvent.WorkloadId);
        }
    }
}
