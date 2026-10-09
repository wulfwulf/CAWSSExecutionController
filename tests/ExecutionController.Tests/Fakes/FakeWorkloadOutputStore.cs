using System.Text;
using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

/// <summary>Serves the given content per workload; null means the workload has none. Outputs are written
/// synchronously, as ZipArchive does.</summary>
public sealed class FakeWorkloadOutputStore : IWorkloadOutputStore
{
    public Dictionary<Guid, string> Outputs { get; } = [];
    public Dictionary<Guid, string> Logs { get; } = [];
    public List<Guid> Lookups { get; } = [];

    public Task<ContentWriter?> FindOutputAsync(Guid workloadId, CancellationToken cancellationToken) =>
        Task.FromResult(Find(Outputs, workloadId, (destination, bytes, _) =>
        {
            destination.Write(bytes);
            return Task.CompletedTask;
        }));

    public Task<ContentWriter?> FindLogsAsync(Guid workloadId, CancellationToken cancellationToken) =>
        Task.FromResult(Find(Logs, workloadId, (destination, bytes, token) => destination.WriteAsync(bytes, token).AsTask()));

    private ContentWriter? Find(Dictionary<Guid, string> contents, Guid workloadId, Func<Stream, byte[], CancellationToken, Task> write)
    {
        Lookups.Add(workloadId);
        return contents.TryGetValue(workloadId, out var content)
            ? (destination, token) => write(destination, Encoding.UTF8.GetBytes(content), token)
            : null;
    }
}
