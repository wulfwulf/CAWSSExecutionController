using ExecutionController.Execution;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Fakes;

/// <summary>A real WorkloadArchive in a temporary data directory, deleted on dispose.</summary>
public sealed class TemporaryWorkloadArchive : IDisposable
{
    public TemporaryWorkloadArchive()
    {
        DataPath = Path.Combine(Path.GetTempPath(), $"workload-archive-tests-{Guid.NewGuid()}");
        Archive = new WorkloadArchive(Options.Create(new WorkloadRetentionOptions { DataPath = DataPath }));
    }

    public string DataPath { get; }

    public WorkloadArchive Archive { get; }

    public string LogPath(Guid workloadId) => Path.Combine(DataPath, "workloads", $"{workloadId}.log");

    public string RecordPath(Guid workloadId) => Path.Combine(DataPath, "workloads", $"{workloadId}.json");

    public void Dispose()
    {
        if (Directory.Exists(DataPath))
        {
            Directory.Delete(DataPath, recursive: true);
        }
    }
}
