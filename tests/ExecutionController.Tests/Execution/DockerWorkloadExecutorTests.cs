using System.Net;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

public class DockerWorkloadExecutorTests
{
    private const string ContainerId = "container-1";

    [Fact]
    public async Task StartAsync_ConfiguredWorkloadNetwork_InjectsDatabaseConnectionAndJoinsTheNetwork()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = parameters =>
            {
                created = parameters;
                return new CreateContainerResponse { ID = ContainerId };
            },
        };
        var provisioner = new FakeExecutionDatabaseProvisioner
        {
            OnProvision = _ => new ExecutionDatabaseHandle("Host=postgres;Username=r", "postgresql://r:p@postgres:5432/CAWSS"),
        };
        var executor = CreateExecutor(containers, provisioner, workloadNetwork: "cawss-execution-db");

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains("EXECUTION_DB_CONNECTION_STRING=Host=postgres;Username=r", created!.Env);
        Assert.Contains("EXECUTION_DB_URL=postgresql://r:p@postgres:5432/CAWSS", created.Env);
        Assert.Equal("cawss-execution-db", created.HostConfig.NetworkMode);
    }

    [Fact]
    public async Task StartAsync_NoWorkloadNetwork_UsesDockersDefault()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = parameters =>
            {
                created = parameters;
                return new CreateContainerResponse { ID = ContainerId };
            },
        };
        var executor = CreateExecutor(containers);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Null(created!.HostConfig.NetworkMode);
    }

    /// <summary>The connection string is only injected into the container, never returned.</summary>
    [Fact]
    public async Task StartAsync_Workload_ProvisionsItsExecutionDatabaseOnce()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var provisioner = new FakeExecutionDatabaseProvisioner
        {
            OnProvision = _ => new ExecutionDatabaseHandle("Host=127.0.0.1;Password=super-secret"),
        };
        var executor = CreateExecutor(new FakeContainerOperations(), provisioner);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([workloadId], provisioner.ProvisionedWorkloadIds);
        Assert.DoesNotContain("super-secret", handle.ContainerId);
    }

    /// <summary>P.1: StatusChanged is raised synchronously as part of the call.</summary>
    [Fact]
    public async Task StartAsync_Succeeds_RaisesRunningWithinOneMinute()
    {
        // Arrange
        var executor = CreateExecutor(new FakeContainerOperations());
        var events = RecordEvents(executor);
        var before = DateTimeOffset.UtcNow;

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var running = Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Running);
        Assert.InRange(running.TimestampUtc, before, before.AddMinutes(1));
    }

    [Fact]
    public async Task StartAsync_DockerCreateThrows_ReportsFailedWithoutContainer()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnCreate = _ => throw new InvalidOperationException("daemon unreachable") };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
        Assert.Equal(string.Empty, handle.ContainerId);
    }

    [Fact]
    public async Task StartAsync_DockerRefusesToStart_ReportsFailedWithoutContainer()
    {
        // Arrange
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnStart = _ => false,
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Equal(StatusCode.Failed, failed.StatusCode);
        Assert.Contains("refused to start", failed.StatusText);
        Assert.Equal(string.Empty, handle.ContainerId);
    }

    /// <summary>R.2: one workload's failure must never affect another active workload.</summary>
    [Fact]
    public async Task StartAsync_ConcurrentWorkloadsAndOneFails_TheOtherStillRuns()
    {
        // Arrange
        var failingWorkloadId = Guid.NewGuid();
        var healthyWorkloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = parameters => parameters.Labels!["workload-id"] == failingWorkloadId.ToString()
                ? throw new InvalidOperationException("simulated per-container failure")
                : new CreateContainerResponse { ID = "container-" + parameters.Labels["workload-id"] },
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handles = await Task.WhenAll(
            executor.StartAsync(NewStartCommand(failingWorkloadId), CancellationToken.None),
            executor.StartAsync(NewStartCommand(healthyWorkloadId), CancellationToken.None));

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events, statusChangedEvent => statusChangedEvent.WorkloadId == failingWorkloadId).StatusCode);
        Assert.Equal(StatusCode.Running, Assert.Single(events, statusChangedEvent => statusChangedEvent.WorkloadId == healthyWorkloadId).StatusCode);
        Assert.NotEqual(string.Empty, handles.Single(handle => handle.WorkloadId == healthyWorkloadId).ContainerId);
    }

    [Fact]
    public async Task StartAsync_ContainerExitsWithCodeZero_ReportsCompleted()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 0 },
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Contains(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed && statusChangedEvent.WorkloadId == workloadId);
    }

    [Fact]
    public async Task StartAsync_ContainerExitsWithNonZeroCode_ReportsFailedWithTheCode()
    {
        // Arrange
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 137 },
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains("137", Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Failed).StatusText);
    }

    /// <summary>The public constructor wires a real ExecutionDatabaseProvisioner. Pointed at a refused
    /// loopback port, the start ends as Failed rather than throwing.</summary>
    [Fact]
    public async Task StartAsync_PublicConstructorAndUnreachableDatabase_ReportsFailed()
    {
        // Arrange
        var refusedPort = LoopbackWebSocketServer.GetFreeLoopbackPort();
        var executor = new DockerWorkloadExecutor(
            new FakeContainerOperations(),
            Options.Create(new DockerWorkloadExecutorOptions()),
            Options.Create(new ExecutionDatabaseProvisionerOptions
            {
                SystemDatabaseConnectionString =
                    $"Host=127.0.0.1;Port={refusedPort};Database=CAWSS;Username=postgres;Password=x;Timeout=2",
            }),
            NullLogger<DockerWorkloadExecutor>.Instance);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Failed);
        Assert.Equal(string.Empty, handle.ContainerId);
    }

    [Fact]
    public async Task PauseAsync_UntrackedWorkload_ReportsFailedWithoutThrowing()
    {
        // Arrange
        var executor = CreateExecutor(new FakeContainerOperations());
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.PauseAsync(Guid.NewGuid(), CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
    }

    [Fact]
    public async Task PauseAsync_StartedWorkload_PausesOnlyItsOwnContainer()
    {
        // Arrange
        var pausedIds = new List<string>();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnPause = id => pausedIds.Add(id),
        };
        var executor = CreateExecutor(containers);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], pausedIds);
    }

    /// <summary>A pause failing (409) after the container already exited and reported Completed must
    /// not add a Failed status.</summary>
    [Fact]
    public async Task PauseAsync_ContainerAlreadyExited_KeepsTheCompletedStatus()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 0 },
            OnPause = _ => throw new DockerApiException(HttpStatusCode.Conflict, "container container-1 is not running"),
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(
            StatusCode.Completed,
            Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode is StatusCode.Completed or StatusCode.Failed).StatusCode);
    }

    /// <summary>R.1: resume reuses the same container, so the workload's state survives.</summary>
    [Fact]
    public async Task ResumeAsync_PausedWorkload_UnpausesTheSameContainerWithoutRecreatingIt()
    {
        // Arrange
        var createCount = 0;
        string? unpausedContainerId = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = _ =>
            {
                createCount++;
                return new CreateContainerResponse { ID = ContainerId };
            },
            OnUnpause = id => unpausedContainerId = id,
        };
        var executor = CreateExecutor(containers);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Act
        await executor.ResumeAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(1, createCount);
        Assert.Equal(ContainerId, unpausedContainerId);
    }

    /// <summary>R.1: the Execution Database is provisioned once at start, never by pause or resume.</summary>
    [Fact]
    public async Task ResumeAsync_AfterSeveralPauses_NeverProvisionsTheDatabaseAgain()
    {
        // Arrange
        var provisioner = new FakeExecutionDatabaseProvisioner { OnProvision = _ => new ExecutionDatabaseHandle("Host=127.0.0.1") };
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers, provisioner);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await executor.PauseAsync(workloadId, CancellationToken.None);
        await executor.ResumeAsync(workloadId, CancellationToken.None);
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Act
        await executor.ResumeAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal([workloadId], provisioner.ProvisionedWorkloadIds);
    }

    [Fact]
    public async Task StopAsync_StartedWorkload_StopsItsContainerAndReportsCompleted()
    {
        // Arrange
        var stoppedIds = new List<string>();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnStop = (id, _) => stoppedIds.Add(id),
        };
        var executor = CreateExecutor(containers);
        var workloadId = Guid.NewGuid();
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], stoppedIds);
        Assert.Contains(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed && statusChangedEvent.WorkloadId == workloadId);
    }

    [Fact]
    public async Task StopAsync_ConfiguredGracePeriod_WaitsThatLongBeforeKilling()
    {
        // Arrange
        ContainerStopParameters? stopParameters = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnStop = (_, parameters) => stopParameters = parameters,
        };
        var executor = CreateExecutor(containers, stopGraceSeconds: 42);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(42u, stopParameters!.WaitBeforeKillSeconds);
    }

    /// <summary>R.3: a repeated stop must not report a second terminal status.</summary>
    [Fact]
    public async Task StopAsync_CalledTwice_ReportsCompletedOnce()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers);
        var workloadId = Guid.NewGuid();
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed);
    }

    private static DockerWorkloadExecutor CreateExecutor(
        FakeContainerOperations containers, FakeExecutionDatabaseProvisioner? provisioner = null,
        string? workloadNetwork = null, int stopGraceSeconds = 10) =>
        new(containers,
            Options.Create(new DockerWorkloadExecutorOptions { WorkloadNetwork = workloadNetwork, StopGraceSeconds = stopGraceSeconds }),
            NullLogger<DockerWorkloadExecutor>.Instance,
            provisioner ?? new FakeExecutionDatabaseProvisioner());

    private static List<StatusChangedEvent> RecordEvents(DockerWorkloadExecutor executor)
    {
        var events = new List<StatusChangedEvent>();
        executor.StatusChanged += (_, statusChangedEvent) => events.Add(statusChangedEvent);
        return events;
    }

    private static StartCommand NewStartCommand(Guid workloadId) => new(
        workloadId,
        DockerImage: "example/workload:latest",
        VCpu: 1,
        RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))]);
}
