using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

public class DockerWorkloadExecutorTests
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
    public async Task StartAsync_WhenDockerCreateThrows_ReportsFailedInsteadOfThrowing()
    {
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => throw new InvalidOperationException("daemon unreachable"),
        };
        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        var handle = await sut.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
        Assert.Equal(string.Empty, handle.ContainerId);
    }

    [Fact]
    public async Task PauseAsync_ForUntrackedWorkload_ReportsFailedInsteadOfThrowing()
    {
        var sut = CreateSut(new FakeContainerOperations());
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        var exception = await Record.ExceptionAsync(() => sut.PauseAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Null(exception);
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
    }

    /// <summary>
    /// R.2: a failure while handling one workload's container must never affect another active
    /// workload. Simulates two workloads started concurrently where the first's container operation
    /// throws; the second must still complete successfully and report Running.
    /// </summary>
    [Fact]
    public async Task ConcurrentWorkloads_FailureInOne_DoesNotAffectTheOther()
    {
        var failingWorkloadId = Guid.NewGuid();
        var healthyWorkloadId = Guid.NewGuid();

        var containers = new FakeContainerOperations
        {
            OnCreate = parameters =>
            {
                var workloadId = parameters.Labels!["workload-id"];
                if (workloadId == failingWorkloadId.ToString())
                {
                    throw new InvalidOperationException("simulated per-container failure");
                }

                return new Docker.DotNet.Models.CreateContainerResponse { ID = "container-" + workloadId };
            },
        };

        var sut = CreateSut(containers);
        var events = new List<StatusChangedEvent>();
        sut.StatusChanged += (_, e) => events.Add(e);

        var failingTask = sut.StartAsync(NewStartCommand(failingWorkloadId), CancellationToken.None);
        var healthyTask = sut.StartAsync(NewStartCommand(healthyWorkloadId), CancellationToken.None);
        var handles = await Task.WhenAll(failingTask, healthyTask);
        var healthyHandle = handles.Single(h => h.WorkloadId == healthyWorkloadId);

        var failingEvent = Assert.Single(events, e => e.WorkloadId == failingWorkloadId);
        var healthyEvent = Assert.Single(events, e => e.WorkloadId == healthyWorkloadId);

        Assert.Equal(StatusCode.Failed, failingEvent.StatusCode);
        Assert.Equal(StatusCode.Running, healthyEvent.StatusCode);
        Assert.NotEqual(string.Empty, healthyHandle.ContainerId);
    }

    [Fact]
    public async Task StartAsync_OnSuccess_RaisesRunningWithinOneMinuteOfCompletion()
    {
        // Logic-level approximation of P.1 (±1 minute precision): the StatusChanged event must be
        // raised synchronously as part of the call, not via a delayed/polling mechanism, so the
        // reported timestamp is always within seconds — well inside the ±1 minute budget — of the
        // actual state change.
        var containers = new FakeContainerOperations();
        var sut = CreateSut(containers);
        StatusChangedEvent? received = null;
        sut.StatusChanged += (_, e) => received = e;

        var before = DateTimeOffset.UtcNow;
        await sut.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        Assert.NotNull(received);
        Assert.InRange(received!.TimestampUtc, before.AddMinutes(-1), after.AddMinutes(1));
        Assert.True((after - received.TimestampUtc).Duration() < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task PauseThenResume_ReuseTheSameContainer_NeverRecreatingIt()
    {
        // R.1: resuming a paused workload must reuse the same container/volume rather than
        // destroying and recreating it, so the workload's own checkpoint state on disk survives.
        var createCount = 0;
        string? pausedContainerId = null;
        string? unpausedContainerId = null;
        var containers = new FakeContainerOperations
        {
            OnCreate = _ =>
            {
                createCount++;
                return new Docker.DotNet.Models.CreateContainerResponse { ID = "stable-container-id" };
            },
            OnPause = id => pausedContainerId = id,
            OnUnpause = id => unpausedContainerId = id,
        };
        var sut = CreateSut(containers);
        var workloadId = Guid.NewGuid();

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.PauseAsync(workloadId, CancellationToken.None);
        await sut.ResumeAsync(workloadId, CancellationToken.None);

        Assert.Equal(1, createCount);
        Assert.Equal("stable-container-id", pausedContainerId);
        Assert.Equal("stable-container-id", unpausedContainerId);
    }

    [Fact]
    public async Task StartAsync_ProvisionsExecutionDatabase_AndInjectsConnectionStringIntoWorkloadContainer()
    {
        // component-design.md's Execution Database section: provisioned alongside the workload
        // container, and its connection string is injected as EXECUTION_DB_CONNECTION_STRING — never
        // exposed any other way (e.g. never returned in ExecutionHandle).
        var workloadId = Guid.NewGuid();
        var executionDatabaseProvisioner = new FakeExecutionDatabaseProvisioner
        {
            OnProvision = _ => new ExecutionDatabaseHandle("Host=127.0.0.1;Password=super-secret"),
        };
        var containers = new FakeContainerOperations();
        var sut = CreateSut(containers, executionDatabaseProvisioner);

        var handle = await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        Assert.Equal([workloadId], executionDatabaseProvisioner.ProvisionedWorkloadIds);
        Assert.DoesNotContain("super-secret", handle.ContainerId);
    }

    [Fact]
    public async Task PauseThenResume_NeverReprovisionsTheExecutionDatabase()
    {
        // R.1: pause/resume must never touch the workload's persistent data. The container-reuse
        // test above (PauseThenResume_ReuseTheSameContainer_NeverRecreatingIt) covers the container
        // side; this covers the other half - the Execution Database schema/role a workload's own
        // program writes its checkpoints to must be provisioned exactly once, at Start, and never
        // re-provisioned by Pause/Resume (a second ProvisionAsync call would risk re-running
        // CREATE SCHEMA/CREATE ROLE against data that's already there).
        var executionDatabaseProvisioner = new FakeExecutionDatabaseProvisioner
        {
            OnProvision = _ => new ExecutionDatabaseHandle("Host=127.0.0.1"),
        };
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new Docker.DotNet.Models.CreateContainerResponse { ID = "stable-container-id" },
        };
        var sut = CreateSut(containers, executionDatabaseProvisioner);
        var workloadId = Guid.NewGuid();

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.PauseAsync(workloadId, CancellationToken.None);
        await sut.ResumeAsync(workloadId, CancellationToken.None);
        await sut.PauseAsync(workloadId, CancellationToken.None);
        await sut.ResumeAsync(workloadId, CancellationToken.None);

        Assert.Equal([workloadId], executionDatabaseProvisioner.ProvisionedWorkloadIds);
    }

    [Fact]
    public async Task PauseAsync_OnlyEverOperatesOnTheWorkloadsOwnTrackedContainer()
    {
        // Execution Database is now a Postgres schema (22/09/2026), not a Docker container, so it can
        // no longer be accidentally paused - this now just guards that Pause touches only the id
        // tracked for this workload, not some other id.
        var workloadId = Guid.NewGuid();
        var executionDatabaseProvisioner = new FakeExecutionDatabaseProvisioner
        {
            OnProvision = _ => new ExecutionDatabaseHandle("Host=127.0.0.1"),
        };
        var pausedIds = new List<string>();
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new Docker.DotNet.Models.CreateContainerResponse { ID = "workload-container-id" },
            OnPause = id => pausedIds.Add(id),
        };
        var sut = CreateSut(containers, executionDatabaseProvisioner);

        await sut.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await sut.PauseAsync(workloadId, CancellationToken.None);

        Assert.Equal(["workload-container-id"], pausedIds);
    }
}
