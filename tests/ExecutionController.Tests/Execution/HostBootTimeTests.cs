using ExecutionController.Execution;

namespace ExecutionController.Tests.Execution;

public class HostBootTimeTests
{
    [Fact]
    public void ReadUtc_ProcStatWithBtime_ReturnsTheBootTime()
    {
        // Arrange
        var hostBootTime = new HostBootTime(() => ["cpu  10 20 30", "btime 1791352800", "processes 42"]);

        // Act
        var bootTimeUtc = hostBootTime.ReadUtc();

        // Assert
        Assert.Equal(new DateTimeOffset(2026, 10, 7, 6, 0, 0, TimeSpan.Zero), bootTimeUtc);
    }

    [Theory]
    [InlineData("processes 42")]
    [InlineData("btime unknown")]
    public void ReadUtc_NoReadableBtime_ReturnsNull(string procStatLine)
    {
        // Arrange
        var hostBootTime = new HostBootTime(() => [procStatLine]);

        // Act
        var bootTimeUtc = hostBootTime.ReadUtc();

        // Assert
        Assert.Null(bootTimeUtc);
    }

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public void ReadUtc_ProcStatUnreadable_ReturnsNull(Exception readFailure)
    {
        // Arrange
        var hostBootTime = new HostBootTime(() => throw readFailure);

        // Act
        var bootTimeUtc = hostBootTime.ReadUtc();

        // Assert
        Assert.Null(bootTimeUtc);
    }

    public static TheoryData<Exception> ReadFailures() => [new IOException("no /proc"), new UnauthorizedAccessException("denied")];

    /// <summary>The tests run on Linux, whose /proc/stat always has a btime line.</summary>
    [Fact]
    public void ReadUtc_ThisHost_ReturnsATimeInThePast()
    {
        // Arrange
        var hostBootTime = new HostBootTime();

        // Act
        var bootTimeUtc = hostBootTime.ReadUtc();

        // Assert
        Assert.InRange(bootTimeUtc!.Value, DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow);
    }
}
