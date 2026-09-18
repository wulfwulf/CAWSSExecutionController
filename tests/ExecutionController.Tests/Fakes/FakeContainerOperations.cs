using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Hand-written fake covering only the IContainerOperations members DockerWorkloadExecutor calls.
/// Everything else throws NotSupportedException so an accidental new dependency on Docker.DotNet
/// surface is caught immediately by a failing test rather than silently no-op'ing.
/// </summary>
public sealed class FakeContainerOperations : IContainerOperations
{
    public Func<CreateContainerParameters, CreateContainerResponse> OnCreate { get; set; } =
        _ => new CreateContainerResponse { ID = Guid.NewGuid().ToString() };

    public Func<string, bool> OnStart { get; set; } = _ => true;
    public Action<string, ContainerStopParameters> OnStop { get; set; } = (_, _) => { };
    public Action<string> OnPause { get; set; } = _ => { };
    public Action<string> OnUnpause { get; set; } = _ => { };

    public Func<string, ContainerInspectResponse> OnInspect { get; set; } =
        id => new ContainerInspectResponse
        {
            ID = id,
            NetworkSettings = new NetworkSettings { IPAddress = "127.0.0.1" },
        };

    /// <summary>Unset by default (still throws NotSupportedException like every other unused member
    /// below) - WatchForExitAsync tests opt in explicitly so a test that doesn't care about the
    /// background exit-watcher keeps failing loudly instead of silently no-op'ing.</summary>
    public Func<string, ContainerWaitResponse>? OnWait { get; set; }

    public Task<CreateContainerResponse> CreateContainerAsync(CreateContainerParameters parameters, CancellationToken cancellationToken = default) =>
        Task.FromResult(OnCreate(parameters));

    public Task<bool> StartContainerAsync(string id, ContainerStartParameters parameters, CancellationToken cancellationToken = default) =>
        Task.FromResult(OnStart(id));

    public Task<bool> StopContainerAsync(string id, ContainerStopParameters parameters, CancellationToken cancellationToken = default)
    {
        OnStop(id, parameters);
        return Task.FromResult(true);
    }

    public Task PauseContainerAsync(string id, CancellationToken cancellationToken = default)
    {
        OnPause(id);
        return Task.CompletedTask;
    }

    public Task UnpauseContainerAsync(string id, CancellationToken cancellationToken = default)
    {
        OnUnpause(id);
        return Task.CompletedTask;
    }

    public Task<IList<ContainerListResponse>> ListContainersAsync(ContainersListParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainerInspectResponse> InspectContainerAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(OnInspect(id));

    public Task<ContainerProcessesResponse> ListProcessesAsync(string id, ContainerListProcessesParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> GetContainerLogsAsync(string id, ContainerLogsParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task GetContainerLogsAsync(string id, ContainerLogsParameters parameters, CancellationToken cancellationToken, IProgress<string> progress) =>
        throw new NotSupportedException();

    public Task<MultiplexedStream> GetContainerLogsAsync(string id, bool tty, ContainerLogsParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IList<ContainerFileSystemChangeResponse>> InspectChangesAsync(string id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> ExportContainerAsync(string id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> GetContainerStatsAsync(string id, ContainerStatsParameters parameters, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task GetContainerStatsAsync(string id, ContainerStatsParameters parameters, IProgress<ContainerStatsResponse> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task ResizeContainerTtyAsync(string id, ContainerResizeParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task RestartContainerAsync(string id, ContainerRestartParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task KillContainerAsync(string id, ContainerKillParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task RenameContainerAsync(string id, ContainerRenameParameters parameters, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<MultiplexedStream> AttachContainerAsync(string id, bool tty, ContainerAttachParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainerWaitResponse> WaitContainerAsync(string id, CancellationToken cancellationToken = default) =>
        OnWait is not null ? Task.FromResult(OnWait(id)) : throw new NotSupportedException();

    public Task RemoveContainerAsync(string id, ContainerRemoveParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<GetArchiveFromContainerResponse> GetArchiveFromContainerAsync(string id, GetArchiveFromContainerParameters parameters, bool statOnly, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task ExtractArchiveToContainerAsync(string id, ContainerPathStatParameters parameters, Stream stream, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainersPruneResponse> PruneContainersAsync(ContainersPruneParameters parameters = default!, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainerUpdateResponse> UpdateContainerAsync(string id, ContainerUpdateParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
