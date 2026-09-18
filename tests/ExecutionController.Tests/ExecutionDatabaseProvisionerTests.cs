using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// ExecutionDatabaseProvisioner is the class that actually creates the per-workload PostgreSQL
/// container (component-design.md). DockerWorkloadExecutorTests only ever exercises this indirectly
/// through FakeExecutionDatabaseProvisioner, so these tests cover the real implementation directly
/// against FakeContainerOperations - including the container-Env wiring, the "pick whichever attached
/// network actually has an IP" logic (Docker Engine API 1.45+ note in the source), and the failure
/// paths that must throw rather than silently return a broken/empty connection string.
/// </summary>
public class ExecutionDatabaseProvisionerTests
{
    private static ExecutionDatabaseProvisioner CreateSut(
        FakeContainerOperations containers, string postgresImage = "postgres:16") =>
        new(containers,
            Options.Create(new DockerWorkloadExecutorOptions { ExecutionDatabasePostgresImage = postgresImage }),
            NullLogger.Instance);

    private static FakeContainerOperations ContainersWithBridgeNetwork(string ip = "172.17.0.5") => new()
    {
        OnInspect = id => new ContainerInspectResponse
        {
            ID = id,
            NetworkSettings = new NetworkSettings
            {
                Networks = new Dictionary<string, EndpointSettings>
                {
                    ["bridge"] = new EndpointSettings { IPAddress = ip },
                },
            },
        },
    };

    [Fact]
    public async Task ProvisionAsync_WhenImageNotConfigured_ThrowsWithoutTouchingDocker()
    {
        var createCalled = false;
        var containers = new FakeContainerOperations { OnCreate = _ => { createCalled = true; return new CreateContainerResponse(); } };
        var sut = CreateSut(containers, postgresImage: string.Empty);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.False(createCalled);
    }

    [Fact]
    public async Task ProvisionAsync_OnSuccess_ReturnsConnectionStringBuiltFromInspectedNetworkAddress()
    {
        var containers = ContainersWithBridgeNetwork("172.17.0.9");
        var sut = CreateSut(containers);

        var handle = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Contains("Host=172.17.0.9", handle.ConnectionString);
        Assert.Contains("Port=5432", handle.ConnectionString);
        Assert.Contains("Database=execution_db", handle.ConnectionString);
        Assert.Contains("Username=execution_db_user", handle.ConnectionString);
        Assert.Contains("Password=", handle.ConnectionString);
    }

    [Fact]
    public async Task ProvisionAsync_GeneratesADifferentPasswordEachCall()
    {
        var sut = CreateSut(ContainersWithBridgeNetwork());

        var first = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);
        var second = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.NotEqual(first.ConnectionString, second.ConnectionString);
    }

    [Fact]
    public async Task ProvisionAsync_LabelsContainerWithWorkloadIdAndExecutionDatabaseRole()
    {
        CreateContainerParameters? captured = null;
        var containers = ContainersWithBridgeNetwork();
        containers.OnCreate = parameters => { captured = parameters; return new CreateContainerResponse { ID = "execdb-id" }; };
        var sut = CreateSut(containers);
        var workloadId = Guid.NewGuid();

        await sut.ProvisionAsync(workloadId, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(workloadId.ToString(), captured!.Labels!["workload-id"]);
        Assert.Equal("execution-database", captured.Labels["role"]);
        Assert.Equal($"execdb-{workloadId}", captured.Name);
        Assert.Contains(captured.Env!, e => e.StartsWith("POSTGRES_USER=execution_db_user", StringComparison.Ordinal));
        Assert.Contains(captured.Env!, e => e.StartsWith("POSTGRES_DB=execution_db", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProvisionAsync_WhenDockerRefusesToStart_Throws()
    {
        var containers = ContainersWithBridgeNetwork();
        containers.OnStart = _ => false;
        var sut = CreateSut(containers);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ProvisionAsync_WhenNoNetworkHasAnAddress_Throws()
    {
        var containers = new FakeContainerOperations
        {
            OnInspect = id => new ContainerInspectResponse
            {
                ID = id,
                NetworkSettings = new NetworkSettings { Networks = new Dictionary<string, EndpointSettings>() },
            },
        };
        var sut = CreateSut(containers);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ProvisionAsync_WhenNetworksDictionaryItselfIsNull_Throws()
    {
        // Distinct from NetworkSettings being null entirely (covered below): here NetworkSettings is
        // present but its Networks dictionary is null, exercising the other side of the `?.` chain.
        var containers = new FakeContainerOperations
        {
            OnInspect = id => new ContainerInspectResponse { ID = id, NetworkSettings = new NetworkSettings { Networks = null } },
        };
        var sut = CreateSut(containers);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ProvisionAsync_WhenNetworkSettingsIsNull_Throws()
    {
        var containers = new FakeContainerOperations
        {
            OnInspect = id => new ContainerInspectResponse { ID = id, NetworkSettings = null },
        };
        var sut = CreateSut(containers);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ProvisionAsync_WhenMultipleNetworksAttached_PicksTheOneWithANonEmptyAddress()
    {
        var containers = new FakeContainerOperations
        {
            OnInspect = id => new ContainerInspectResponse
            {
                ID = id,
                NetworkSettings = new NetworkSettings
                {
                    Networks = new Dictionary<string, EndpointSettings>
                    {
                        ["isolated"] = new EndpointSettings { IPAddress = "" },
                        ["bridge"] = new EndpointSettings { IPAddress = "172.17.0.42" },
                    },
                },
            },
        };
        var sut = CreateSut(containers);

        var handle = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Contains("Host=172.17.0.42", handle.ConnectionString);
    }
}
