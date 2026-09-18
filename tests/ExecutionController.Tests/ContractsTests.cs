using Contracts;

namespace ExecutionController.Tests;

/// <summary>
/// Contracts are plain records, but reportgenerator still counts their compiler-generated
/// Equals/GetHashCode/ToString/deconstruct members as coverable lines. StatusChangedEvent was the one
/// gap (80%) left in this project - these tests exercise record value-equality and formatting for it,
/// which is itself meaningful: Backend API's WebSocket hub and this project's own tests both rely on
/// StatusChangedEvent comparing by value (e.g. `Assert.Single(events, e => e.WorkloadId == id)`).
/// </summary>
public class ContractsTests
{
    [Fact]
    public void StatusChangedEvent_WithSameValues_AreEqual()
    {
        var workloadId = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow;

        var a = new StatusChangedEvent(workloadId, StatusCode.Running, "Container started", timestamp);
        var b = new StatusChangedEvent(workloadId, StatusCode.Running, "Container started", timestamp);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void StatusChangedEvent_WithDifferentValues_AreNotEqual()
    {
        var workloadId = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow;

        var a = new StatusChangedEvent(workloadId, StatusCode.Running, "Container started", timestamp);
        var b = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, "Container started", timestamp);

        Assert.NotEqual(a, b);
        Assert.False(a == b);
    }

    [Fact]
    public void StatusChangedEvent_ToString_ContainsStatusCode()
    {
        var e = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Failed, "boom", DateTimeOffset.UtcNow);

        Assert.Contains(StatusCode.Failed, e.ToString());
    }

    [Fact]
    public void StatusChangedEvent_Deconstructs_IntoItsComponents()
    {
        var workloadId = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow;
        var e = new StatusChangedEvent(workloadId, StatusCode.Paused, "paused text", timestamp);

        var (deconstructedWorkloadId, statusCode, statusText, timestampUtc) = e;

        Assert.Equal(workloadId, deconstructedWorkloadId);
        Assert.Equal(StatusCode.Paused, statusCode);
        Assert.Equal("paused text", statusText);
        Assert.Equal(timestamp, timestampUtc);
    }

    [Fact]
    public void StatusChangedEvent_With_CreatesCopyWithChangedProperty()
    {
        var original = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, "running", DateTimeOffset.UtcNow);

        var copy = original with { StatusCode = StatusCode.Completed };

        Assert.Equal(original.WorkloadId, copy.WorkloadId);
        Assert.Equal(StatusCode.Completed, copy.StatusCode);
        Assert.NotEqual(original, copy);
    }
}
