using System.IO.Compression;
using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ExecutionController.Execution;

/// <summary>
/// Reads output volumes from the host's Docker volume directory, which must be mounted into this
/// container at the path Docker reports as the volume's mountpoint, and logs from the
/// <see cref="WorkloadArchive"/> once saved there, else from the container through Docker.
/// </summary>
public sealed class DockerWorkloadOutputStore(
    IVolumeOperations volumes, IContainerOperations containers, WorkloadArchive archive) : IWorkloadOutputStore
{
    // Symlinks are skipped, so a workload can't link to files outside its own volume.
    private static readonly EnumerationOptions OwnFilesOnly = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    public async Task<ContentWriter?> FindOutputAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        VolumeResponse volume;
        try
        {
            volume = await volumes.InspectAsync(WorkloadOutputVolume.NameFor(workloadId), cancellationToken);
        }
        catch (DockerApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!Directory.Exists(volume.Mountpoint))
        {
            throw new InvalidOperationException(
                $"Output volume {volume.Name} is not readable at {volume.Mountpoint}; mount the host's Docker volume directory into the Execution Controller.");
        }

        return (destination, token) => ZipDirectoryAsync(volume.Mountpoint, destination, token);
    }

    public async Task<ContentWriter?> FindLogsAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        if (archive.OpenLog(workloadId) is { } savedLog)
        {
            return async (destination, token) =>
            {
                await using (savedLog)
                {
                    await savedLog.CopyToAsync(destination, token);
                }
            };
        }

        var containerId = await containers.FindNewestWorkloadContainerIdAsync(workloadId, cancellationToken);
        return containerId is null ? null : (destination, token) => CopyContainerLogsAsync(containers, containerId, destination, token);
    }

    internal static async Task CopyContainerLogsAsync(
        IContainerOperations containers, string containerId, Stream destination, CancellationToken cancellationToken)
    {
        using var logs = await containers.GetContainerLogsAsync(
            containerId, tty: false, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true }, cancellationToken);

        // stdout and stderr go to the same destination, in the order Docker sends them.
        await logs.CopyOutputToAsync(Stream.Null, destination, destination, cancellationToken);
    }

    internal static Task ZipDirectoryAsync(string directory, Stream destination, CancellationToken cancellationToken) =>
        ZipFilesAsync(directory, Directory.EnumerateFiles(directory, "*", OwnFilesOnly), destination, cancellationToken);

    /// <summary>Whether the file the handle opened lies under <paramref name="directory"/>, symlinks resolved. Read
    /// from /proc, so only checked on Linux, where the Execution Controller runs.</summary>
    private static bool OpenedInside(string directory, FileStream file) =>
        !OperatingSystem.IsLinux()
        || new FileInfo($"/proc/self/fd/{file.SafeFileHandle.DangerousGetHandle()}").LinkTarget is { } openedPath
        && openedPath.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + "/", StringComparison.Ordinal);

    /// <summary>Zips the files with paths relative to <paramref name="directory"/>. A file removed before
    /// it is read, such as a running workload's temporary file, is left out.</summary>
    internal static async Task ZipFilesAsync(
        string directory, IEnumerable<string> files, Stream destination, CancellationToken cancellationToken)
    {
        await using var archive = await ZipArchive.CreateAsync(
            destination, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);

        foreach (var path in files)
        {
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, useAsync: true);
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            await using (file)
            {
                // A running workload can swap a listed file, or a directory above it, for a symlink before it is opened.
                if (!OpenedInside(directory, file))
                {
                    continue;
                }

                // Zip entry names separate directories with '/', whatever the system's separator is.
                var entryName = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
                var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                await using var entryStream = await entry.OpenAsync(cancellationToken);
                await file.CopyToAsync(entryStream, cancellationToken);
            }
        }
    }
}
