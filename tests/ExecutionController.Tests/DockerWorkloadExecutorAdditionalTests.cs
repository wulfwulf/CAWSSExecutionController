using Contracts;
using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// StopAsync, the exit watcher, the "terminal status exactly once" guarantee and the public constructor.
/// </summary>
public class DockerWorkloadExecutorAdditionalTests
{
    private static DockerWorkloadExecutor CreateSut(
        FakeContainerOperations containers, FakeExecutionDatabaseProvisioner? executionDatabaseProvisioner = null) =>
        new(containers,
            Options.Create(new DockerWorkloadExecutorOptions()),
            NullLogger<DockerWorkloadExecutor>.Instance,
            executionDatabaseProvisioner ?? new FakeExecutionDatabaseProvisioner());

    private static StartCommand NewStartCommand(Guid workloadId) => new(
        workloadId,
        DockerImage: "example/workload:latest",
        VCpu: 1,
        RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))]);

    [Fact]
    public async Task StopAsync_ForTrackedWorkload_StopsContainerAndRaisesCompleted()
    {
        var stoppedIds = new List<string>();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnStop = (id, parameters) => stoppedIds.Add(id),
        };
        var sut = CreateSut(containers);
        var workloadId = Guid.NewGuid();
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.StopAsync(workloadId, CancellationToken.None);

        Assert.Equal(["container-1"], stoppedIds);
        Assert.Contains(events, e => e.StatusCode == StatusCode.Completed && e.WorkloadId == workloadId);
    }

    [Fact]
    public async Task StopAsync_UsesConfiguredStopGraceSecondsAsWaitBeforeKill()
    {
        ContainerStopParameters? captured = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnStop = (_, parameters) => captured = parameters,
        };
        var sut = new DockerWorkloadExecutor(
            containers,
            Options.Create(new DockerWorkloadExecutorOptions { StopGraceSeconds = 42 }),
            NullLogger<DockerWorkloadExecutor>.Instance,
            new FakeExecutionDatabaseProvisioner());
        var workloadId = Guid.NewGuid();

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.StopAsync(workloadId, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(42u, captured!.WaitBeforeKillSeconds);
    }

    [Fact]
    public async Task StopAsync_CalledTwice_ReportsTerminalStatusExactlyOnce()
    {
        // R.3: a repeated StopAsync call must not raise a second Completed event.
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = "container-1" } };
        var sut = CreateSut(containers);
        var workloadId = Guid.NewGuid();
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.StopAsync(workloadId, CancellationToken.None);
        await sut.StopAsync(workloadId, CancellationToken.None);

        Assert.Single(events, e => e.StatusCode == StatusCode.Completed);
    }

    [Fact]
    public async Task WatchForExitAsync_WhenContainerExitsWithCodeZero_ReportsCompleted()
    {
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 0 },
        };
        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        Assert.Contains(events, e => e.StatusCode == StatusCode.Completed && e.WorkloadId == workloadId);
    }

    [Fact]
    public async Task WatchForExitAsync_WhenContainerExitsWithNonZeroCode_ReportsFailed()
    {
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 137 },
        };
        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        var failed = Assert.Single(events, e => e.StatusCode == StatusCode.Failed);
        Assert.Contains("137", failed.StatusText);
    }

    [Fact]
    public async Task StartAsync_WhenDockerRefusesToStartTheContainer_ReportsFailedInsteadOfThrowing()
    {
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnStart = _ => false,
        };
        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        var handle = await sut.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        var failed = Assert.Single(events);
        Assert.Equal(StatusCode.Failed, failed.StatusCode);
        Assert.Contains("refused to start", failed.StatusText);
        Assert.Equal(string.Empty, handle.ContainerId);
    }

    [Fact]
    public async Task PauseAsync_FailingAfterTheContainerAlreadyExited_DoesNotOverwriteTheEarlierCompletedStatus()
    {
        // A Pause failing (409) after the container already exited and reported Completed must not
        // raise a Failed event.
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = "container-1" },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 0 }, // exits cleanly, almost immediately
            OnPause = _ => throw new Docker.DotNet.DockerApiException(
                System.Net.HttpStatusCode.Conflict, "container container-1 is not running"),
        };
        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        Assert.Contains(events, e => e.StatusCode == StatusCode.Completed); // exited before the Pause

        await sut.PauseAsync(workloadId, CancellationToken.None);

        Assert.DoesNotContain(events, e => e.StatusCode == StatusCode.Failed);
        Assert.Single(events, e => e.StatusCode is StatusCode.Completed or StatusCode.Failed);
    }

    [Fact]
    public async Task PublicConstructor_WiresARealExecutionDatabaseProvisioner()
    {
        // The public constructor wires a real ExecutionDatabaseProvisioner. Pointed at a refused
        // loopback address, the start must end as Failed rather than throw.
        var containers = new FakeContainerOperations();
        var refusedPort = LoopbackWebSocketServer.GetFreeLoopbackPort();
        var sut = new DockerWorkloadExecutor(
            containers,
            Options.Create(new DockerWorkloadExecutorOptions()),
            Options.Create(new ExecutionDatabaseProvisionerOptions
            {
                SystemDatabaseConnectionString =
                    $"Host=127.0.0.1;Port={refusedPort};Database=CAWSS;Username=postgres;Password=x;Timeout=2",
            }),
            NullLogger<DockerWorkloadExecutor>.Instance);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        var handle = await sut.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        Assert.Contains(events, e => e.StatusCode == StatusCode.Failed);
        Assert.Equal(string.Empty, handle.ContainerId);
    }
}
