using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Fake covering the IContainerOperations members DockerWorkloadExecutor calls; the rest throw
/// NotSupportedException. Remembers the containers it created and their state, so they can be listed by
/// label and inspected like Docker's own, and rejects a second container with the same name like Docker.
/// </summary>
public sealed class FakeContainerOperations : IContainerOperations
{
    public Func<CreateContainerParameters, CreateContainerResponse> OnCreate { get; set; } =
        _ => new CreateContainerResponse { ID = Guid.NewGuid().ToString() };

    public Func<string, bool> OnStart { get; set; } = _ => true;
    public Action<string, ContainerStopParameters> OnStop { get; set; } = (_, _) => { };
    public Action<string> OnPause { get; set; } = _ => { };
    public Action<string> OnUnpause { get; set; } = _ => { };

    /// <summary>Unset by default, so WaitContainerAsync throws NotSupportedException.</summary>
    public Func<string, ContainerWaitResponse>? OnWait { get; set; }

    /// <summary>Unset by default, so GetContainerStatsAsync throws NotSupportedException.</summary>
    public Func<string, ContainerStatsResponse>? OnStats { get; set; }

    /// <summary>Unset by default, so ListContainersAsync returns the containers this fake knows.</summary>
    public Func<ContainersListParameters, IList<ContainerListResponse>>? OnList { get; set; }

    /// <summary>Raw stdout of each container, as GetContainerLogsAsync returns it.</summary>
    public Dictionary<string, string> Logs { get; } = [];

    /// <summary>Every container this fake knows, by id: created ones and ones added with AddExisting.</summary>
    public ConcurrentDictionary<string, FakeContainer> Containers { get; } = new();

    public int CreateCount { get; private set; }

    public sealed class FakeContainer(string id, IDictionary<string, string> labels, ContainerState state, DateTime created, string? name = null)
    {
        public string Id { get; } = id;
        public string? Name { get; } = name;
        public IDictionary<string, string> Labels { get; } = labels;
        public ContainerState State { get; set; } = state;
        public DateTime Created { get; } = created;
    }

    /// <summary>Adds a container that already exists in Docker, e.g. from before a restart.</summary>
    public void AddExisting(string id, Guid workloadId, ContainerState state, DateTime? created = null, string? name = null) =>
        Containers[id] = new FakeContainer(
            id, new Dictionary<string, string> { [WorkloadContainerLookup.WorkloadIdLabel] = workloadId.ToString() }, state, created ?? DateTime.UtcNow, name);

    /// <summary>Adds a container without the workload label that holds a name, e.g. one created by hand.</summary>
    public void AddUnlabelled(string id, string name) =>
        Containers[id] = new FakeContainer(id, new Dictionary<string, string>(), new ContainerState { Status = "exited" }, DateTime.UtcNow, name);

    public Task<CreateContainerResponse> CreateContainerAsync(CreateContainerParameters parameters, CancellationToken cancellationToken = default)
    {
        if (parameters.Name is not null && Containers.Values.Any(container => container.Name == parameters.Name))
        {
            throw new DockerApiException(HttpStatusCode.Conflict, $"Conflict. The container name \"/{parameters.Name}\" is already in use");
        }

        var response = OnCreate(parameters);
        CreateCount++;
        Containers[response.ID] = new FakeContainer(
            response.ID, parameters.Labels ?? new Dictionary<string, string>(), new ContainerState { Status = "created" }, DateTime.UtcNow, parameters.Name);
        return Task.FromResult(response);
    }

    public Task<bool> StartContainerAsync(string id, ContainerStartParameters parameters, CancellationToken cancellationToken = default)
    {
        var started = OnStart(id);
        SetStatus(id, started ? "running" : null);
        return Task.FromResult(started);
    }

    public Task<bool> StopContainerAsync(string id, ContainerStopParameters parameters, CancellationToken cancellationToken = default)
    {
        OnStop(id, parameters);
        SetStatus(id, "exited");
        return Task.FromResult(true);
    }

    public Task PauseContainerAsync(string id, CancellationToken cancellationToken = default)
    {
        OnPause(id);
        SetStatus(id, "paused");
        return Task.CompletedTask;
    }

    public Task UnpauseContainerAsync(string id, CancellationToken cancellationToken = default)
    {
        OnUnpause(id);
        SetStatus(id, "running");
        return Task.CompletedTask;
    }

    /// <summary>Supports only the workload-id label filter.</summary>
    public Task<IList<ContainerListResponse>> ListContainersAsync(ContainersListParameters parameters, CancellationToken cancellationToken = default)
    {
        if (OnList is not null)
        {
            return Task.FromResult(OnList(parameters));
        }

        var labelFilters = parameters.Filters?.TryGetValue("label", out var labels) == true ? labels.Keys : [];
        IList<ContainerListResponse> matches = Containers.Values
            .Where(container => labelFilters.All(filter => container.Labels.Any(label => $"{label.Key}={label.Value}" == filter)))
            .Select(container => new ContainerListResponse
            {
                ID = container.Id,
                Labels = container.Labels,
                State = container.State.Status,
                Created = container.Created,
            })
            .ToList();
        return Task.FromResult(matches);
    }

    public Task<ContainerInspectResponse> InspectContainerAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ContainerInspectResponse
        {
            ID = id,
            State = Containers.TryGetValue(id, out var container) ? container.State : null,
            NetworkSettings = new NetworkSettings { IPAddress = "127.0.0.1" },
        });

    private void SetStatus(string id, string? status)
    {
        if (status is not null && Containers.TryGetValue(id, out var container))
        {
            container.State = new ContainerState { Status = status };
        }
    }

    public Task<ContainerProcessesResponse> ListProcessesAsync(string id, ContainerListProcessesParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> GetContainerLogsAsync(string id, ContainerLogsParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task GetContainerLogsAsync(string id, ContainerLogsParameters parameters, CancellationToken cancellationToken, IProgress<string> progress) =>
        throw new NotSupportedException();

    public Task<MultiplexedStream> GetContainerLogsAsync(string id, bool tty, ContainerLogsParameters parameters, CancellationToken cancellationToken = default) =>
        Task.FromResult(new MultiplexedStream(new MemoryStream(Encoding.UTF8.GetBytes(Logs[id])), multiplexed: false));

    public Task<IList<ContainerFileSystemChangeResponse>> InspectChangesAsync(string id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> ExportContainerAsync(string id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> GetContainerStatsAsync(string id, ContainerStatsParameters parameters, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Reports one response, like a call with Stream false.</summary>
    public Task GetContainerStatsAsync(string id, ContainerStatsParameters parameters, IProgress<ContainerStatsResponse> progress, CancellationToken cancellationToken = default)
    {
        progress.Report(OnStats is not null ? OnStats(id) : throw new NotSupportedException());
        return Task.CompletedTask;
    }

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

    /// <summary>Ids of the containers removed, in order.</summary>
    public List<string> Removed { get; } = [];

    /// <summary>Containers whose removal throws.</summary>
    public HashSet<string> FailingRemovals { get; } = [];

    public Task RemoveContainerAsync(string id, ContainerRemoveParameters parameters, CancellationToken cancellationToken = default)
    {
        if (FailingRemovals.Contains(id))
        {
            throw new DockerApiException(System.Net.HttpStatusCode.InternalServerError, $"cannot remove {id}");
        }

        Removed.Add(id);
        Containers.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    public Task<GetArchiveFromContainerResponse> GetArchiveFromContainerAsync(string id, GetArchiveFromContainerParameters parameters, bool statOnly, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task ExtractArchiveToContainerAsync(string id, ContainerPathStatParameters parameters, Stream stream, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainersPruneResponse> PruneContainersAsync(ContainersPruneParameters parameters = default!, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ContainerUpdateResponse> UpdateContainerAsync(string id, ContainerUpdateParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
