using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// In-memory Docker volumes covering the IVolumeOperations members the Execution Controller calls; the
/// rest throw NotSupportedException.
/// </summary>
public sealed class FakeVolumeOperations : IVolumeOperations
{
    public Dictionary<string, VolumeResponse> Volumes { get; } = [];

    public List<VolumesCreateParameters> Creates { get; } = [];

    /// <summary>Mountpoint given to a created volume.</summary>
    public string Mountpoint { get; set; } = "/var/lib/docker/volumes/fake/_data";

    public Task<VolumeResponse> CreateAsync(VolumesCreateParameters parameters, CancellationToken cancellationToken = default)
    {
        Creates.Add(parameters);
        var volume = new VolumeResponse { Name = parameters.Name, Labels = parameters.Labels, Mountpoint = Mountpoint };
        Volumes.TryAdd(parameters.Name, volume);
        return Task.FromResult(Volumes[parameters.Name]);
    }

    /// <summary>When set, InspectAsync throws this instead.</summary>
    public Exception? InspectFailure { get; set; }

    public Task<VolumeResponse> InspectAsync(string name, CancellationToken cancellationToken = default)
    {
        if (InspectFailure is not null)
        {
            throw InspectFailure;
        }

        return Volumes.TryGetValue(name, out var volume)
            ? Task.FromResult(volume)
            : throw new DockerApiException(HttpStatusCode.NotFound, $"no such volume: {name}");
    }

    public Task<VolumesListResponse> ListAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<VolumesListResponse> ListAsync(VolumesListParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task RemoveAsync(string name, bool? force = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<VolumesPruneResponse> PruneAsync(VolumesPruneParameters parameters = default!, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
