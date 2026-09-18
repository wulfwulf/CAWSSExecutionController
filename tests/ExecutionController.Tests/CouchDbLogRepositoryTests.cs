using System.Net;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// CouchDbLogRepository talks to CouchDB over plain HTTP (no CouchDB client NuGet, per CLAUDE.md §10
/// rule 7). These tests fake the HttpMessageHandler underneath a real HttpClient instead of hitting a
/// live CouchDB instance - per the task's "inject/fake the HttpClient" guidance. Also covers the
/// "a logging failure must never break workload execution" contract called out in the class's own
/// doc comment, which is itself an R.2-flavoured isolation guarantee even though CouchDB logging is
/// diagnostic rather than part of the workload lifecycle itself.
/// </summary>
public class CouchDbLogRepositoryTests
{
    private static CouchDbOptions NewOptions() => new()
    {
        Url = "http://couchdb.local:5984",
        Username = "ec-user",
        Password = "ec-pass",
        DatabaseName = "execution_logs_execution_controller",
    };

    private static LogEntry NewEntry(string workloadId = "wl-1") =>
        new(workloadId, DateTimeOffset.UtcNow, LogSeverity.Info, "execution-controller", "hello");

    [Fact]
    public void Constructor_SetsBaseAddressAndBasicAuthHeaderFromOptions()
    {
        var handler = new FakeHttpMessageHandler();
        var httpClient = new HttpClient(handler);

        _ = new CouchDbLogRepository(httpClient, Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        Assert.Equal(new Uri("http://couchdb.local:5984"), httpClient.BaseAddress);
        Assert.Equal("Basic", httpClient.DefaultRequestHeaders.Authorization!.Scheme);
        var decoded = Convert.FromBase64String(httpClient.DefaultRequestHeaders.Authorization.Parameter!);
        Assert.Equal("ec-user:ec-pass", System.Text.Encoding.UTF8.GetString(decoded));
    }

    [Fact]
    public async Task WriteAsync_EnsuresDatabaseThenPostsTheEntry()
    {
        var handler = new FakeHttpMessageHandler
        {
            OnSend = req => req.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.Created)
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        await sut.WriteAsync(NewEntry(), CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Put, handler.Requests[0].Method);
        Assert.EndsWith("/execution_logs_execution_controller", handler.Requests[0].RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
    }

    [Fact]
    public async Task WriteAsync_CalledTwice_OnlyEnsuresTheDatabaseOnce()
    {
        var handler = new FakeHttpMessageHandler
        {
            OnSend = req => req.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.Created)
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        await sut.WriteAsync(NewEntry(), CancellationToken.None);
        await sut.WriteAsync(NewEntry(), CancellationToken.None);

        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Put));
        Assert.Equal(2, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task WriteAsync_WhenDatabaseAlreadyExists_TreatsPreconditionFailedAsEnsured()
    {
        // CouchDB returns 412 Precondition Failed when PUT-ing a database that's already there - the
        // comment in the source explicitly says this counts as success, not a retry-worthy failure.
        var handler = new FakeHttpMessageHandler
        {
            OnSend = req => req.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        await sut.WriteAsync(NewEntry(), CancellationToken.None);
        await sut.WriteAsync(NewEntry(), CancellationToken.None);

        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [Fact]
    public async Task WriteAsync_WhenEnsureDatabaseFailsWithOtherStatus_RetriesOnNextWrite()
    {
        var handler = new FakeHttpMessageHandler
        {
            OnSend = req => req.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        await sut.WriteAsync(NewEntry(), CancellationToken.None);
        await sut.WriteAsync(NewEntry(), CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [Fact]
    public async Task WriteAsync_WhenPostFails_DoesNotThrow()
    {
        var handler = new FakeHttpMessageHandler
        {
            OnSend = req => req.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.Created)
                : new HttpResponseMessage(HttpStatusCode.BadRequest),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        var exception = await Record.ExceptionAsync(() => sut.WriteAsync(NewEntry(), CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task WriteAsync_WhenTwoWritesRaceToEnsureTheDatabase_OnlyOnePutIsEverSent()
    {
        // EnsureDatabaseExistsAsync double-checks _databaseEnsured after acquiring the lock, precisely
        // to handle two concurrent WriteAsync calls both passing the initial unlocked check before
        // either finishes ensuring the database. This holds the first PUT "in flight" behind a gate so
        // the second WriteAsync call is forced through the inner (locked) double-check instead of the
        // outer one.
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new FakeHttpMessageHandler
        {
            PutGate = gate,
            OnSend = _ => new HttpResponseMessage(HttpStatusCode.OK),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        var firstWrite = sut.WriteAsync(NewEntry("wl-1"), CancellationToken.None);
        await WaitUntilAsync(() => handler.Requests.Any(r => r.Method == HttpMethod.Put));

        var secondWrite = sut.WriteAsync(NewEntry("wl-2"), CancellationToken.None);
        await Task.Delay(50); // give the second call time to pass the outer check and block on the lock

        gate.SetResult(new HttpResponseMessage(HttpStatusCode.Created));
        await Task.WhenAll(firstWrite, secondWrite);

        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Put));
        Assert.Equal(2, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Condition was not met in time.");
    }

    [Fact]
    public async Task WriteAsync_WhenHttpClientThrows_IsolatesTheFailureAndDoesNotThrow()
    {
        // A CouchDB outage must never break workload execution - WriteAsync is fire-and-forget from the
        // transport adapter's point of view, so any transport-level exception must be swallowed here.
        var handler = new FakeHttpMessageHandler
        {
            OnSend = _ => throw new HttpRequestException("connection refused"),
        };
        var sut = new CouchDbLogRepository(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        var exception = await Record.ExceptionAsync(() => sut.WriteAsync(NewEntry(), CancellationToken.None));

        Assert.Null(exception);
    }
}
