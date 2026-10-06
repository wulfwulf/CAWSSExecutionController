using System.Text;
using ExecutionController.Execution;

namespace ExecutionController.Tests.Execution;

/// <summary>The CAWSS_PROGRESS=&lt;0-100&gt; stdout convention (contracts.md); the newest line wins.</summary>
public class ProgressLineScannerTests
{
    [Theory]
    [InlineData("CAWSS_PROGRESS=60\n", 60)]
    [InlineData("CAWSS_PROGRESS=12.5\r\n", 12.5)]
    [InlineData("2026-10-06 12:00:00 INFO CAWSS_PROGRESS=42\n", 42)]
    [InlineData("CAWSS_PROGRESS=150\n", 100)]
    [InlineData("CAWSS_PROGRESS=10\nstep 3 done\nCAWSS_PROGRESS=30\nstep 4 done\n", 30)]
    [InlineData("CAWSS_PROGRESS=70", 70)]
    public void Write_LogWithProgressLines_KeepsTheNewest(string log, double expectedPercent)
    {
        // Arrange
        using var scanner = new ProgressLineScanner();

        // Act
        WriteAndFlush(scanner, log);

        // Assert
        Assert.Equal((decimal)expectedPercent, scanner.LatestPercent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("step 1/60 complete\n")]
    [InlineData("CAWSS_PROGRESS=abc\n")]
    [InlineData("MY_CAWSS_PROGRESS=50\n")]
    [InlineData("CAWSS_PROGRESS=50 percent\n")]
    public void Write_LogWithoutAProgressLine_ReportsNothing(string log)
    {
        // Arrange
        using var scanner = new ProgressLineScanner();

        // Act
        WriteAndFlush(scanner, log);

        // Assert
        Assert.Null(scanner.LatestPercent);
    }

    /// <summary>Docker hands the log over in chunks that can split a line, even a multi-byte character.</summary>
    [Fact]
    public async Task WriteAsync_LineSplitAcrossChunks_StillFindsIt()
    {
        // Arrange
        using var scanner = new ProgressLineScanner();
        var bytes = Encoding.UTF8.GetBytes("første CAWSS_PROGRESS=55\n");

        // Act
        await scanner.WriteAsync(bytes, 0, 3);
        await scanner.WriteAsync(bytes, 3, bytes.Length - 3);

        // Assert
        Assert.Equal(55m, scanner.LatestPercent);
    }

    /// <summary>A huge line without a newline must not grow memory; only its tail can hold the token.</summary>
    [Fact]
    public void Write_VeryLongLine_StillFindsTheTokenAtItsEnd()
    {
        // Arrange
        using var scanner = new ProgressLineScanner();
        var log = new string('x', 100_000) + " CAWSS_PROGRESS=80\n";

        // Act
        WriteAndFlush(scanner, log);

        // Assert
        Assert.Equal(80m, scanner.LatestPercent);
    }

    [Fact]
    public void Stream_IsWriteOnly()
    {
        // Arrange
        using var scanner = new ProgressLineScanner();

        // Act
        var capabilities = (scanner.CanRead, scanner.CanSeek, scanner.CanWrite);

        // Assert
        Assert.Equal((false, false, true), capabilities);
        Assert.Throws<NotSupportedException>(() => scanner.Length);
        Assert.Throws<NotSupportedException>(() => scanner.Position);
        Assert.Throws<NotSupportedException>(() => scanner.Position = 0);
        Assert.Throws<NotSupportedException>(() => scanner.Read(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => scanner.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => scanner.SetLength(0));
    }

    private static void WriteAndFlush(ProgressLineScanner scanner, string log)
    {
        var bytes = Encoding.UTF8.GetBytes(log);
        scanner.Write(bytes, 0, bytes.Length);
        scanner.Flush();
    }
}
