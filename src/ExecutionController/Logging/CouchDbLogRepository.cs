using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Logging;

/// <summary>
/// Writes log entries to CouchDB over its HTTP API. Failures are only logged via ILogger, never thrown.
/// </summary>
public sealed class CouchDbLogRepository : ILogRepository
{
    private readonly string _databaseName;
    private readonly HttpClient _httpClient;
    private readonly ILogger<CouchDbLogRepository> _logger;
    private bool _databaseEnsured;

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
