using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;

namespace ExecutionController.Tests.Execution;

public sealed class WorkloadArchiveTests : IDisposable
{
    private const string Log = "step 1/1 complete\n";
    private const string CompletedStatusText = "Container exited on its own";

    private readonly TemporaryWorkloadArchive _archive = new();

    public void Dispose() => _archive.Dispose();

    [Fact]
    public async Task FindRecordAsync_RecordSaved_ReturnsIt()
    {
        // Arrange
        var record = new WorkloadRecord(Guid.NewGuid(), DateTimeOffset.UtcNow, StatusCode.Completed, CompletedStatusText);
        await _archive.Archive.SaveRecordAsync(record, CancellationToken.None);

        // Act
        var found = await _archive.Archive.FindRecordAsync(record.WorkloadId, CancellationToken.None);

        // Assert
        Assert.Equal(record, found);
    }

    /// <summary>A record saved before peak memory was measured still reads.</summary>
    [Fact]
    public async Task FindRecordAsync_RecordWithoutPeakMemory_ReturnsItWithoutPeakMemory()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(_archive.RecordPath(workloadId))!);
        await File.WriteAllTextAsync(
            _archive.RecordPath(workloadId),
            $$"""{"workloadId":"{{workloadId}}","finishedAtUtc":"2026-10-07T12:00:00+00:00","statusCode":"{{StatusCode.Completed}}","statusText":"{{CompletedStatusText}}"}""");

        // Act
        var found = await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Null(found!.PeakMemoryMb);
    }

    [Fact]
    public async Task FindRecordAsync_NothingSaved_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var found = await _archive.Archive.FindRecordAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Null(found);
    }

    [Fact]
    public async Task OpenLog_LogSaved_ReturnsItsContent()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        await SaveLogAsync(workloadId);

        // Act
        using var reader = new StreamReader(_archive.Archive.OpenLog(workloadId)!);

        // Assert
        Assert.Equal(Log, await reader.ReadToEndAsync());
    }

    [Fact]
    public void OpenLog_NothingSaved_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var log = _archive.Archive.OpenLog(workloadId);

        // Assert
        Assert.Null(log);
    }

    /// <summary>A log that fails halfway, e.g. Docker dropping the stream, leaves no file behind.</summary>
    [Fact]
    public async Task SaveLogAsync_WriterFails_LeavesNoFile()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var exception = await Record.ExceptionAsync(() => _archive.Archive.SaveLogAsync(
            workloadId,
            async (destination, token) =>
            {
                await destination.WriteAsync("partial"u8.ToArray(), token);
                throw new IOException("stream dropped");
            },
            CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(exception);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_archive.LogPath(workloadId))!));
    }

    /// <summary>Nothing of the workload is left once its output volume is deleted.</summary>
    [Fact]
    public async Task Delete_LogAndRecordSaved_DeletesBoth()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        await SaveLogAsync(workloadId);
        await SaveRecordAsync(workloadId);

        // Act
        _archive.Archive.Delete(workloadId);

        // Assert
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_archive.LogPath(workloadId))!));
    }

    [Fact]
    public void Delete_NothingSaved_DoesNotThrow()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var exception = Record.Exception(() => _archive.Archive.Delete(workloadId));

        // Assert
        Assert.Null(exception);
    }

    [Fact]
    public async Task ListRecordedWorkloadIds_RecordsAndLogsSaved_ReturnsTheRecordedWorkloads()
    {
        // Arrange
        var recordedWorkloadId = Guid.NewGuid();
        await SaveRecordAsync(recordedWorkloadId);
        await SaveLogAsync(Guid.NewGuid());

        // Act
        var workloadIds = _archive.Archive.ListRecordedWorkloadIds();

        // Assert
        Assert.Equal([recordedWorkloadId], workloadIds);
    }

    [Fact]
    public async Task ListRecordedWorkloadIds_JsonFileNotNamedAfterAWorkload_IgnoresIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        await SaveRecordAsync(workloadId);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(_archive.RecordPath(workloadId))!, "notes.json"), "{}");

        // Act
        var workloadIds = _archive.Archive.ListRecordedWorkloadIds();

        // Assert
        Assert.Equal([workloadId], workloadIds);
    }

    [Fact]
    public void ListRecordedWorkloadIds_NothingSaved_ReturnsNone()
    {
        // Arrange
        var archive = _archive.Archive;

        // Act
        var workloadIds = archive.ListRecordedWorkloadIds();

        // Assert
        Assert.Empty(workloadIds);
    }

    private Task SaveRecordAsync(Guid workloadId) =>
        _archive.Archive.SaveRecordAsync(
            new WorkloadRecord(workloadId, DateTimeOffset.UtcNow, StatusCode.Completed, CompletedStatusText), CancellationToken.None);

    private Task SaveLogAsync(Guid workloadId) =>
        _archive.Archive.SaveLogAsync(
            workloadId,
            (destination, token) => destination.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Log), token).AsTask(),
            CancellationToken.None);
}
