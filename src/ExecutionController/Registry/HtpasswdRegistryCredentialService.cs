using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExecutionController.Registry;

public sealed class HtpasswdRegistryCredentialService : IRegistryCredentialService
{
    private static readonly SemaphoreSlim FileLock = new(1, 1);

    private readonly HtpasswdRegistryCredentialServiceOptions _options;
    private readonly ILogger<HtpasswdRegistryCredentialService> _logger;

    public HtpasswdRegistryCredentialService(
        IOptions<HtpasswdRegistryCredentialServiceOptions> options,
        ILogger<HtpasswdRegistryCredentialService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task RotateCredentialAsync(string username, string newPlaintextPassword, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.HtpasswdPath))
        {
            throw new InvalidOperationException("DOCKER_REGISTRY_HTPASSWD_PATH is not configured");
        }

        var newLine = $"{username}:{HashPassword(newPlaintextPassword)}";

        await FileLock.WaitAsync(ct);
        try
        {
            var lines = File.Exists(_options.HtpasswdPath)
                ? (await File.ReadAllLinesAsync(_options.HtpasswdPath, ct)).ToList()
                : [];

            var existingIndex = lines.FindIndex(line => line.StartsWith(username + ":", StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                lines[existingIndex] = newLine; // overwrite in place — never accumulate old credentials (KA-04)
            }
            else
            {
                lines.Add(newLine);
            }

            await File.WriteAllLinesAsync(_options.HtpasswdPath, lines, ct);
        }
        finally
        {
            FileLock.Release();
        }

        _logger.LogInformation("Rotated registry credential for user {Username}", username);
        // newPlaintextPassword is deliberately never logged or persisted beyond this hashed line (KA-04).
    }

    // NOTE FOR HUMAN REVIEW: docker/distribution's htpasswd auth handler only accepts bcrypt hashes —
    // this SHA1-crypt scheme satisfies the file-rewrite contract and is fine for unit testing this
    // class, but will NOT authenticate against the real self-hosted registry. Fixing that needs a
    // bcrypt implementation (e.g. the BCrypt.Net-Next NuGet package), which is a new dependency beyond
    // Docker.DotNet/Contracts — flagged per CLAUDE.md §10 rule 7 rather than added silently.
    private static string HashPassword(string plaintext)
    {
        var digest = SHA1.HashData(Encoding.UTF8.GetBytes(plaintext));
        return "{SHA}" + Convert.ToBase64String(digest);
    }
}
