using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>
/// What the Execution Controller keeps of a finished workload under its data directory, until its output
/// volume is deleted: the container's saved log (<c>workloads/&lt;id&gt;.log</c>) and a
/// <see cref="WorkloadRecord"/> (<c>workloads/&lt;id&gt;.json</c>). Files are written to a temporary file and
/// then renamed, so a crash never leaves a partial one.
/// </summary>
public sealed class WorkloadArchive(IOptions<WorkloadRetentionOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _directory = Path.Combine(options.Value.DataPath, "workloads");

    public Task SaveLogAsync(Guid workloadId, ContentWriter writeLog, CancellationToken cancellationToken) =>
        WriteAtomicallyAsync(LogPath(workloadId), writeLog, cancellationToken);

    /// <returns>The saved log, or null if there is none.</returns>
    public FileStream? OpenLog(Guid workloadId)
    {
        try
        {
            return new FileStream(LogPath(workloadId), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, useAsync: true);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Deletes the workload's record and saved log.</summary>
    public void Delete(Guid workloadId)
    {
        DeleteIfExists(RecordPath(workloadId));
        DeleteIfExists(LogPath(workloadId));
    }

    /// <returns>The ids of all workloads with a record.</returns>
    public IReadOnlyList<Guid> ListRecordedWorkloadIds() =>
        Directory.Exists(_directory)
            ? Directory.EnumerateFiles(_directory, "*.json")
                .Select(path => Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var workloadId) ? workloadId : Guid.Empty)
                .Where(workloadId => workloadId != Guid.Empty)
                .ToList()
            : [];

    /// <returns>The workload's record, or null if it has none.</returns>
    public async Task<WorkloadRecord?> FindRecordAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        var path = RecordPath(workloadId);
        if (!File.Exists(path))
        {
            return null;
        }

        await using var file = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<WorkloadRecord>(file, JsonOptions, cancellationToken);
    }

    public Task SaveRecordAsync(WorkloadRecord record, CancellationToken cancellationToken) =>
        WriteAtomicallyAsync(
            RecordPath(record.WorkloadId),
            (destination, token) => JsonSerializer.SerializeAsync(destination, record, JsonOptions, token),
            cancellationToken);

    private async Task WriteAtomicallyAsync(string path, ContentWriter write, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        var temporaryPath = path + ".tmp";
        try
        {
            await using (var file = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await write(file, cancellationToken);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private string LogPath(Guid workloadId) => Path.Combine(_directory, $"{workloadId}.log");

    private string RecordPath(Guid workloadId) => Path.Combine(_directory, $"{workloadId}.json");
}
