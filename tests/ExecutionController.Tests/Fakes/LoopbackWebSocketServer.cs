using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// A minimal, real WebSocket server bound to loopback, built entirely from BCL types
/// (System.Net.HttpListener + WebSocket + System.Threading.Channels) - no new NuGet package needed.
/// Stands in for Backend API's WebSocket hub so WebSocketTransportAdapter/
/// ExecutionControllerHostedService can be tested against an actual socket connection (handshake,
/// header, send/receive, close) instead of a live Backend API.
///
/// Runs a single continuous receive loop on the accepted socket (only one ReceiveAsync may be
/// in-flight on a WebSocket at a time) that funnels text messages into a channel for
/// <see cref="ReceiveTextAsync"/> to read, and automatically completes the WebSocket close handshake
/// when the client initiates one - otherwise ClientWebSocket.CloseAsync on the adapter side would hang
/// forever waiting for a close frame that nothing ever sends back.
/// </summary>
public sealed class LoopbackWebSocketServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Channel<string> _receivedText = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<WebSocket> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptLoopTask;
    private Task? _receiveLoopTask;

    public string WsUrl { get; }

    /// <summary>Headers captured from the client's handshake request, e.g. the shared-secret header.</summary>
    public NameValueCollection? LastHandshakeHeaders { get; private set; }

    public LoopbackWebSocketServer()
    {
        var port = GetFreeLoopbackPort();
        var prefix = $"http://127.0.0.1:{port}/ws/";
        WsUrl = $"ws://127.0.0.1:{port}/ws/";

        _listener.Prefixes.Add(prefix);
        _listener.Start();
        _acceptLoopTask = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            var context = await _listener.GetContextAsync();
            LastHandshakeHeaders = context.Request.Headers;
            if (context.Request.IsWebSocketRequest)
            {
                var wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
                var socket = wsContext.WebSocket;
                _connected.TrySetResult(socket);
                _receiveLoopTask = ReceiveLoopAsync(socket);
            }
            else
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // listener stopped/disposed while waiting for a connection - fine during test teardown.
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }

                _receivedText.Writer.TryWrite(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
        }
        catch (WebSocketException)
        {
            // connection torn down abruptly - fine during test teardown.
        }
        finally
        {
            _receivedText.Writer.TryComplete();
        }
    }

    /// <summary>Waits for the client's handshake to complete and returns the server-side socket.</summary>
    public async Task<WebSocket> WaitForConnectionAsync(TimeSpan timeout)
    {
        var completed = await Task.WhenAny(_connected.Task, Task.Delay(timeout));
        if (completed != _connected.Task)
        {
            throw new TimeoutException("No client connected to the loopback WebSocket server in time.");
        }

        return await _connected.Task;
    }

    /// <summary>Waits for a connection and then reads exactly one text message off it.</summary>
    public async Task<string> ReceiveTextAsync(TimeSpan timeout)
    {
        await WaitForConnectionAsync(timeout);
        using var timeoutCts = new CancellationTokenSource(timeout);
        return await _receivedText.Reader.ReadAsync(timeoutCts.Token);
    }

    /// <summary>Grabs and immediately releases a loopback port so a test can connect to a definitely
    /// nothing-listening address that refuses the connection promptly (unlike some low/privileged
    /// ports, which some platforms silently filter instead of refusing).</summary>
    public static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _listener.Stop();
        }
        catch
        {
            // best-effort
        }

        _listener.Close();

        if (_receiveLoopTask is not null)
        {
            await Task.WhenAny(_receiveLoopTask, Task.Delay(TimeSpan.FromSeconds(2)));
        }

        if (_connected.Task.IsCompletedSuccessfully)
        {
            var socket = await _connected.Task;
            socket.Dispose();
        }
    }
}
