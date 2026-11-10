using System.IO.Compression;
using System.Net;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;

namespace ExecutionController.Tests.Execution;

/// <summary>US 4.2: the output volume's files as a zip, and the container's stdout/stderr.</summary>
public sealed class DockerWorkloadOutputStoreTests : IDisposable
{
    private const string ResultFile = "result.txt";
    private const string ResultContent = "42";
    private const string CheckpointDirectory = "checkpoint";
    private const string CheckpointFile = "step.json";
    private const string CheckpointContent = "{}";

    private readonly string _root = Directory.CreateTempSubdirectory("output-store-tests").FullName;
    private readonly FakeVolumeOperations _volumes = new();
    private readonly FakeContainerOperations _containers = new();

    private readonly TemporaryWorkloadArchive _archive = new();

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        _archive.Dispose();
    }

    [Fact]
    public async Task FindOutputAsync_NoOutputVolume_ReturnsNull()
    {
        // Arrange
        var store = CreateStore();

        // Act
        var writer = await store.FindOutputAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(writer);
    }

    [Fact]
    public async Task FindOutputAsync_DockerFails_Throws()
    {
        // Arrange
        _volumes.InspectFailure = new DockerApiException(HttpStatusCode.InternalServerError, "daemon error");
        var store = CreateStore();

        // Act
        var exception = await Record.ExceptionAsync(() => store.FindOutputAsync(Guid.NewGuid(), CancellationToken.None));

        // Assert
        Assert.IsType<DockerApiException>(exception);
    }

    [Fact]
    public async Task FindOutputAsync_MountpointNotMounted_ThrowsSayingWhatToMount()
    {
        // Arrange
        const string whatToMount = "Docker volume directory";
        var workloadId = AddVolume(Path.Combine(_root, "not-mounted"));
        var store = CreateStore();

        // Act
        var exception = await Record.ExceptionAsync(() => store.FindOutputAsync(workloadId, CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains(whatToMount, exception.Message);
    }

    [Fact]
    public async Task FindOutputAsync_VolumeWithFiles_ZipsThemWithTheirRelativePaths()
    {
        // Arrange
        var mountpoint = CreateDirectory("volume");
        await File.WriteAllTextAsync(Path.Combine(mountpoint, ResultFile), ResultContent);
        await File.WriteAllTextAsync(Path.Combine(CreateDirectory(Path.Combine("volume", CheckpointDirectory)), CheckpointFile), CheckpointContent);
        var workloadId = AddVolume(mountpoint);
        var store = CreateStore();

        // Act
        var entries = await ZipEntriesAsync((await store.FindOutputAsync(workloadId, CancellationToken.None))!);

        // Assert
        Assert.Equal(new Dictionary<string, string> { [ResultFile] = ResultContent, [$"{CheckpointDirectory}/{CheckpointFile}"] = CheckpointContent }, entries);
    }

    /// <summary>SE.1: a workload can't link its way into another workload's volume or the host. On Windows,
    /// creating a symlink needs a privilege.</summary>
    [LinuxFact]
    public async Task FindOutputAsync_VolumeWithSymlinks_LeavesThemOut()
    {
        // Arrange
        const string outsideFile = "secret.txt";
        var outside = CreateDirectory("outside");
        await File.WriteAllTextAsync(Path.Combine(outside, outsideFile), "secret");
        var mountpoint = CreateDirectory("volume");
        await File.WriteAllTextAsync(Path.Combine(mountpoint, ResultFile), ResultContent);
        File.CreateSymbolicLink(Path.Combine(mountpoint, "linked-file.txt"), Path.Combine(outside, outsideFile));
        Directory.CreateSymbolicLink(Path.Combine(mountpoint, "linked-directory"), outside);
        var workloadId = AddVolume(mountpoint);
        var store = CreateStore();

        // Act
        var entries = await ZipEntriesAsync((await store.FindOutputAsync(workloadId, CancellationToken.None))!);

        // Assert
        Assert.Equal([ResultFile], entries.Keys);
    }

    /// <summary>A running workload's temporary file can disappear between listing and reading it.</summary>
    [Fact]
    public async Task ZipFilesAsync_FileRemovedBeforeItIsRead_LeavesItOut()
    {
        // Arrange
        var directory = CreateDirectory("volume");
        var existing = Path.Combine(directory, ResultFile);
        await File.WriteAllTextAsync(existing, ResultContent);
        var destination = new NonSeekableStream();

        // Act
        await DockerWorkloadOutputStore.ZipFilesAsync(
            directory, [Path.Combine(directory, "checkpoint.tmp"), existing], destination, CancellationToken.None);

        // Assert
        Assert.Equal([ResultFile], ReadZip(destination.Written).Keys);
    }

    /// <summary>SE.1: a file listed as a regular file can be a symlink by the time it is opened.</summary>
    [LinuxFact]
    public async Task ZipFilesAsync_ListedFileSwappedForSymlink_LeavesItOut()
    {
        // Arrange
        var outsideFile = Path.Combine(CreateDirectory("outside"), "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "secret");
        var directory = CreateDirectory("volume");
        var existing = Path.Combine(directory, ResultFile);
        await File.WriteAllTextAsync(existing, ResultContent);
        var swapped = Path.Combine(directory, "swapped.txt");
        File.CreateSymbolicLink(swapped, outsideFile);
        var destination = new NonSeekableStream();

        // Act
        await DockerWorkloadOutputStore.ZipFilesAsync(directory, [swapped, existing], destination, CancellationToken.None);

        // Assert
        Assert.Equal([ResultFile], ReadZip(destination.Written).Keys);
    }

    /// <summary>SE.1: a directory above a listed file can be swapped for a symlink before the file is opened.</summary>
    [LinuxFact]
    public async Task ZipFilesAsync_DirectoryAboveListedFileSwappedForSymlink_LeavesTheFileOut()
    {
        // Arrange
        var outside = CreateDirectory("outside");
        await File.WriteAllTextAsync(Path.Combine(outside, CheckpointFile), "secret");
        var directory = CreateDirectory("volume");
        var existing = Path.Combine(directory, ResultFile);
        await File.WriteAllTextAsync(existing, ResultContent);
        Directory.CreateSymbolicLink(Path.Combine(directory, CheckpointDirectory), outside);
        var destination = new NonSeekableStream();

        // Act
        await DockerWorkloadOutputStore.ZipFilesAsync(
            directory, [Path.Combine(directory, CheckpointDirectory, CheckpointFile), existing], destination, CancellationToken.None);

        // Assert
        Assert.Equal([ResultFile], ReadZip(destination.Written).Keys);
    }

    [Fact]
    public async Task FindLogsAsync_NoContainer_ReturnsNull()
    {
        // Arrange
        var store = CreateStore();

        // Act
        var writer = await store.FindLogsAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(writer);
    }

    /// <summary>US 4.2.3</summary>
    [Fact]
    public async Task FindLogsAsync_Container_WritesItsLogs()
    {
        // Arrange
        const string logs = "step 1/2 complete\nstep 2/2 complete\n";
        const string containerId = "container";
        var workloadId = Guid.NewGuid();
        AddContainer(workloadId, containerId, DateTime.UtcNow, logs);
        var store = CreateStore();
        var destination = new NonSeekableStream();

        // Act
        await (await store.FindLogsAsync(workloadId, CancellationToken.None))!(destination, CancellationToken.None);

        // Assert
        Assert.Equal(logs, Encoding.UTF8.GetString(destination.Written.ToArray()));
    }

    /// <summary>The saved log outlives the removed container.</summary>
    [Fact]
    public async Task FindLogsAsync_LogSaved_WritesTheSavedLog()
    {
        // Arrange
        const string savedLog = "saved\n";
        const string liveLog = "live\n";
        const string containerId = "container";
        var workloadId = Guid.NewGuid();
        AddContainer(workloadId, containerId, DateTime.UtcNow, liveLog);
        await _archive.Archive.SaveLogAsync(
            workloadId, (destination, token) => destination.WriteAsync(Encoding.UTF8.GetBytes(savedLog), token).AsTask(), CancellationToken.None);
        var store = CreateStore();
        var destination = new NonSeekableStream();

        // Act
        await (await store.FindLogsAsync(workloadId, CancellationToken.None))!(destination, CancellationToken.None);

        // Assert
        Assert.Equal(savedLog, Encoding.UTF8.GetString(destination.Written.ToArray()));
    }

    private DockerWorkloadOutputStore CreateStore() => new(_volumes, _containers, _archive.Archive);

    private string CreateDirectory(string relativePath) => Directory.CreateDirectory(Path.Combine(_root, relativePath)).FullName;

    private Guid AddVolume(string mountpoint)
    {
        var workloadId = Guid.NewGuid();
        var name = WorkloadOutputVolume.NameFor(workloadId);
        _volumes.Volumes[name] = new VolumeResponse { Name = name, Mountpoint = mountpoint };
        return workloadId;
    }

    private void AddContainer(Guid workloadId, string containerId, DateTime created, string logs)
    {
        _containers.AddExisting(containerId, workloadId, new ContainerState { Status = "exited" }, created);
        _containers.Logs[containerId] = logs;
    }

    private static async Task<Dictionary<string, string>> ZipEntriesAsync(ContentWriter writer)
    {
        var destination = new NonSeekableStream();
        await writer(destination, CancellationToken.None);
        return ReadZip(destination.Written);
    }

    private static Dictionary<string, string> ReadZip(MemoryStream zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip.ToArray()), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(entry => entry.FullName, entry => new StreamReader(entry.Open()).ReadToEnd());
    }
}
