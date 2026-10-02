using ExecutionController.Logging;

namespace ExecutionController.Tests.Logging;

public class LogEntryTests
{
    private const string Message = "hello";

    [Fact]
    public void Equals_SameValues_ReturnsTrueWithSameHashCode()
    {
        // Arrange
        var timestampUtc = DateTimeOffset.UtcNow;
        var first = new LogEntry("wl-1", timestampUtc, LogSeverity.Info, "execution-controller", Message);
        var second = new LogEntry("wl-1", timestampUtc, LogSeverity.Info, "execution-controller", Message);

        // Act
        var equal = first.Equals(second);

        // Assert
        Assert.True(equal);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void ToString_Entry_ContainsTheMessage()
    {
        // Arrange
        var entry = new LogEntry("wl-1", DateTimeOffset.UtcNow, LogSeverity.Info, "execution-controller", Message);

        // Act
        var text = entry.ToString();

        // Assert
        Assert.Contains(Message, text);
    }
}
