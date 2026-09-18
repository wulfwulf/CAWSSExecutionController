namespace ExecutionController.Registry;

/// <summary>KA-04 touch-point: rotate a per-user Docker Registry credential. The registry
/// container/htpasswd file itself is DeploymentExpert's responsibility — this is only the interface
/// and a minimal file-based implementation coordinating with it.</summary>
public interface IRegistryCredentialService
{
    /// <summary>Overwrites (never accumulates) the user's htpasswd line. The plaintext password is
    /// never persisted anywhere by this service — the caller is responsible for showing it to the user
    /// exactly once and discarding it (CLAUDE.md §8, KA-04).</summary>
    Task RotateCredentialAsync(string username, string newPlaintextPassword, CancellationToken ct);
}
