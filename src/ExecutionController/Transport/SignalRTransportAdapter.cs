using System.Threading.Channels;
using Contracts;
using ExecutionController.Execution;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Transport;

/// <summary>
/// One SignalR connection to Backend API's hub, which carries all traffic between them (contracts.md):
/// - Reports the StatusChangedEvent outbox with the hub method "ReportStatus", one event at a time. An event is
///   only removed from the outbox, and reported to <see cref="StatusDelivery"/>, once the hub has acknowledged
///   it by completing the invocation.
/// - Hands each "Request" it receives to <see cref="ExecutionRequestHandler"/> without waiting for it, so a
///   slow start (an image pull) doesn't hold up the rest, and sends back what it returns as "Reply" or "Chunk".
/// No automatic reconnect: the hosted service makes a new adapter, with a new request handler, per connection.
/// </summary>
public sealed class SignalRTransportAdapter : IAsyncDisposable
{
    private readonly ChannelReader<StatusChangedEvent> _outbox;
    private readonly StatusDelivery _statusDelivery;
    private readonly ExecutionRequestHandler _requestHandler;
    private readonly ILogger<SignalRTransportAdapter> _logger;
    private readonly HubConnection _connection;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _disposing;

    public SignalRTransportAdapter(
        ChannelReader<StatusChangedEvent> outbox,
        StatusDelivery statusDelivery,
        ExecutionRequestHandler requestHandler,
        IOptions<WebSocketTransportOptions> options,
        ILogger<SignalRTransportAdapter> logger)
    {
        _outbox = outbox;
        _statusDelivery = statusDelivery;
        _requestHandler = requestHandler;
        _logger = logger;
        _connection = new HubConnectionBuilder()
            .WithUrl(options.Value.BackendWebSocketUrl, connectionOptions =>
            {
                // One WebSocket connection, as without SignalR: no negotiate request, no fallback transport.
                connectionOptions.Transports = HttpTransportType.WebSockets;
                connectionOptions.SkipNegotiation = true;
                // Placeholder auth (ADR-0002 #1): shared secret as a handshake header.
                connectionOptions.Headers["X-Execution-Controller-Secret"] = options.Value.SharedSecret;
            })
            .Build();
        _connection.On<ExecutionMessage?>("Request", Dispatch);
        _connection.Closed += OnClosedAsync;
    }

    public Task ConnectAsync(CancellationToken cancellationToken) => _connection.StartAsync(cancellationToken);

    /// <summary>
    /// Reports the outbox and handles requests until the connection closes or a report fails (returns) or
    /// <paramref name="cancellationToken"/> is cancelled (throws OperationCanceledException). Unacknowledged
    /// events stay in the outbox.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var closedTask = _closed.Task.WaitAsync(connectionCts.Token);
        var sendTask = SendPendingAsync(connectionCts.Token);

        await Task.WhenAny(closedTask, sendTask);
        await connectionCts.CancelAsync();

        try
        {
            await Task.WhenAll(closedTask, sendTask);
        }
        catch (OperationCanceledException)
        {
            // Expected: the rest was cancelled via connectionCts.
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Also raised for a connection that died without a close handshake: the client notices a
    /// half-open one when the hub's keep-alive pings stop (HubConnection.ServerTimeout).</summary>
    private Task OnClosedAsync(Exception? exception)
    {
        if (!_disposing)
        {
            _logger.LogWarning(exception, "Execution-status connection to Backend API was closed");
        }

        _closed.TrySetResult();
        return Task.CompletedTask;
    }

    private void Dispatch(ExecutionMessage? request)
    {
        if (request is null)
        {
            _logger.LogWarning("Ignored an empty request from Backend API");
            return;
        }

        // Not awaited: a request still running when the connection closes finishes on its own, and its answer is
        // dropped, as with any request the Backend API stopped waiting for.
        _ = HandleAsync(request);
    }

    private async Task HandleAsync(ExecutionMessage request)
    {
        // Yields first, so the connection goes on receiving while the request runs.
        await Task.Yield();
        try
        {
            switch (await _requestHandler.HandleAsync(request, CancellationToken.None))
            {
                case { Chunk: { } data }:
                    // The handler only answers requests that have an id.
                    await _connection.SendAsync("Chunk", request.RequestId!.Value, data);
                    break;
                case { Reply: { } reply }:
                    await _connection.SendAsync("Reply", reply);
                    break;
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not answer the {Type} request {RequestId}; the connection is gone", request.Type, request.RequestId);
        }
    }

    private async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        while (await _outbox.WaitToReadAsync(cancellationToken))
        {
            // Peek, report, then remove, so an unacknowledged event is reported again on the next connection.
            if (!_outbox.TryPeek(out var statusChangedEvent))
            {
                continue;
            }

            try
            {
                // Completes once the Backend API has applied the event: the delivery acknowledgement.
                await _connection.InvokeAsync("ReportStatus", statusChangedEvent, cancellationToken);
            }
            // A closing connection fails the invocation, whether or not it was cancelled already.
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(exception, "Failed to report status update for workload {WorkloadId}; will retry after reconnecting",
                    statusChangedEvent.WorkloadId);
                return;
            }

            _outbox.TryRead(out _);
            _statusDelivery.Report(statusChangedEvent);
        }
    }

    /// <summary>Stops the connection without waiting long on a half-open one: the close handshake is given up
    /// after HttpConnectionOptions.CloseTimeout (5 s).</summary>
    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        await _connection.DisposeAsync();
        await _requestHandler.DisposeAsync();
    }
}
