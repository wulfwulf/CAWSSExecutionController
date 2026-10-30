using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Kestrel on a loopback port with a minimal SignalR hub standing in for Backend API's ExecutionStatusHub:
/// the same path, hub methods and hub options as contracts.md, but it only records what it receives.
///
/// ReportStatus completes, i.e. acknowledges the event, once <see cref="ReportStatusGate"/> has completed,
/// so a test can hold the acknowledgement back. Requests go to the most recent connection.
/// </summary>
public sealed class LoopbackHubServer : IAsyncDisposable
{
    public const string HubPath = "/hubs/execution-status";

    private WebApplication _app = null!;
    private readonly ConcurrentQueue<HubCallerContext> _connections = new();
    private readonly Channel<StatusChangedEvent> _reportedStatus = Channel.CreateUnbounded<StatusChangedEvent>();
    private readonly Channel<ExecutionMessage> _replies = Channel.CreateUnbounded<ExecutionMessage>();
    private readonly Channel<(Guid RequestId, byte[] Data)> _chunks = Channel.CreateUnbounded<(Guid, byte[])>();

    public string WsUrl { get; private set; } = string.Empty;

    /// <summary>Headers of the most recent connection's handshake request, e.g. the shared-secret header.</summary>
    public IHeaderDictionary? LastHandshakeHeaders { get; private set; }

    public int ConnectionCount => _connections.Count;

    /// <summary>Awaited by each ReportStatus call before it returns; read when the call arrives.</summary>
    public Task ReportStatusGate { get; set; } = Task.CompletedTask;

    public static async Task<LoopbackHubServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // A hub call still held back by ReportStatusGate mustn't hold up the test's teardown for long.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.Services.AddSignalR().AddHubOptions<FakeExecutionStatusHub>(options =>
        {
            options.MaximumReceiveMessageSize = 128 * 1024;
            options.MaximumParallelInvocationsPerClient = 4;
        });

        var server = new LoopbackHubServer();
        builder.Services.AddSingleton(server);
        server._app = builder.Build();
        server._app.MapHub<FakeExecutionStatusHub>(HubPath);
        await server._app.StartAsync();

        var address = new Uri(server._app.Urls.First());
        server.WsUrl = $"ws://127.0.0.1:{address.Port}{HubPath}";
        return server;
    }

    /// <summary>Waits until <paramref name="count"/> connections were made in total.</summary>
    public async Task WaitForConnectionsAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_connections.Count < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Expected {count} connection(s) to the loopback hub, got {_connections.Count}.");
            }

            await Task.Delay(20);
        }
    }

    public Task WaitForConnectionAsync(TimeSpan timeout) => WaitForConnectionsAsync(1, timeout);

    public async Task<StatusChangedEvent> ReceiveStatusAsync(TimeSpan timeout) => await ReadAsync(_reportedStatus, timeout);

    public async Task<ExecutionMessage> ReceiveReplyAsync(TimeSpan timeout) => await ReadAsync(_replies, timeout);

    public async Task<(Guid RequestId, byte[] Data)> ReceiveChunkAsync(TimeSpan timeout) => await ReadAsync(_chunks, timeout);

    /// <summary>Sends "Request" to the most recent connection, once there is one. The argument is any object, so
    /// a test can also send something that isn't a request.</summary>
    public async Task SendRequestAsync(object? request, TimeSpan timeout)
    {
        await WaitForConnectionAsync(timeout);
        var hubContext = _app.Services.GetRequiredService<IHubContext<FakeExecutionStatusHub>>();
        await hubContext.Clients.Client(LastConnection.ConnectionId).SendAsync("Request", request);
    }

    /// <summary>Closes the most recent connection the way the hub itself would.</summary>
    public void CloseConnection() => LastConnection.Abort();

    /// <summary>Breaks the most recent connection without a close handshake.</summary>
    public void DropConnection() => LastConnection.GetHttpContext()!.Abort();

    /// <summary>A free loopback port with nothing listening, which refuses connections promptly.</summary>
    public static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private HubCallerContext LastConnection => _connections.Last();

    private static async Task<T> ReadAsync<T>(Channel<T> channel, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        return await channel.Reader.ReadAsync(timeoutCts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private sealed class FakeExecutionStatusHub(LoopbackHubServer server) : Hub
    {
        public override Task OnConnectedAsync()
        {
            server.LastHandshakeHeaders = Context.GetHttpContext()!.Request.Headers;
            server._connections.Enqueue(Context);
            return Task.CompletedTask;
        }

        public async Task ReportStatus(StatusChangedEvent statusEvent)
        {
            var gate = server.ReportStatusGate;
            server._reportedStatus.Writer.TryWrite(statusEvent);
            await gate;
        }

        public void Reply(ExecutionMessage reply) => server._replies.Writer.TryWrite(reply);

        public void Chunk(Guid requestId, byte[] data) => server._chunks.Writer.TryWrite((requestId, data));
    }
}
