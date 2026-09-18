using System.Net.WebSockets;
using System.Text.Json;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Thin, send-only translation layer between IWorkloadExecutor and Backend API's WebSocket hub.
/// Commands now arrive over the REST API (see Api/ExecutionEndpoints.cs) instead of this socket, so
/// this adapter no longer receives or dispatches anything — it only listens for StatusChanged and
/// relays it out as JSON, plus mirrors it into Execution Controller's own CouchDB log. Contains zero
/// Docker knowledge and zero orchestration logic, per execution-controller-component-design.md.
/// </summary>
public sealed class WebSocketTransportAdapter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IWorkloadExecutor _executor;
    private readonly WebSocketTransportOptions _options;
    private readonly ILogRepository _logRepository;
    private readonly ILogger<WebSocketTransportAdapter> _logger;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsFaulted { get; private set; }

    public WebSocketTransportAdapter(
        IWorkloadExecutor executor,
        IOptions<WebSocketTransportOptions> options,
        ILogRepository logRepository,
        ILogger<WebSocketTransportAdapter> logger)
    {
        _executor = executor;
        _options = options.Value;
        _logRepository = logRepository;
        _logger = logger;
        _executor.StatusChanged += OnStatusChanged;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        // Placeholder auth (ADR-0002 #1): shared secret sent as a handshake header. Pending a human
        // decision on whether this stays, or becomes a Keycloak service-account client-credentials grant.
        _socket.Options.SetRequestHeader("X-Execution-Controller-Secret", _options.SharedSecret);
        await _socket.ConnectAsync(new Uri(_options.BackendWebSocketUrl), ct);
    }

    /// <summary>
    /// Connection-lifecycle wait, not a command receive loop: this socket carries no incoming traffic
    /// any more (contracts.md — the hub is receive-only on Backend API's side too), so there is nothing
    /// to dispatch. The hosted service that owns this adapter reconnects once this returns.
    /// </summary>
    public async Task WaitWhileConnectedAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !IsFaulted && _socket.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private void OnStatusChanged(object? sender, StatusChangedEvent e)
    {
        _ = SendAsync(e);
        _ = LogAsync(e);
    }

    private async Task SendAsync(StatusChangedEvent statusChangedEvent)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(statusChangedEvent, JsonOptions);

            // ClientWebSocket does not allow concurrent SendAsync calls; multiple workloads can raise
            // StatusChanged concurrently, so sends are serialized here.
            await _sendLock.WaitAsync();
            try
            {
                await _socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception ex)
        {
            IsFaulted = true;
            _logger.LogError(ex, "Failed to send status update for workload {WorkloadId}", statusChangedEvent.WorkloadId);
        }
    }

    private Task LogAsync(StatusChangedEvent statusChangedEvent)
    {
        var level = statusChangedEvent.StatusCode == Contracts.StatusCode.Failed ? LogSeverity.Error : LogSeverity.Info;
        var entry = new LogEntry(
            statusChangedEvent.WorkloadId.ToString(),
            statusChangedEvent.TimestampUtc,
            level,
            "execution-controller",
            statusChangedEvent.StatusText);
        return _logRepository.WriteAsync(entry, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _executor.StatusChanged -= OnStatusChanged;
        _sendLock.Dispose();
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None);
            }
            catch
            {
                // best-effort close during shutdown
            }
        }

        _socket.Dispose();
    }
}
