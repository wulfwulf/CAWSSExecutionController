using System.Net;
using System.Text;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Logging;

/// <summary>Tests against a fake HttpMessageHandler, including that a logging failure never throws.</summary>
public class CouchDbLogRepositoryTests
{
    private const string DatabaseName = "execution_logs_execution_controller";

    [Fact]
    public void Constructor_Options_SetsBaseAddressAndBasicAuth()
    {
        // Arrange
        var httpClient = new HttpClient(new FakeHttpMessageHandler());

        // Act
        _ = new CouchDbLogRepository(httpClient, Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

        // Assert
        Assert.Equal(new Uri("http://couchdb.local:5984"), httpClient.BaseAddress);
        var authorization = httpClient.DefaultRequestHeaders.Authorization!;
        Assert.Equal("Basic", authorization.Scheme);
        Assert.Equal("ec-user:ec-pass", Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Parameter!)));
    }

    [Fact]
    public async Task WriteAsync_FirstWrite_CreatesDatabaseThenPostsTheEntry()
    {
        // Arrange
        var handler = RespondingWith(HttpStatusCode.Created, HttpStatusCode.OK);
        var repository = CreateRepository(handler);

        // Act
        await repository.WriteAsync(NewEntry(), CancellationToken.None);

        // Assert
        Assert.Equal([HttpMethod.Put, HttpMethod.Post], handler.Requests.Select(request => request.Method));
        Assert.EndsWith("/" + DatabaseName, handler.Requests[0].RequestUri!.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    public async Task WriteAsync_DatabaseCreatedOrAlreadyThere_DoesNotCreateItAgain(HttpStatusCode putStatus)
    {
        // Arrange
        var handler = RespondingWith(putStatus, HttpStatusCode.OK);
        var repository = CreateRepository(handler);
        await repository.WriteAsync(NewEntry(), CancellationToken.None);

        // Act
        await repository.WriteAsync(NewEntry(), CancellationToken.None);

        // Assert
        Assert.Single(handler.Requests, request => request.Method == HttpMethod.Put);
        Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task WriteAsync_DatabaseCreationFailedBefore_TriesAgain()
    {
        // Arrange
        var handler = RespondingWith(HttpStatusCode.InternalServerError, HttpStatusCode.OK);
        var repository = CreateRepository(handler);
        await repository.WriteAsync(NewEntry(), CancellationToken.None);

        // Act
        await repository.WriteAsync(NewEntry(), CancellationToken.None);

        // Assert
        Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Put));
    }

    [Fact]
    public async Task WriteAsync_PostRejected_DoesNotThrow()
    {
        // Arrange
        var repository = CreateRepository(RespondingWith(HttpStatusCode.Created, HttpStatusCode.BadRequest));

        // Act
        var exception = await Record.ExceptionAsync(() => repository.WriteAsync(NewEntry(), CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>A CouchDB outage must not throw into the caller.</summary>
    [Fact]
    public async Task WriteAsync_CouchDbUnreachable_DoesNotThrow()
    {
        // Arrange
        var handler = new FakeHttpMessageHandler { OnSend = _ => throw new HttpRequestException("connection refused") };
        var repository = CreateRepository(handler);

        // Act
        var exception = await Record.ExceptionAsync(() => repository.WriteAsync(NewEntry(), CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    private static CouchDbOptions NewOptions() => new()
    {
        Url = "http://couchdb.local:5984",
        Username = "ec-user",
        Password = "ec-pass",
        DatabaseName = DatabaseName,
    };

    private static LogEntry NewEntry() =>
        new("wl-1", DateTimeOffset.UtcNow, LogSeverity.Info, "execution-controller", "hello");

    private static CouchDbLogRepository CreateRepository(FakeHttpMessageHandler handler) =>
        new(new HttpClient(handler), Options.Create(NewOptions()), NullLogger<CouchDbLogRepository>.Instance);

    private static FakeHttpMessageHandler RespondingWith(HttpStatusCode putStatus, HttpStatusCode postStatus) => new()
    {
        OnSend = request => new HttpResponseMessage(request.Method == HttpMethod.Put ? putStatus : postStatus),
    };
}
