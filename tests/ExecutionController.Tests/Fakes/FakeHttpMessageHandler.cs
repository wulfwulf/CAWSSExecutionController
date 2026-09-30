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

    /// <summary>When set, a PUT awaits this instead of calling <see cref="OnSend"/>, holding it in flight.</summary>
    public TaskCompletionSource<HttpResponseMessage>? PutGate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _requests.Add(request);
        }

        if (request.Method == HttpMethod.Put && PutGate is not null)
        {
            return await PutGate.Task;
        }

        return OnSend(request);
    }
}
