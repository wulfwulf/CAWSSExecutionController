using Contracts;

namespace ExecutionController.Tests;

/// <summary>
/// StatusChangedEvent's value equality and formatting, which callers rely on.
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
        var e = new StatusChangedEvent(workloadId, StatusCode.Paused, "paused text", timestamp, 12.5m);

        var (deconstructedWorkloadId, statusCode, statusText, timestampUtc, progressPercent) = e;

        Assert.Equal(workloadId, deconstructedWorkloadId);
        Assert.Equal(StatusCode.Paused, statusCode);
        Assert.Equal("paused text", statusText);
        Assert.Equal(timestamp, timestampUtc);
        Assert.Equal(12.5m, progressPercent);
    }

    [Fact]
    public void StatusChangedEvent_ProgressPercent_DefaultsToNull()
    {
        var e = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, "x", DateTimeOffset.UtcNow);

        Assert.Null(e.ProgressPercent);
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
