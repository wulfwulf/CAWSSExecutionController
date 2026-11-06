using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

/// <summary>R.4: no new workload once the disk holding the output volumes is nearly full, or while how
/// full it is can't be read.</summary>
public class DiskSpaceGuardTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;
    private const string VolumesPath = "/var/lib/docker/volumes";
    private const int ReadAttempts = 3;

    [Theory]
    [InlineData(5 * Gigabyte)]
    [InlineData(500 * Gigabyte)]
    public async Task CheckAsync_EnoughFreeSpace_ReturnsNull(long availableBytes)
    {
        // Arrange
        var guard = CreateGuard(_ => availableBytes);

        // Act
        var refusal = await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Null(refusal);
    }

    [Fact]
    public async Task CheckAsync_BelowTheMinimum_RefusesSayingHowMuchIsFreeAndRequired()
    {
        // Arrange
        var guard = CreateGuard(_ => 2 * Gigabyte + Gigabyte / 2);

        // Act
        var refusal = await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Equal(
            new DiskSpaceRefusal(false, "Only 2.5 GB is free for output volumes; at least 5 GB is required to start a workload."),
            refusal);
    }

    [Fact]
    public async Task CheckAsync_BelowTheMinimum_LogsTheRefusalAsAWarning()
    {
        // Arrange
        var logger = new CapturingLogger<DiskSpaceGuard>();
        var guard = CreateGuard(_ => 2 * Gigabyte, logger);

        // Act
        await guard.CheckAsync(CancellationToken.None);

        // Assert
        var (level, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("Refusing a start: only 2.0 GB is free", message);
    }

    [Fact]
    public async Task CheckAsync_EnoughFreeSpace_LogsNothing()
    {
        // Arrange
        var logger = new CapturingLogger<DiskSpaceGuard>();
        var guard = CreateGuard(_ => 10 * Gigabyte, logger);

        // Act
        await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task CheckAsync_Always_ChecksTheConfiguredVolumesPath()
    {
        // Arrange
        var checkedPaths = new List<string>();
        var guard = CreateGuard(path =>
        {
            checkedPaths.Add(path);
            return 100 * Gigabyte;
        });

        // Act
        await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Equal([VolumesPath], checkedPaths);
    }

    [Fact]
    public async Task CheckAsync_ReadFailsOnce_ReadsAgainAndAllowsTheStart()
    {
        // Arrange
        var guard = CreateGuard(ReadsFailingTimes(1, availableBytes: 100 * Gigabyte));

        // Act
        var refusal = await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Null(refusal);
    }

    /// <summary>No start unless there is known to be space.</summary>
    [Fact]
    public async Task CheckAsync_ReadKeepsFailing_RefusesBecauseTheFreeSpaceIsUnknown()
    {
        // Arrange
        var guard = CreateGuard(ReadsFailingTimes(ReadAttempts, availableBytes: 100 * Gigabyte));

        // Act
        var refusal = await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.True(refusal!.FreeSpaceUnknown);
    }

    [Fact]
    public async Task CheckAsync_ReadKeepsFailing_ReadsTheConfiguredNumberOfTimes()
    {
        // Arrange
        var readCount = 0;
        var guard = CreateGuard(_ =>
        {
            readCount++;
            throw new IOException("stale mount");
        });

        // Act
        await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Equal(ReadAttempts, readCount);
    }

    [Fact]
    public async Task CheckAsync_ReadKeepsFailing_LogsEachFailedAttemptAndTheRefusalAsAnError()
    {
        // Arrange
        var logger = new CapturingLogger<DiskSpaceGuard>();
        var guard = CreateGuard(_ => throw new DriveNotFoundException("no such path"), logger);

        // Act
        await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Error], logger.Entries.Select(entry => entry.Level));
    }

    [Fact]
    public async Task CheckAsync_PublicConstructor_ReadsTheRealFileSystem()
    {
        // Arrange
        var guard = new DiskSpaceGuard(
            Options.Create(new DiskSpaceGuardOptions { VolumesPath = Path.GetTempPath(), MinimumFreeGigabytes = 0 }),
            NullLogger<DiskSpaceGuard>.Instance);

        // Act
        var refusal = await guard.CheckAsync(CancellationToken.None);

        // Assert
        Assert.Null(refusal);
    }

    private static DiskSpaceGuard CreateGuard(Func<string, long> availableBytes, ILogger<DiskSpaceGuard>? logger = null) =>
        new(Options.Create(new DiskSpaceGuardOptions { VolumesPath = VolumesPath, ReadAttempts = ReadAttempts, ReadRetryDelayMilliseconds = 0 }),
            logger ?? NullLogger<DiskSpaceGuard>.Instance,
            availableBytes);

    /// <summary>A reader that throws for its first <paramref name="failures"/> calls.</summary>
    private static Func<string, long> ReadsFailingTimes(int failures, long availableBytes)
    {
        var remainingFailures = failures;
        return _ => remainingFailures-- > 0 ? throw new UnauthorizedAccessException("not yet mounted") : availableBytes;
    }
}
