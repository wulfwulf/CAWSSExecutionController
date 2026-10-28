using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// One WebSocket connection to Backend API's hub, which carries all traffic between them (contracts.md):
/// - Sends the StatusChangedEvent outbox as "status" messages. An event is only removed from the outbox, and
///   reported to <see cref="StatusDelivery"/>, after it was sent.
/// - Hands each request it receives to <see cref="ExecutionRequestHandler"/> without waiting for it, so a
///   slow start (an image pull) doesn't hold up the rest, and sends back what it returns.
/// Sends are serialized, since a WebSocket allows one at a time.
/// </summary>
public sealed class WebSocketTransportAdapter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly ChannelReader<StatusChangedEvent> _outbox;
    private readonly StatusDelivery _statusDelivery;
    private readonly ExecutionRequestHandler _requestHandler;
    private readonly WebSocketTransportOptions _options;
    private readonly ILogger<WebSocketTransportAdapter> _logger;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocketTransportAdapter(
        ChannelReader<StatusChangedEvent> outbox,
        StatusDelivery statusDelivery,
        ExecutionRequestHandler requestHandler,
        IOptions<WebSocketTransportOptions> options,
        ILogger<WebSocketTransportAdapter> logger)
    {
        _outbox = outbox;
        _statusDelivery = statusDelivery;
        _requestHandler = requestHandler;
        _options = options.Value;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        // Placeholder auth (ADR-0002 #1): shared secret as a handshake header.
        _socket.Options.SetRequestHeader("X-Execution-Controller-Secret", _options.SharedSecret);
        await _socket.ConnectAsync(new Uri(_options.BackendWebSocketUrl), cancellationToken);
    }

    /// <summary>
    /// Sends the outbox and handles requests until the connection drops (returns) or
    /// <paramref name="cancellationToken"/> is cancelled (throws OperationCanceledException). Unsent events
    /// stay in the outbox.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
            // Expected: the rest was cancelled via connectionCts.
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>A pending ReceiveAsync is also the only way a ClientWebSocket notices the remote side closing.</summary>
    private async Task ReceiveUntilClosedAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                // A message can arrive split over several frames.
                do
                {
                    result = await _socket.ReceiveAsync(buffer, cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger.LogWarning("Backend API closed the execution-status connection");
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                Dispatch(message.ToArray());
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Execution-status connection to Backend API was lost");
        }
    }

    private void Dispatch(byte[] json)
    {
        ExecutionMessage? request;
        try
        {
            request = JsonSerializer.Deserialize<ExecutionMessage>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Ignored a malformed message from Backend API");
            return;
        }

        if (request is null)
        {
            return;
        }

        // Not awaited: a request still running when the connection drops finishes on its own, and its answer is
        // dropped, as with any request the Backend API stopped waiting for.
        _ = HandleAsync(request);
    }

    private async Task HandleAsync(ExecutionMessage request)
    {
        // Yields first, so the receive loop goes on reading while the request runs.
        await Task.Yield();
        try
        {
            switch (await _requestHandler.HandleAsync(request, CancellationToken.None))
            {
                case { Chunk: { } chunk }:
                    await SendAsync(chunk, WebSocketMessageType.Binary, CancellationToken.None);
                    break;
                case { Reply: { } reply }:
                    await SendAsync(JsonSerializer.SerializeToUtf8Bytes(reply, JsonOptions), WebSocketMessageType.Text, CancellationToken.None);
                    break;
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException)
        {
            _logger.LogWarning(exception, "Could not answer the {Type} request {RequestId}; the connection is gone", request.Type, request.RequestId);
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
                var message = new ExecutionMessage(ExecutionMessageType.Status, Event: statusChangedEvent);
                await SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions), WebSocketMessageType.Text, cancellationToken);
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

    private async Task SendAsync(byte[] message, WebSocketMessageType messageType, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _socket.SendAsync(message, messageType, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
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

        await _requestHandler.DisposeAsync();
        _socket.Dispose();
        _sendLock.Dispose();
    }
}
