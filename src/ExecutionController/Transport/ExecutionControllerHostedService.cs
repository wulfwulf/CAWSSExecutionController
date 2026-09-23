using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Owns the WebSocket connection's lifetime: (re)connect with backoff, relay while connected, and try
/// again on disconnect. Also owns the StatusChangedEvent outbox, which outlives every individual
/// connection: events raised while Backend API is unreachable (restart, network blip, reconnect delay)
/// are queued here and delivered in order once the next connection is up, instead of being dropped.
/// Contains no orchestration or protocol logic itself — that lives in WebSocketTransportAdapter and
/// DockerWorkloadExecutor respectively. No command receive loop is needed: commands arrive via the REST
/// API (Api/ExecutionEndpoints.cs), and this socket carries only outgoing status events.
/// </summary>
public sealed class ExecutionControllerHostedService : BackgroundService
{
    private readonly IOptions<WebSocketTransportOptions> _options;
    private readonly ILogRepository _logRepository;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExecutionControllerHostedService> _logger;
    private readonly Channel<StatusChangedEvent> _outbox = Channel.CreateUnbounded<StatusChangedEvent>();

    public ExecutionControllerHostedService(
        IWorkloadExecutor executor,
        IOptions<WebSocketTransportOptions> options,
        ILogRepository logRepository,
        ILoggerFactory loggerFactory,
        ILogger<ExecutionControllerHostedService> logger)
    {
        _options = options;
        _logRepository = logRepository;
        _loggerFactory = loggerFactory;
        _logger = logger;
        executor.StatusChanged += OnStatusChanged;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var adapter = new WebSocketTransportAdapter(
                _outbox.Reader, _options, _loggerFactory.CreateLogger<WebSocketTransportAdapter>());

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
            catch (Exception ex)
            {
                _logger.LogError(ex, "WebSocket connection to Backend API failed; retrying in {Delay}s",
                    _options.Value.ReconnectDelaySeconds);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.Value.ReconnectDelaySeconds), stoppingToken);
            }
        }
    }

    private void OnStatusChanged(object? sender, StatusChangedEvent e)
    {
        // Unbounded channel: TryWrite only fails once completed, which this never is.
        _outbox.Writer.TryWrite(e);
        _ = LogAsync(e);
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
        catch (Exception ex)
        {
            // A CouchDB hiccup must never escape into the executor's StatusChanged invocation (R.2).
            _logger.LogWarning(ex, "Failed to write status log entry for workload {WorkloadId}", statusChangedEvent.WorkloadId);
        }
    }
}
