using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Minimal loopback WebSocket server standing in for Backend API's hub.
///
/// One receive loop feeds text messages into a channel for <see cref="ReceiveTextAsync"/>, binary ones into
/// one for <see cref="ReceiveBinaryAsync"/>, and completes the close handshake when the client initiates one.
/// </summary>
public sealed class LoopbackWebSocketServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Channel<string> _receivedText = Channel.CreateUnbounded<string>();
    private readonly Channel<byte[]> _receivedBinary = Channel.CreateUnbounded<byte[]>();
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
            // Listener stopped during teardown.
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    _receivedBinary.Writer.TryWrite(message.ToArray());
                }
                else
                {
                    _receivedText.Writer.TryWrite(Encoding.UTF8.GetString(message.ToArray()));
                }
            }
        }
        catch (WebSocketException)
        {
            // Connection torn down during teardown.
        }
        finally
        {
            _receivedText.Writer.TryComplete();
            _receivedBinary.Writer.TryComplete();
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

    /// <summary>Waits for a connection and then reads exactly one binary message off it.</summary>
    public async Task<byte[]> ReceiveBinaryAsync(TimeSpan timeout)
    {
        await WaitForConnectionAsync(timeout);
        using var timeoutCts = new CancellationTokenSource(timeout);
        return await _receivedBinary.Reader.ReadAsync(timeoutCts.Token);
    }

    /// <summary>Waits for a connection and sends one text message to the client.</summary>
    public async Task SendTextAsync(string text, TimeSpan timeout)
    {
        var socket = await WaitForConnectionAsync(timeout);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    /// <summary>
    /// Breaks the connection without a close handshake. Aborting the server socket alone doesn't close the
    /// TCP connection on Linux (HttpListener's managed implementation), so the listener is aborted too.
    /// </summary>
    public void DropConnection()
    {
        if (_connected.Task.IsCompletedSuccessfully)
        {
            _connected.Task.Result.Abort();
        }

        _listener.Abort();
    }

    /// <summary>A free loopback port with nothing listening, which refuses connections promptly.</summary>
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
