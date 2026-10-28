using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Logging;

/// <summary>
/// Writes and deletes log entries in CouchDB over its HTTP API. Failures are only logged via ILogger, never
/// thrown.
/// </summary>
public sealed class CouchDbLogRepository : ILogRepository
{
    internal const int DeleteBatchSize = 500;

    private readonly string _databaseName;
    private readonly HttpClient _httpClient;
    private readonly ILogger<CouchDbLogRepository> _logger;
    private bool _databaseEnsured;
    private bool _timestampIndexEnsured;

    public CouchDbLogRepository(
        HttpClient httpClient, IOptions<CouchDbOptions> options, ILogger<CouchDbLogRepository> logger)
    {
        var couchDbOptions = options.Value;
        _databaseName = couchDbOptions.DatabaseName;
        httpClient.BaseAddress = new Uri(couchDbOptions.Url);
        var credentials = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{couchDbOptions.Username}:{couchDbOptions.Password}"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task WriteAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureDatabaseExistsAsync(cancellationToken);
            var response = await _httpClient.PostAsJsonAsync($"/{_databaseName}", entry, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "CouchDB rejected log write for workload {WorkloadId}: {StatusCode}",
                    entry.WorkloadId, response.StatusCode);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to write log entry for workload {WorkloadId} to CouchDB", entry.WorkloadId);
        }
    }

    /// <summary>Finds old entries through a Mango index on timestampUtc and deletes them in batches. Timestamps
    /// are ISO 8601 in UTC, so comparing them as strings compares them as times. Stops at the first failure,
    /// which the next call retries.</summary>
    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var query = new
        {
            selector = new Dictionary<string, object>
            {
                ["timestampUtc"] = new Dictionary<string, string>
                {
                    ["$lt"] = cutoff.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                },
            },
            fields = new[] { "_id", "_rev" },
            limit = DeleteBatchSize,
        };

        var deletedCount = 0;
        try
        {
            await EnsureDatabaseExistsAsync(cancellationToken);
            await EnsureTimestampIndexAsync(cancellationToken);
            while (true)
            {
                using var findResponse = await _httpClient.PostAsJsonAsync($"/{_databaseName}/_find", query, cancellationToken);
                findResponse.EnsureSuccessStatusCode();
                var found = await findResponse.Content.ReadFromJsonAsync<FindResult>(cancellationToken);
                var documents = found?.Docs ?? [];
                if (documents.Count == 0)
                {
                    return deletedCount;
                }

                var deletions = new
                {
                    docs = documents.Select(document => new Dictionary<string, object>
                    {
                        ["_id"] = document.Id,
                        ["_rev"] = document.Rev,
                        ["_deleted"] = true,
                    }),
                };
                using var bulkResponse = await _httpClient.PostAsJsonAsync($"/{_databaseName}/_bulk_docs", deletions, cancellationToken);
                bulkResponse.EnsureSuccessStatusCode();
                var results = await bulkResponse.Content.ReadFromJsonAsync<List<BulkResult>>(cancellationToken) ?? [];
                var batchDeletedCount = results.Count(result => result.Ok);
                deletedCount += batchDeletedCount;

                // Stops on a partial batch, and when nothing could be deleted, so the same documents aren't found forever.
                if (documents.Count < DeleteBatchSize || batchDeletedCount == 0)
                {
                    return deletedCount;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Failed to delete log entries from before {Cutoff:O} from CouchDB", cutoff);
            return deletedCount;
        }
    }

    /// <summary>Creates the index once per instance. CouchDB answers "exists" for an identical index.</summary>
    private async Task EnsureTimestampIndexAsync(CancellationToken cancellationToken)
    {
        if (_timestampIndexEnsured)
        {
            return;
        }

        var index = new { index = new { fields = new[] { "timestampUtc" } }, name = "timestampUtc", type = "json" };
        using var response = await _httpClient.PostAsJsonAsync($"/{_databaseName}/_index", index, cancellationToken);
        response.EnsureSuccessStatusCode();
        _timestampIndexEnsured = true;
    }

    private sealed record FindResult(List<FoundDocument>? Docs);

    private sealed record FoundDocument([property: JsonPropertyName("_id")] string Id, [property: JsonPropertyName("_rev")] string Rev);

    private sealed record BulkResult(bool Ok);

    /// <summary>Creates the database on first use. CouchDB answers 412 if it already exists, so concurrent
    /// first writes are harmless. Any other failure is retried on the next write.</summary>
    private async Task EnsureDatabaseExistsAsync(CancellationToken cancellationToken)
    {
        if (_databaseEnsured)
        {
            return;
        }

        var response = await _httpClient.PutAsync($"/{_databaseName}", content: null, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            _databaseEnsured = true;
        }
    }
}
