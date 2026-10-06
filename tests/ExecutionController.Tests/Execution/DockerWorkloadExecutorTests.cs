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
    private const string RegistryUrl = "https://registry.example.ts.net:5443";
    private const string RegistryHost = "registry.example.ts.net:5443";
    private const string RegistryUsername = "registry-admin";
    private const string RegistryPassword = "registry-password";
    private const string SystemRegistryImage = RegistryHost + "/alice/trainer:v1";
    private const string NoSuchImage = "No such image";
    private const string PullFailedText = "could not be pulled";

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

    [Fact]
    public async Task StartAsync_ImageInSystemRegistry_PullsItWithTheRegistryCredentials()
    {
        // Arrange
        var images = new FakeImageOperations();
        var executor = CreateExecutorWithRegistry(images);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), SystemRegistryImage), CancellationToken.None);

        // Assert
        var auth = Assert.Single(images.Pulls).Auth;
        Assert.Equal(RegistryHost, auth!.ServerAddress);
        Assert.Equal(RegistryUsername, auth.Username);
        Assert.Equal(RegistryPassword, auth.Password);
    }

    /// <summary>The registry credentials must never be sent to another registry.</summary>
    [Theory]
    [InlineData("example/workload:latest")]
    [InlineData("ghcr.io/alice/trainer:v1")]
    [InlineData("registry.example.ts.net:5443.attacker.example/alice/trainer:v1")]
    public async Task StartAsync_ImageOutsideSystemRegistry_PullsItWithoutCredentials(string dockerImage)
    {
        // Arrange
        var images = new FakeImageOperations();
        var executor = CreateExecutorWithRegistry(images);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), dockerImage), CancellationToken.None);

        // Assert
        Assert.Null(Assert.Single(images.Pulls).Auth);
    }

    [Theory]
    [InlineData("https://registry.example.ts.net:5443")]
    [InlineData("http://registry.example.ts.net:5443/")]
    [InlineData("registry.example.ts.net:5443")]
    public async Task StartAsync_RegistryUrlWithOrWithoutScheme_SendsCredentialsForItsImages(string registryUrl)
    {
        // Arrange
        var images = new FakeImageOperations();
        var executor = CreateExecutorWithRegistry(images, registryUrl);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), SystemRegistryImage), CancellationToken.None);

        // Assert
        Assert.Equal(RegistryHost, Assert.Single(images.Pulls).Auth!.ServerAddress);
    }

    [Theory]
    [InlineData(null, RegistryUsername, RegistryPassword)]
    [InlineData(RegistryUrl, null, RegistryPassword)]
    [InlineData(RegistryUrl, RegistryUsername, null)]
    public async Task StartAsync_RegistryPartlyConfigured_PullsWithoutCredentials(
        string? registryUrl, string? registryUsername, string? registryPassword)
    {
        // Arrange
        var images = new FakeImageOperations();
        var executor = CreateExecutor(new FakeContainerOperations(), images: images,
            registryUrl: registryUrl, registryUsername: registryUsername, registryPassword: registryPassword);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), SystemRegistryImage), CancellationToken.None);

        // Assert
        Assert.Null(Assert.Single(images.Pulls).Auth);
    }

    /// <summary>An empty tag would make Docker pull every tag of the repository.</summary>
    [Theory]
    [InlineData("example/workload:v2", null)]
    [InlineData("example/workload", "latest")]
    [InlineData("localhost:5000/alice/trainer", "latest")]
    [InlineData("example/workload@sha256:4f5a", null)]
    public async Task StartAsync_Image_PullsOnlyTheTagItNames(string dockerImage, string? expectedTag)
    {
        // Arrange
        var images = new FakeImageOperations();
        var executor = CreateExecutor(new FakeContainerOperations(), images: images);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), dockerImage), CancellationToken.None);

        // Assert
        var pulled = Assert.Single(images.Pulls).Parameters;
        Assert.Equal(dockerImage, pulled.FromImage);
        Assert.Equal(expectedTag, pulled.Tag);
    }

    [Fact]
    public async Task StartAsync_PullFailsButImageIsLocal_StartsTheContainer()
    {
        // Arrange
        var images = new FakeImageOperations { OnPull = (_, _, _) => throw new InvalidOperationException("registry unreachable") };
        var executor = CreateExecutor(new FakeContainerOperations(), images: images);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Running, Assert.Single(events).StatusCode);
        Assert.NotEqual(string.Empty, handle.ContainerId);
    }

    [Fact]
    public async Task StartAsync_PullThrowsAndImageIsMissing_ReportsWhyThePullFailed()
    {
        // Arrange
        const string pullError = "unauthorized: authentication required";
        var images = new FakeImageOperations { OnPull = (_, _, _) => throw new InvalidOperationException(pullError) };
        var executor = CreateExecutor(ContainersWithoutTheImage(), images: images);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Equal(StatusCode.Failed, failed.StatusCode);
        Assert.Contains(pullError, failed.StatusText);
    }

    /// <summary>The daemon can report a pull error in its progress stream instead of the HTTP status.</summary>
    [Fact]
    public async Task StartAsync_DaemonStreamsAPullError_ReportsWhyThePullFailed()
    {
        // Arrange
        const string pullError = "manifest unknown";
        var images = new FakeImageOperations
        {
            OnPull = (_, _, progress) => progress.Report(new JSONMessage { Error = new JSONError { Message = pullError } }),
        };
        var executor = CreateExecutor(ContainersWithoutTheImage(), images: images);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains(pullError, Assert.Single(events).StatusText);
    }

    [Fact]
    public async Task StartAsync_DaemonStreamsOnlyAnErrorMessage_ReportsWhyThePullFailed()
    {
        // Arrange
        const string pullError = "toomanyrequests: rate limit exceeded";
        var images = new FakeImageOperations
        {
            OnPull = (_, _, progress) => progress.Report(new JSONMessage { ErrorMessage = pullError }),
        };
        var executor = CreateExecutor(ContainersWithoutTheImage(), images: images);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains(pullError, Assert.Single(events).StatusText);
    }

    [Fact]
    public async Task StartAsync_PullSucceedsButImageIsMissing_ReportsDockersOwnError()
    {
        // Arrange
        var images = new FakeImageOperations
        {
            OnPull = (_, _, progress) => progress.Report(new JSONMessage { Status = "Pull complete" }),
        };
        var executor = CreateExecutor(ContainersWithoutTheImage(), images: images);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Contains(NoSuchImage, failed.StatusText);
        Assert.DoesNotContain(PullFailedText, failed.StatusText);
    }

    [Fact]
    public async Task StartAsync_PullCancelled_ThrowsInsteadOfReportingFailed()
    {
        // Arrange
        var images = new FakeImageOperations { OnPull = (_, _, _) => throw new OperationCanceledException() };
        var executor = CreateExecutor(new FakeContainerOperations(), images: images);
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None));

        // Assert
        Assert.IsType<OperationCanceledException>(exception);
        Assert.Empty(events);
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
            new FakeImageOperations(),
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
        string? workloadNetwork = null, int stopGraceSeconds = 10, FakeImageOperations? images = null,
        string? registryUrl = null, string? registryUsername = null, string? registryPassword = null) =>
        new(containers,
            images ?? new FakeImageOperations(),
            Options.Create(new DockerWorkloadExecutorOptions
            {
                WorkloadNetwork = workloadNetwork,
                StopGraceSeconds = stopGraceSeconds,
                RegistryUrl = registryUrl,
                RegistryUsername = registryUsername,
                RegistryPassword = registryPassword,
            }),
            NullLogger<DockerWorkloadExecutor>.Instance,
            provisioner ?? new FakeExecutionDatabaseProvisioner());

    private static DockerWorkloadExecutor CreateExecutorWithRegistry(FakeImageOperations images, string registryUrl = RegistryUrl) =>
        CreateExecutor(new FakeContainerOperations(), images: images,
            registryUrl: registryUrl, registryUsername: RegistryUsername, registryPassword: RegistryPassword);

    /// <summary>Docker's response when the image isn't on the host.</summary>
    private static FakeContainerOperations ContainersWithoutTheImage() => new()
    {
        OnCreate = _ => throw new DockerImageNotFoundException(HttpStatusCode.NotFound, NoSuchImage),
    };

    private static List<StatusChangedEvent> RecordEvents(DockerWorkloadExecutor executor)
    {
        var events = new List<StatusChangedEvent>();
        executor.StatusChanged += (_, statusChangedEvent) => events.Add(statusChangedEvent);
        return events;
    }

    private static StartCommand NewStartCommand(Guid workloadId, string dockerImage = "example/workload:latest") => new(
        workloadId,
        DockerImage: dockerImage,
        VCpu: 1,
        RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))]);
}
