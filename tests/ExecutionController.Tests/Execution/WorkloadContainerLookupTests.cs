using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;

namespace ExecutionController.Tests.Execution;

public class WorkloadContainerLookupTests
{
    private const string OlderContainerId = "container-older";
    private const string NewestContainerId = "container-newest";
    private static readonly ContainerState ExitedState = new() { Status = "exited" };

    /// <summary>A recreated container wins over the one it replaced.</summary>
    [Fact]
    public async Task FindNewestWorkloadContainerIdAsync_SeveralContainers_ReturnsTheNewest()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(OlderContainerId, workloadId, ExitedState, DateTime.UtcNow.AddHours(-1));
        containers.AddExisting(NewestContainerId, workloadId, ExitedState, DateTime.UtcNow);

        // Act
        var containerId = await containers.FindNewestWorkloadContainerIdAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(NewestContainerId, containerId);
    }

    [Fact]
    public async Task FindNewestWorkloadContainerIdAsync_OnlyAnotherWorkloadsContainer_ReturnsNull()
    {
        // Arrange
        var containers = new FakeContainerOperations();
        containers.AddExisting(NewestContainerId, Guid.NewGuid(), ExitedState);

        // Act
        var containerId = await containers.FindNewestWorkloadContainerIdAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(containerId);
    }
}
