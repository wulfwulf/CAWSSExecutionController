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
    private readonly SemaphoreSlim _databaseEnsureLock = new(1, 1);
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

    public async Task WriteAsync(LogEntry entry, CancellationToken ct)
    {
        try
        {
            await EnsureDatabaseExistsAsync(ct);
            var response = await _httpClient.PostAsJsonAsync($"/{_databaseName}", entry, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "CouchDB rejected log write for workload {WorkloadId}: {StatusCode}",
                    entry.WorkloadId, response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write log entry for workload {WorkloadId} to CouchDB", entry.WorkloadId);
        }
    }

    private async Task EnsureDatabaseExistsAsync(CancellationToken ct)
    {
        if (_databaseEnsured)
        {
            return;
        }

        await _databaseEnsureLock.WaitAsync(ct);
        try
        {
            if (_databaseEnsured)
            {
                return;
            }

            // 201 = created, 412 = already exists.
            var response = await _httpClient.PutAsync($"/{_databaseName}", content: null, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                _databaseEnsured = true;
            }
        }
        finally
        {
            _databaseEnsureLock.Release();
        }
    }
}
