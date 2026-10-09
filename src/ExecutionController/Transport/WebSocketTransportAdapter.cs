using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Send-only relay from the StatusChangedEvent outbox to Backend API's WebSocket hub, one instance per
/// connection. An event is only removed from the outbox, and reported to <see cref="StatusDelivery"/>, after
/// it was sent, and a receive loop detects a dropped connection immediately.
/// </summary>
public sealed class WebSocketTransportAdapter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly ChannelReader<StatusChangedEvent> _outbox;
    private readonly StatusDelivery _statusDelivery;
    private readonly WebSocketTransportOptions _options;
    private readonly ILogger<WebSocketTransportAdapter> _logger;
    private readonly ClientWebSocket _socket = new();

    public WebSocketTransportAdapter(
        ChannelReader<StatusChangedEvent> outbox,
        StatusDelivery statusDelivery,
        IOptions<WebSocketTransportOptions> options,
        ILogger<WebSocketTransportAdapter> logger)
    {
        _outbox = outbox;
        _statusDelivery = statusDelivery;
        _options = options.Value;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        // Placeholder auth (ADR-0002 #1): shared secret as a handshake header.
        _socket.Options.SetRequestHeader("X-Execution-Controller-Secret", _options.SharedSecret);
        await _socket.ConnectAsync(new Uri(_options.BackendWebSocketUrl), ct);
    }

    /// <summary>
    /// Drains the outbox until the connection drops (returns) or <paramref name="ct"/> is cancelled
    /// (throws OperationCanceledException). Unsent events stay in the outbox.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiveTask = ReceiveUntilClosedAsync(connectionCts.Token);
        var sendTask = SendPendingAsync(connectionCts.Token);

        await Task.WhenAny(receiveTask, sendTask);
        await connectionCts.CancelAsync();

        try
        {
            await Task.WhenAll(receiveTask, sendTask);
        }
        catch (OperationCanceledException)
        {
            // Expected: the other half was cancelled via connectionCts.
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// A pending ReceiveAsync is the only way a ClientWebSocket notices the remote side closing.
    /// </summary>
    private async Task ReceiveUntilClosedAsync(CancellationToken ct)
    {
        var buffer = new byte[1024];
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogWarning("Backend API closed the execution-status connection");
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Execution-status connection to Backend API was lost");
        }
    }

    private async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        while (await _outbox.WaitToReadAsync(cancellationToken))
        {
            // Peek, send, then remove, so a failed send is retried on the next connection.
            if (!_outbox.TryPeek(out var statusChangedEvent))
            {
                continue;
            }

            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(statusChangedEvent, JsonOptions);
                await _socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Failed to send status update for workload {WorkloadId}; will retry after reconnecting",
                    statusChangedEvent.WorkloadId);
                return;
            }

            _outbox.TryRead(out _);
            _statusDelivery.Report(statusChangedEvent);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            // Best-effort close frame, without waiting for the server's reply: on a half-open connection
            // (Backend API gone without closing TCP) that reply never comes, and the reconnect loop would
            // hang here. A failed or timed-out send is ignored.
            using var timeout = new CancellationTokenSource(CloseTimeout);
            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", timeout.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _socket.Dispose();
    }
}
