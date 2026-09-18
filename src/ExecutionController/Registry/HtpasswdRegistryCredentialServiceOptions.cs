namespace ExecutionController.Registry;

public sealed class HtpasswdRegistryCredentialServiceOptions
{
    public const string SectionName = "DockerRegistry";

    /// <summary>DOCKER_REGISTRY_HTPASSWD_PATH (env-vars.md) — path to the file DeploymentExpert mounts
    /// into the registry container.</summary>
    public string HtpasswdPath { get; set; } = string.Empty;
}
