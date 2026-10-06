using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExecutionController.Tests.Execution;

/// <summary>Progress for the overrun re-estimation comes from the workload's own stdout (contracts.md).</summary>
public class ContainerLogProgressReaderTests
{
    [Fact]
    public async Task ReadProgressPercentAsync_ContainerPrintedProgress_ReturnsTheNewest()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = ContainersWithLog(workloadId, "CAWSS_PROGRESS=20\nstep 12 done\nCAWSS_PROGRESS=40\n");
        var reader = new ContainerLogProgressReader(containers, NullLogger<ContainerLogProgressReader>.Instance);

        // Act
        var progress = await reader.ReadProgressPercentAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(40m, progress);
    }

    [Fact]
    public async Task ReadProgressPercentAsync_NoContainer_ReturnsNull()
    {
        // Arrange
        var reader = new ContainerLogProgressReader(new FakeContainerOperations(), NullLogger<ContainerLogProgressReader>.Instance);

        // Act
        var progress = await reader.ReadProgressPercentAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(progress);
    }

    /// <summary>R.2: an unreadable log means "not reported", never a failed overrun loop.</summary>
    [Fact]
    public async Task ReadProgressPercentAsync_LogsUnreadable_ReturnsNull()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = ContainersWithLog(workloadId, "CAWSS_PROGRESS=40\n");
        containers.Logs.Clear();
        var reader = new ContainerLogProgressReader(containers, NullLogger<ContainerLogProgressReader>.Instance);

        // Act
        var progress = await reader.ReadProgressPercentAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Null(progress);
    }

    private static FakeContainerOperations ContainersWithLog(Guid workloadId, string log)
    {
        const string containerId = "container-1";
        var containers = new FakeContainerOperations();
        containers.AddExisting(containerId, workloadId, new ContainerState { Status = "running" });
        containers.Logs[containerId] = log;
        return containers;
    }
}
