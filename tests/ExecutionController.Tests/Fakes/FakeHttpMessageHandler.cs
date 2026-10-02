using System.Net;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Fake HttpMessageHandler for testing CouchDbLogRepository.
/// </summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<HttpRequestMessage> _requests = [];

    /// <summary>A snapshot of the requests sent so far. Concurrent writes send concurrently, so the list
    /// is only touched under a lock.</summary>
    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Called once per request; return the response to hand back, or throw to simulate a
    /// transport-level failure (network unreachable, etc.).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> OnSend { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _requests.Add(request);
        }

        return Task.FromResult(OnSend(request));
    }
}
