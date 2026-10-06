using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

/// <summary>R.2: no new workload once the disk holding the output volumes is nearly full.</summary>
public class DiskSpaceGuardTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;
    private const string VolumesPath = "/var/lib/docker/volumes";

    [Theory]
    [InlineData(5 * Gigabyte)]
    [InlineData(500 * Gigabyte)]
    public void RefusalReason_EnoughFreeSpace_ReturnsNull(long availableBytes)
    {
        // Arrange
        var guard = CreateGuard(_ => availableBytes);

        // Act
        var reason = guard.RefusalReason();

        // Assert
        Assert.Null(reason);
    }

    [Fact]
    public void RefusalReason_BelowTheMinimum_SaysHowMuchIsFreeAndRequired()
    {
        // Arrange
        var guard = CreateGuard(_ => 2 * Gigabyte + Gigabyte / 2);

        // Act
        var reason = guard.RefusalReason();

        // Assert
        Assert.Equal("Only 2.5 GB is free for output volumes; at least 5 GB is required to start a workload.", reason);
    }

    [Fact]
    public void RefusalReason_Always_ChecksTheConfiguredVolumesPath()
    {
        // Arrange
        var checkedPaths = new List<string>();
        var guard = CreateGuard(path =>
        {
            checkedPaths.Add(path);
            return 100 * Gigabyte;
        });

        // Act
        guard.RefusalReason();

        // Assert
        Assert.Equal([VolumesPath], checkedPaths);
    }

    /// <summary>A misconfigured path must not stop every workload; the error is logged instead.</summary>
    [Fact]
    public void RefusalReason_FreeSpaceUnreadable_AllowsTheStartAndLogsAnError()
    {
        // Arrange
        var logger = new CapturingLogger<DiskSpaceGuard>();
        var guard = CreateGuard(_ => throw new DriveNotFoundException("no such path"), logger);

        // Act
        var reason = guard.RefusalReason();

        // Assert
        Assert.Null(reason);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Entries).Level);
    }

    [Fact]
    public void RefusalReason_PublicConstructor_ReadsTheRealFileSystem()
    {
        // Arrange
        var guard = new DiskSpaceGuard(
            Options.Create(new DiskSpaceGuardOptions { VolumesPath = Path.GetTempPath(), MinimumFreeGigabytes = 0 }),
            NullLogger<DiskSpaceGuard>.Instance);

        // Act
        var reason = guard.RefusalReason();

        // Assert
        Assert.Null(reason);
    }

    private static DiskSpaceGuard CreateGuard(Func<string, long> availableBytes, ILogger<DiskSpaceGuard>? logger = null) =>
        new(Options.Create(new DiskSpaceGuardOptions { VolumesPath = VolumesPath }), logger ?? NullLogger<DiskSpaceGuard>.Instance, availableBytes);
}
