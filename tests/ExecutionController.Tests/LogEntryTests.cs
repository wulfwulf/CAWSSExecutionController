using ExecutionController.Logging;

namespace ExecutionController.Tests;

/// <summary>Covers LogEntry's compiler-generated record members, same reasoning as ContractsTests
/// for StatusChangedEvent.</summary>
public class LogEntryTests
{
    [Fact]
    public void LogEntry_WithSameValues_AreEqual()
    {
        var timestamp = DateTimeOffset.UtcNow;
        var a = new LogEntry("wl-1", timestamp, LogSeverity.Info, "execution-controller", "hello");
        var b = new LogEntry("wl-1", timestamp, LogSeverity.Info, "execution-controller", "hello");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Contains("hello", a.ToString());
    }
}
