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
    private static readonly DateTimeOffset Cutoff = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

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

    [Fact]
    public async Task DeleteOlderThanAsync_OldEntries_FindsThemBeforeTheCutoffAndDeletesThem()
    {
        // Arrange
        var couchDb = new FakeCouchDb(BatchOf(2));
        var repository = CreateRepository(couchDb.Handler);

        // Act
        var deletedCount = await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(2, deletedCount);
        Assert.Contains("\"$lt\":\"2026-09-27T12:00:00Z\"", couchDb.FindBodies.Single());
        Assert.Equal(
            "{\"docs\":[{\"_id\":\"doc-0\",\"_rev\":\"1-a\",\"_deleted\":true},{\"_id\":\"doc-1\",\"_rev\":\"1-a\",\"_deleted\":true}]}",
            couchDb.BulkBodies.Single());
    }

    [Fact]
    public async Task DeleteOlderThanAsync_FirstCall_CreatesTheDatabaseAndTheTimestampIndexFirst()
    {
        // Arrange
        var couchDb = new FakeCouchDb();
        var repository = CreateRepository(couchDb.Handler);

        // Act
        await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(
            ["PUT /" + DatabaseName, "POST /" + DatabaseName + "/_index", "POST /" + DatabaseName + "/_find"],
            couchDb.Handler.Requests.Select(request => $"{request.Method} {request.RequestUri!.AbsolutePath}"));
    }

    [Fact]
    public async Task DeleteOlderThanAsync_SecondCall_DoesNotCreateTheIndexAgain()
    {
        // Arrange
        var couchDb = new FakeCouchDb();
        var repository = CreateRepository(couchDb.Handler);
        await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Act
        await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Single(couchDb.Handler.Requests, request => request.RequestUri!.AbsolutePath.EndsWith("/_index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteOlderThanAsync_FullBatch_FindsAgainUntilAPartialBatch()
    {
        // Arrange
        var couchDb = new FakeCouchDb(BatchOf(CouchDbLogRepository.DeleteBatchSize), BatchOf(3));
        var repository = CreateRepository(couchDb.Handler);

        // Act
        var deletedCount = await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(CouchDbLogRepository.DeleteBatchSize + 3, deletedCount);
        Assert.Equal(2, couchDb.FindBodies.Count);
    }

    /// <summary>Documents CouchDB refuses to delete would be found again forever.</summary>
    [Fact]
    public async Task DeleteOlderThanAsync_FullBatchNoneDeleted_Stops()
    {
        // Arrange
        var couchDb = new FakeCouchDb(BatchOf(CouchDbLogRepository.DeleteBatchSize)) { DeletionsSucceed = false };
        var repository = CreateRepository(couchDb.Handler);

        // Act
        var deletedCount = await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(0, deletedCount);
        Assert.Single(couchDb.FindBodies);
    }

    [Theory]
    [InlineData("/_index")]
    [InlineData("/_find")]
    [InlineData("/_bulk_docs")]
    public async Task DeleteOlderThanAsync_RequestFails_ReturnsWhatWasDeletedWithoutThrowing(string failingPath)
    {
        // Arrange
        var couchDb = new FakeCouchDb(BatchOf(1)) { FailingPath = failingPath };
        var repository = CreateRepository(couchDb.Handler);

        // Act
        var deletedCount = await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(0, deletedCount);
    }

    [Fact]
    public async Task DeleteOlderThanAsync_EmptyResponseBodies_DeletesNothing()
    {
        // Arrange
        var couchDb = new FakeCouchDb(BatchOf(1)) { NullBodies = true };
        var repository = CreateRepository(couchDb.Handler);

        // Act
        var deletedCount = await repository.DeleteOlderThanAsync(Cutoff, CancellationToken.None);

        // Assert
        Assert.Equal(0, deletedCount);
    }

    [Fact]
    public async Task DeleteOlderThanAsync_Cancelled_Throws()
    {
        // Arrange
        var repository = CreateRepository(new FakeCouchDb().Handler);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        var act = () => repository.DeleteOlderThanAsync(Cutoff, cancelled.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
    }

    private static string[] BatchOf(int count) => Enumerable.Range(0, count).Select(index => $"doc-{index}").ToArray();

    /// <summary>Answers the database PUT, the index POST, each _find with the next of the given batches
    /// (document ids; none once they run out) and each _bulk_docs.</summary>
    private sealed class FakeCouchDb
    {
        private readonly Queue<string[]> _batches;

        public FakeCouchDb(params string[][] batches)
        {
            _batches = new Queue<string[]>(batches);
            Handler = new FakeHttpMessageHandler { OnSend = Respond };
        }

        public FakeHttpMessageHandler Handler { get; }

        public List<string> FindBodies { get; } = [];

        public List<string> BulkBodies { get; } = [];

        public bool DeletionsSucceed { get; init; } = true;

        /// <summary>Requests to a path ending with this answer 500.</summary>
        public string? FailingPath { get; init; }

        /// <summary>_find and _bulk_docs answer with a JSON null.</summary>
        public bool NullBodies { get; init; }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (FailingPath is not null && path.EndsWith(FailingPath, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return path switch
            {
                _ when path.EndsWith("/_find", StringComparison.Ordinal) => Find(body),
                _ when path.EndsWith("/_bulk_docs", StringComparison.Ordinal) => Bulk(body),
                _ => new HttpResponseMessage(HttpStatusCode.Created),
            };
        }

        private HttpResponseMessage Find(string body)
        {
            FindBodies.Add(body);
            var ids = _batches.TryDequeue(out var batch) ? batch : [];
            var docs = string.Join(",", ids.Select(id => $"{{\"_id\":\"{id}\",\"_rev\":\"1-a\"}}"));
            return Json(NullBodies ? "null" : $"{{\"docs\":[{docs}]}}");
        }

        private HttpResponseMessage Bulk(string body)
        {
            BulkBodies.Add(body);
            var count = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("docs").GetArrayLength();
            var results = string.Join(",", Enumerable.Repeat(DeletionsSucceed ? "{\"ok\":true}" : "{\"error\":\"conflict\"}", count));
            return Json(NullBodies ? "null" : $"[{results}]");
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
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
