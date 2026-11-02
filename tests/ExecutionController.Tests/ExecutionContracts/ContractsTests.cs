using Contracts;

namespace ExecutionController.Tests.ExecutionContracts;

/// <summary>StatusChangedEvent's value equality and formatting, which callers rely on.</summary>
public class ContractsTests
{
    private const string StatusText = "Container started";

    private static readonly DateTimeOffset Timestamp = DateTimeOffset.UtcNow;

    [Fact]
    public void Equality_SameValues_AreEqualWithSameHashCode()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var first = new StatusChangedEvent(workloadId, StatusCode.Running, StatusText, Timestamp);
        var second = new StatusChangedEvent(workloadId, StatusCode.Running, StatusText, Timestamp);

        // Act
        var equal = first == second;

        // Assert
        Assert.True(equal);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Equality_DifferentWorkloadId_AreNotEqual()
    {
        // Arrange
        var first = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, StatusText, Timestamp);
        var second = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, StatusText, Timestamp);

        // Act
        var equal = first == second;

        // Assert
        Assert.False(equal);
    }

    [Fact]
    public void ToString_Event_ContainsTheStatusCode()
    {
        // Arrange
        var statusChangedEvent = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Failed, "boom", Timestamp);

        // Act
        var text = statusChangedEvent.ToString();

        // Assert
        Assert.Contains(StatusCode.Failed, text);
    }

    [Fact]
    public void Deconstruct_Event_ReturnsEveryComponent()
    {
        // Arrange
        const string statusText = "paused text";
        const int peakMemoryMb = 700;
        var workloadId = Guid.NewGuid();
        var statusChangedEvent = new StatusChangedEvent(workloadId, StatusCode.Paused, statusText, Timestamp, 12.5m, peakMemoryMb, 30.5m, 0.25m);

        // Act
        var (deconstructedWorkloadId, statusCode, deconstructedStatusText, timestampUtc, progressPercent, deconstructedPeakMemoryMb,
            cpuSeconds, energyWh) = statusChangedEvent;

        // Assert
        Assert.Equal(workloadId, deconstructedWorkloadId);
        Assert.Equal(StatusCode.Paused, statusCode);
        Assert.Equal(statusText, deconstructedStatusText);
        Assert.Equal(Timestamp, timestampUtc);
        Assert.Equal(12.5m, progressPercent);
        Assert.Equal(peakMemoryMb, deconstructedPeakMemoryMb);
        Assert.Equal((30.5m, 0.25m), (cpuSeconds, energyWh));
    }

    [Fact]
    public void Constructor_NoProgress_LeavesProgressPercentNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var statusChangedEvent = new StatusChangedEvent(workloadId, StatusCode.Running, StatusText, Timestamp);

        // Assert
        Assert.Null(statusChangedEvent.ProgressPercent);
    }

    [Fact]
    public void Constructor_NoPeakMemory_LeavesPeakMemoryMbNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var statusChangedEvent = new StatusChangedEvent(workloadId, StatusCode.Completed, StatusText, Timestamp);

        // Assert
        Assert.Null(statusChangedEvent.PeakMemoryMb);
        Assert.Null(statusChangedEvent.CpuSeconds);
        Assert.Null(statusChangedEvent.EnergyWh);
    }

    [Fact]
    public void With_ChangedStatusCode_CopiesTheRestAndDiffers()
    {
        // Arrange
        var original = new StatusChangedEvent(Guid.NewGuid(), StatusCode.Running, StatusText, Timestamp);

        // Act
        var copy = original with { StatusCode = StatusCode.Completed };

        // Assert
        Assert.Equal(original.WorkloadId, copy.WorkloadId);
        Assert.Equal(StatusCode.Completed, copy.StatusCode);
        Assert.NotEqual(original, copy);
    }
}
