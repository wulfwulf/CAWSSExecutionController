using System.Net;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Hand-written fake HttpMessageHandler (BCL type, no new NuGet package) so CouchDbLogRepository's
/// HttpClient can be tested without a real CouchDB instance on the network - the same "inject the
/// HttpClient, fake underneath it" idea used elsewhere in the repo for Docker.DotNet.
/// </summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>Called once per request; return the response to hand back, or throw to simulate a
    /// transport-level failure (network unreachable, etc.).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> OnSend { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK);

    /// <summary>When set, a PUT request awaits this instead of calling <see cref="OnSend"/> - lets a
    /// test hold a PUT "in flight" to deliberately create the race CouchDbLogRepository's
    /// double-checked locking (EnsureDatabaseExistsAsync) is meant to handle.</summary>
    public TaskCompletionSource<HttpResponseMessage>? PutGate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (request.Method == HttpMethod.Put && PutGate is not null)
        {
            return await PutGate.Task;
        }

        return OnSend(request);
    }
}
