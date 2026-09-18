using ExecutionController.Execution;
using ExecutionController.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Owns the WebSocket connection's lifetime: (re)connect with backoff, wait while connected, and try
/// again on disconnect. Contains no orchestration or protocol logic itself — that lives in
/// WebSocketTransportAdapter and DockerWorkloadExecutor respectively. No receive loop is needed any
/// more: commands arrive via the REST API (Api/ExecutionEndpoints.cs), and this socket carries only
/// outgoing status events.
/// </summary>
public sealed class ExecutionControllerHostedService : BackgroundService
{
    private readonly IWorkloadExecutor _executor;
    private readonly IOptions<WebSocketTransportOptions> _options;
    private readonly ILogRepository _logRepository;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExecutionControllerHostedService> _logger;

    public ExecutionControllerHostedService(
        IWorkloadExecutor executor,
        IOptions<WebSocketTransportOptions> options,
        ILogRepository logRepository,
        ILoggerFactory loggerFactory,
        ILogger<ExecutionControllerHostedService> logger)
    {
        _executor = executor;
        _options = options;
        _logRepository = logRepository;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var adapter = new WebSocketTransportAdapter(
                _executor, _options, _logRepository, _loggerFactory.CreateLogger<WebSocketTransportAdapter>());

            try
            {
                await adapter.ConnectAsync(stoppingToken);
                _logger.LogInformation("Connected to Backend API execution-status hub");
                await adapter.WaitWhileConnectedAsync(stoppingToken);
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
}
