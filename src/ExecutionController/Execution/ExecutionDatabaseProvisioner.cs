using System.Security.Cryptography;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>
/// Creates and starts the per-workload Execution Database container (component-design.md's "Execution
/// Database" section). Uses the same IContainerOperations surface as DockerWorkloadExecutor — this is a
/// small helper class it calls, not a second entry point into Docker.DotNet with a different contract.
/// No teardown/cleanup here: retention is explicitly undecided (backlog.md #4) and this MVP intentionally
/// leaves Execution Database containers running rather than inventing a destructive policy.
/// </summary>
public sealed class ExecutionDatabaseProvisioner : IExecutionDatabaseProvisioner
{
    private const int PostgresPort = 5432;
    private const string DatabaseName = "execution_db";
    private const string DatabaseUser = "execution_db_user";

    private readonly IContainerOperations _containers;
    private readonly DockerWorkloadExecutorOptions _options;
    private readonly ILogger _logger;

    public ExecutionDatabaseProvisioner(
        IContainerOperations containers, IOptions<DockerWorkloadExecutorOptions> options, ILogger logger)
    {
        _containers = containers;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ExecutionDatabaseHandle> ProvisionAsync(Guid workloadId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ExecutionDatabasePostgresImage))
        {
            throw new InvalidOperationException("EXECUTION_DATABASE_POSTGRES_IMAGE is not configured");
        }

        // Generated fresh per workload, never hardcoded, never logged, never returned to the caller
        // beyond the connection string itself (CLAUDE.md §8, same principle as KA-04's registry password).
        var password = GeneratePassword();

        var response = await _containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = _options.ExecutionDatabasePostgresImage,
            Name = $"execdb-{workloadId}",
            Labels = new Dictionary<string, string>
            {
                ["workload-id"] = workloadId.ToString(),
                ["role"] = "execution-database",
            },
            Env =
            [
                $"POSTGRES_USER={DatabaseUser}",
                $"POSTGRES_PASSWORD={password}",
                $"POSTGRES_DB={DatabaseName}",
            ],
            HostConfig = new HostConfig { RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No } },
        }, ct);

        var started = await _containers.StartContainerAsync(response.ID, new ContainerStartParameters(), ct);
        if (!started)
        {
            throw new InvalidOperationException($"Docker refused to start Execution Database container {response.ID}");
        }

        var inspected = await _containers.InspectContainerAsync(response.ID, ct);
        // The legacy top-level NetworkSettings.IPAddress field is gone as of Docker Engine API 1.45+
        // (confirmed empty against API 1.55 during MVP testing 18/09/2026) - the address now only
        // lives under NetworkSettings.Networks[<network-name>].IPAddress. No NetworkingConfig is set
        // above, so Docker attaches the container to the default "bridge" network; take whichever
        // attached network actually has an address rather than hardcoding "bridge" by name.
        var host = inspected.NetworkSettings?.Networks?.Values
            .Select(n => n.IPAddress)
            .FirstOrDefault(ip => !string.IsNullOrWhiteSpace(ip));
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException(
                $"Execution Database container {response.ID} has no bridge network IP address");
        }

        _logger.LogInformation(
            "Provisioned Execution Database container {ContainerId} for workload {WorkloadId}",
            response.ID, workloadId);

        var connectionString =
            $"Host={host};Port={PostgresPort};Database={DatabaseName};Username={DatabaseUser};Password={password}";
        return new ExecutionDatabaseHandle(response.ID, connectionString);
    }

    /// <summary>Cryptographically random, hex-encoded so it never contains characters (';', '=', etc.)
    /// that would need escaping inside the connection string it ends up embedded in.</summary>
    private static string GeneratePassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}
