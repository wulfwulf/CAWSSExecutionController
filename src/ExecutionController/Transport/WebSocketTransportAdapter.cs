using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// Thin, send-only translation layer between the StatusChangedEvent outbox and Backend API's WebSocket
/// hub. One instance per connection attempt. Commands arrive over the REST API (see
/// Api/ExecutionEndpoints.cs) instead of this socket, so this adapter dispatches nothing — it only
/// relays queued events out as JSON. Contains zero Docker knowledge and zero orchestration logic, per
/// execution-controller-component-design.md.
///
/// Found 23/09/2026 from a real run: events used to be sent fire-and-forget straight from the
/// StatusChanged handler, and the connection was only considered dead once such a send failed. After a
/// Backend API restart the socket still reported Open (nothing was receiving, so the close was never
/// observed), the next Running/Completed events were written into the dead socket and dropped, and the
/// workload stayed "scheduled" in Backend API forever. Now an event is only removed from the outbox
/// (owned by ExecutionControllerHostedService, which outlives each adapter) after it was actually sent,
/// and a receive loop notices a dropped connection immediately instead of on the next send.
/// </summary>
public sealed class WebSocketTransportAdapter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ChannelReader<StatusChangedEvent> _outbox;
    private readonly WebSocketTransportOptions _options;
    private readonly ILogger<WebSocketTransportAdapter> _logger;
    private readonly ClientWebSocket _socket = new();

    public WebSocketTransportAdapter(
        ChannelReader<StatusChangedEvent> outbox,
        IOptions<WebSocketTransportOptions> options,
        ILogger<WebSocketTransportAdapter> logger)
    {
        _outbox = outbox;
        _options = options.Value;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        // Placeholder auth (ADR-0002 #1): shared secret sent as a handshake header. Pending a human
        // decision on whether this stays, or becomes a Keycloak service-account client-credentials grant.
        _socket.Options.SetRequestHeader("X-Execution-Controller-Secret", _options.SharedSecret);
        await _socket.ConnectAsync(new Uri(_options.BackendWebSocketUrl), ct);
    }

    /// <summary>
    /// Drains the outbox over this connection until the connection drops (returns normally) or
    /// <paramref name="ct"/> is cancelled (throws OperationCanceledException). The hosted service that
    /// owns this adapter reconnects once this returns; anything not yet sent stays in the outbox.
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
            // the other half of this connection being torn down by connectionCts above - expected.
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The hub never sends anything, but a pending ReceiveAsync is the only way a ClientWebSocket ever
    /// observes the remote side closing or disappearing - without it, State stays Open indefinitely.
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

    private async Task SendPendingAsync(CancellationToken ct)
    {
        while (await _outbox.WaitToReadAsync(ct))
        {
            // Peek, send, then remove - so an event whose send fails is retried on the next connection
            // instead of being lost. Only one adapter (i.e. one reader) exists at a time.
            if (!_outbox.TryPeek(out var statusChangedEvent))
            {
                continue;
            }

            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(statusChangedEvent, JsonOptions);
                await _socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to send status update for workload {WorkloadId}; will retry after reconnecting",
                    statusChangedEvent.WorkloadId);
                return;
            }

            _outbox.TryRead(out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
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
