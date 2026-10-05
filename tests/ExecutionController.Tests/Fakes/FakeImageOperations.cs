using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Tests.Fakes;

/// <summary>
/// Fake covering the IImageOperations member DockerWorkloadExecutor calls (pulling an image); the rest
/// throw NotSupportedException.
/// </summary>
public sealed class FakeImageOperations : IImageOperations
{
    /// <summary>Called for each pull. Can report daemon messages to the progress, or throw.</summary>
    public Action<ImagesCreateParameters, AuthConfig?, IProgress<JSONMessage>> OnPull { get; set; } = (_, _, _) => { };

    public List<(ImagesCreateParameters Parameters, AuthConfig? Auth)> Pulls { get; } = [];

    public Task CreateImageAsync(ImagesCreateParameters parameters, AuthConfig authConfig, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default)
    {
        Pulls.Add((parameters, authConfig));
        OnPull(parameters, authConfig, progress);
        return Task.CompletedTask;
    }

    public Task<IList<ImagesListResponse>> ListImagesAsync(ImagesListParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task BuildImageFromDockerfileAsync(ImageBuildParameters parameters, Stream contents, IEnumerable<AuthConfig> authConfigs, IDictionary<string, string> headers, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> BuildImageFromDockerfileAsync(Stream contents, ImageBuildParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task CreateImageAsync(ImagesCreateParameters parameters, AuthConfig authConfig, IDictionary<string, string> headers, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task CreateImageAsync(ImagesCreateParameters parameters, Stream imageStream, AuthConfig authConfig, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task CreateImageAsync(ImagesCreateParameters parameters, Stream imageStream, AuthConfig authConfig, IDictionary<string, string> headers, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ImageInspectResponse> InspectImageAsync(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IList<ImageHistoryResponse>> GetImageHistoryAsync(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task PushImageAsync(string name, ImagePushParameters parameters, AuthConfig authConfig, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task TagImageAsync(string name, ImageTagParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IList<IDictionary<string, string>>> DeleteImageAsync(string name, ImageDeleteParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IList<ImageSearchResponse>> SearchImagesAsync(ImagesSearchParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ImagesPruneResponse> PruneImagesAsync(ImagesPruneParameters parameters = default!, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<CommitContainerChangesResponse> CommitContainerChangesAsync(CommitContainerChangesParameters parameters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> SaveImageAsync(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> SaveImagesAsync(string[] names, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task LoadImageAsync(ImageLoadParameters parameters, Stream imageStream, IProgress<JSONMessage> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
