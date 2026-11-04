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

    /// <summary>Mountpoint given to a created volume: an existing directory, as when the host's volume
    /// directory is mounted.</summary>
    public string Mountpoint { get; set; } = Directory.CreateTempSubdirectory("fake-volume").FullName;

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

    public int ListCalls { get; private set; }

    /// <summary>When set, ListAsync throws this instead.</summary>
    public Exception? ListFailure { get; set; }

    /// <summary>Supports only a filter on the presence of label keys.</summary>
    public Task<VolumesListResponse> ListAsync(VolumesListParameters parameters, CancellationToken cancellationToken = default)
    {
        ListCalls++;
        if (ListFailure is not null)
        {
            throw ListFailure;
        }

        var labelKeys = parameters.Filters["label"].Keys;
        return Task.FromResult(new VolumesListResponse
        {
            Volumes = Volumes.Values.Where(volume => labelKeys.All(key => volume.Labels?.ContainsKey(key) == true)).ToList(),
        });
    }

    /// <summary>Names of the volumes removed, in order.</summary>
    public List<string> Removed { get; } = [];

    /// <summary>When set, RemoveAsync throws this instead.</summary>
    public Exception? RemoveFailure { get; set; }

    public Task RemoveAsync(string name, bool? force = null, CancellationToken cancellationToken = default)
    {
        if (RemoveFailure is not null)
        {
            throw RemoveFailure;
        }

        Removed.Add(name);
        Volumes.Remove(name);
        return Task.CompletedTask;
    }

    public Task<VolumesPruneResponse> PruneAsync(VolumesPruneParameters parameters = default!, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
