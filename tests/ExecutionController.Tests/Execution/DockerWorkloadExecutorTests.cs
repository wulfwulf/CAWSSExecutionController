using System.Net;
using System.Runtime.Versioning;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging;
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
    private const string RunningState = "running";
    private const string PausedState = "paused";
    private const string ExitedState = "exited";
    private const string CreatedState = "created";
    private const string DeadState = "dead";
    private const string RestartingState = "restarting";
    private const string DaemonUnreachable = "daemon unreachable";
    private const string WorkloadIdLabel = WorkloadContainerLookup.WorkloadIdLabel;
    private const string MissingContainerStatusText = DockerWorkloadExecutor.MissingContainerStatusText;
    private const string RestartedStatusText = DockerWorkloadExecutor.RestartedStatusText;
    private const long KilledBySigkillExitCode = 137;
    private const long KilledBySigtermExitCode = 143;
    private const int StartedBeforeBootHours = -3;
    private const int StartedAfterBootHours = 1;
    private const long BytesPerMegabyte = 1024 * 1024;
    private const int PeakMemoryMb = 640;
    private const int EnergySampleIntervalSeconds = 5;
    private const long MicrosecondsPerSecond = 1_000_000;
    private const string NoNetwork = "none";
    private const string TmpPath = "/tmp";
    private const UnixFileMode AnyUserReadWriteExecute = (UnixFileMode)0b111_111_111;
    private static readonly DateTimeOffset HostBootUtc = new(2026, 10, 7, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StartedBeforeBootUtc = HostBootUtc.AddHours(StartedBeforeBootHours);
    private static readonly DateTimeOffset StartedAfterBootUtc = HostBootUtc.AddHours(StartedAfterBootHours);

    /// <summary>Workloads get no database connection or other environment from the system.</summary>
    [Fact]
    public async Task StartAsync_Workload_GetsNoEnvironment()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Null(created!.Env);
    }

    /// <summary>A workload runs untrusted code, so it can't reach the network, the host's services or the internet.</summary>
    [Fact]
    public async Task StartAsync_Workload_GetsNoNetwork()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(NoNetwork, created!.HostConfig.NetworkMode);
    }

    [Fact]
    public async Task StartAsync_Workload_DropsAllCapabilitiesAndPrivilegeGain()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(["ALL"], created!.HostConfig.CapDrop);
        Assert.Equal(["no-new-privileges"], created.HostConfig.SecurityOpt);
    }

    [Theory]
    [InlineData(null, 512L)]
    [InlineData(100L, 100L)]
    public async Task StartAsync_PidsLimit_GivesTheContainerThatLimit(long? configuredLimit, long expectedLimit)
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters), pidsLimit: configuredLimit);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(expectedLimit, created!.HostConfig.PidsLimit);
    }

    /// <summary>The configured user wins over the image's own, which is often root.</summary>
    [Theory]
    [InlineData(null, "65534:65534")]
    [InlineData("1000:1000", "1000:1000")]
    public async Task StartAsync_User_RunsTheContainerAsThatUser(string? configuredUser, string expectedUser)
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters), user: configuredUser);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(expectedUser, created!.User);
    }

    [Fact]
    public async Task StartAsync_Workload_MakesTheRootFileSystemReadOnlyWithAWritableTmp()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.True(created!.HostConfig.ReadonlyRootfs);
        Assert.Equal([TmpPath], created.HostConfig.Tmpfs.Keys);
    }

    /// <summary>Docker refuses two mounts at one path; the output volume is writable there already.</summary>
    [Fact]
    public async Task StartAsync_OutputPathIsTmp_MountsNoTmpfs()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid(), outputPath: TmpPath), CancellationToken.None);

        // Assert
        Assert.Null(created!.HostConfig.Tmpfs);
    }

    /// <summary>Docker creates the volume's directory owned by root, and the workload runs as another user.</summary>
    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task StartAsync_Workload_MakesItsOutputVolumeWritableByAnyUser()
    {
        // Arrange
        var volumes = new FakeVolumeOperations();
        var executor = CreateExecutor(new FakeContainerOperations(), volumes: volumes);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(AnyUserReadWriteExecute, File.GetUnixFileMode(volumes.Mountpoint));
    }

    [Fact]
    public async Task StartAsync_OutputVolumeNotMounted_ReportsFailedSayingWhatToMount()
    {
        // Arrange
        var volumes = new FakeVolumeOperations { Mountpoint = Path.Combine(Path.GetTempPath(), $"not-mounted-{Guid.NewGuid()}") };
        var containers = new FakeContainerOperations();
        var executor = CreateExecutor(containers, volumes: volumes);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Equal((StatusCode.Failed, true, 0), (failed.StatusCode, failed.StatusText!.Contains("read-write"), containers.CreateCount));
    }

    /// <summary>R.2: by default a workload's disk I/O yields to the platform's own containers (weight 500).</summary>
    [Theory]
    [InlineData(null, (ushort)100)]
    [InlineData((ushort)300, (ushort)300)]
    public async Task StartAsync_BlkioWeight_GivesTheContainerThatWeight(ushort? configuredWeight, ushort expectedWeight)
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters), blkioWeight: configuredWeight);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(expectedWeight, created!.HostConfig.BlkioWeight);
    }

    /// <summary>A vCPU is a CPU-time quota (docker run --cpus), not dedicated cores.</summary>
    [Theory]
    [InlineData(1, 1_000_000_000L)]
    [InlineData(2, 2_000_000_000L)]
    public async Task StartAsync_VCpu_SetsThatCpuQuota(int vCpu, long expectedNanoCpus)
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));
        var command = NewStartCommand(Guid.NewGuid()) with { VCpu = vCpu };

        // Act
        await executor.StartAsync(command, CancellationToken.None);

        // Assert
        Assert.Equal(expectedNanoCpus, created!.HostConfig.NanoCPUs);
    }

    /// <summary>E.g. a kernel without Block I/O weight support: Docker discards the weight but runs the container.</summary>
    [Fact]
    public async Task StartAsync_DockerReturnsWarnings_LogsThemAndStillStarts()
    {
        // Arrange
        const string warning = "Your kernel does not support Block I/O weight or the cgroup is not mounted. Weight discarded.";
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId, Warnings = [warning] } };
        var logger = new CapturingLogger<DockerWorkloadExecutor>();
        var executor = CreateExecutor(containers, logger: logger);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(warning));
        Assert.Equal(StatusCode.Running, Assert.Single(events).StatusCode);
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

    /// <summary>The Backend API learns how much memory the run needed, whether it completed or failed.</summary>
    [Theory]
    [InlineData(0, StatusCode.Completed)]
    [InlineData(1, StatusCode.Failed)]
    public async Task StartAsync_ContainerExits_ReportsItsPeakMemoryWithTheFinalStatus(long exitCode, string expectedStatusCode)
    {
        // Arrange
        using var cgroup = new TemporaryCgroupHierarchy();
        cgroup.WriteMemory(ContainerId, PeakMemoryMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = exitCode },
        };
        var executor = CreateExecutor(containers, cgroupPath: cgroup.CgroupPath);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(PeakMemoryMb, Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == expectedStatusCode).PeakMemoryMb);
    }

    /// <summary>R.2: measuring memory never fails a workload.</summary>
    [Fact]
    public async Task StartAsync_MemoryCannotBeSampled_ReportsCompletedWithoutPeakMemory()
    {
        // Arrange
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = 0 },
        };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Null(Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed).PeakMemoryMb);
    }

    /// <summary>US 4.2: the output volume is named after the workload and labelled with its id.</summary>
    [Fact]
    public async Task StartAsync_Workload_CreatesItsLabelledOutputVolume()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var volumes = new FakeVolumeOperations();
        var executor = CreateExecutor(new FakeContainerOperations(), volumes: volumes);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        var created = Assert.Single(volumes.Creates);
        Assert.Equal($"cawss-output-{workloadId}", created.Name);
        Assert.Equal(workloadId.ToString(), created.Labels[WorkloadContainerLookup.WorkloadIdLabel]);
    }

    /// <summary>US 4.2: the volume is mounted where the workload's program already writes its output.</summary>
    [Fact]
    public async Task StartAsync_OutputPathGiven_MountsTheOutputVolumeThere()
    {
        // Arrange
        const string outputPath = "/results";
        const string volumeMountType = "volume";
        var workloadId = Guid.NewGuid();
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(workloadId, outputPath: outputPath), CancellationToken.None);

        // Assert
        var mount = Assert.Single(created!.HostConfig.Mounts);
        Assert.Equal((volumeMountType, WorkloadOutputVolume.NameFor(workloadId), outputPath), (mount.Type, mount.Source, mount.Target));
    }

    [Fact]
    public async Task StartAsync_NoOutputPath_MountsTheOutputVolumeAtTheDefaultPath()
    {
        // Arrange
        CreateContainerParameters? created = null;
        var executor = CreateExecutor(RecordingCreate(parameters => created = parameters));

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(OutputVolume.DefaultPath, Assert.Single(created!.HostConfig.Mounts).Target);
    }

    [Fact]
    public async Task StartAsync_Workload_LabelsTheContainerWithItsWorkloadId()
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
        var workloadId = Guid.NewGuid();

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(workloadId.ToString(), created!.Labels[WorkloadIdLabel]);
    }

    [Fact]
    public async Task StartAsync_NewWorkload_NamesTheContainerAfterTheWorkload()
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
        var workloadId = Guid.NewGuid();

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(DockerWorkloadExecutor.ContainerName(workloadId), created!.Name);
    }

    /// <summary>A concurrent start created the container after this start's lookup; that start starts it.</summary>
    [Fact]
    public async Task StartAsync_ContainerCreatedConcurrently_ReturnsItWithoutStartingIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = CreatedState }, name: DockerWorkloadExecutor.ContainerName(workloadId));
        HideContainersFromTheFirstLookup(containers);
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ContainerId, handle.ContainerId);
        Assert.Empty(startedIds);
        Assert.Empty(events);
    }

    /// <summary>A concurrent start already started the container this start tried to create.</summary>
    [Fact]
    public async Task StartAsync_ContainerStartedConcurrently_ReportsItRunning()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState }, name: DockerWorkloadExecutor.ContainerName(workloadId));
        HideContainersFromTheFirstLookup(containers);
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ContainerId, handle.ContainerId);
        Assert.Equal(StatusCode.Running, Assert.Single(events).StatusCode);
    }

    [Fact]
    public async Task StartAsync_NameTakenByUnlabelledContainer_ReportsFailed()
    {
        // Arrange
        const string unlabelledContainerId = "container-by-hand";
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddUnlabelled(unlabelledContainerId, DockerWorkloadExecutor.ContainerName(workloadId));
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(string.Empty, handle.ContainerId);
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
    }

    /// <summary>A retried start, e.g. after its answer was lost, must not start a second container.</summary>
    [Fact]
    public async Task StartAsync_CalledTwice_CreatesOneContainerAndReturnsItTwice()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(1, containers.CreateCount);
        Assert.Equal(ContainerId, handle.ContainerId);
    }

    /// <summary>After a restart the container is only known to Docker, by its label.</summary>
    [Fact]
    public async Task StartAsync_ContainerFromBeforeARestart_ReturnsItWithoutCreatingAnother()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        var executor = CreateExecutor(containers);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ContainerId, handle.ContainerId);
        Assert.Equal(0, containers.CreateCount);
    }

    /// <summary>US 4.2: an adopted container already has the output volume it was created with.</summary>
    [Fact]
    public async Task StartAsync_ContainerFromBeforeARestart_CreatesNoOutputVolume()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        var volumes = new FakeVolumeOperations();
        var executor = CreateExecutor(containers, volumes: volumes);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Empty(volumes.Creates);
    }

    /// <summary>The container was created, but the controller stopped before starting it.</summary>
    [Fact]
    public async Task StartAsync_ContainerCreatedButNeverStarted_StartsItWithoutCreatingAnother()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = new FakeContainerOperations
        {
            OnStart = containerId =>
            {
                startedIds.Add(containerId);
                return true;
            },
        };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = CreatedState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], startedIds);
        Assert.Equal(0, containers.CreateCount);
        Assert.Equal(StatusCode.Running, Assert.Single(events).StatusCode);
    }

    /// <summary>Without the lookup the workload's state is unknown, so nothing is reported and the caller
    /// retries.</summary>
    [Fact]
    public async Task StartAsync_ContainerLookupFails_ThrowsWithoutReportingOrCreating()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnList = _ => throw new InvalidOperationException(DaemonUnreachable) };
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Empty(events);
        Assert.Equal(0, containers.CreateCount);
    }

    /// <summary>R.3: the reported status is the container's actual one.</summary>
    [Theory]
    [InlineData(RunningState, StatusCode.Running)]
    [InlineData(PausedState, StatusCode.Paused)]
    public async Task AdoptAsync_LiveContainer_ReportsItsActualState(string containerState, string expectedStatusCode)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = containerState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(expectedStatusCode, Assert.Single(events).StatusCode);
        Assert.Equal(ContainerId, handle.ContainerId);
    }

    /// <summary>After a restart of this service, an adopted container is measured again.</summary>
    [Fact]
    public async Task AdoptAsync_RunningContainerExits_ReportsItsPeakMemory()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        using var cgroup = new TemporaryCgroupHierarchy();
        cgroup.WriteMemory(ContainerId, PeakMemoryMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var containers = new FakeContainerOperations { OnWait = _ => new ContainerWaitResponse { StatusCode = 0 } };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        var executor = CreateExecutor(containers, cgroupPath: cgroup.CgroupPath);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(PeakMemoryMb, Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed).PeakMemoryMb);
    }

    /// <summary>A container that exited on its own since the host booted finished.</summary>
    [Theory]
    [InlineData(0, StatusCode.Completed)]
    [InlineData(1, StatusCode.Failed)]
    [InlineData(255, StatusCode.Failed)]
    public async Task AdoptAsync_ExitedContainer_ReportsTheOutcomeOfItsExitCode(long exitCode, string expectedStatusCode)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(exitCode, StartedAfterBootUtc));
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(expectedStatusCode, Assert.Single(events).StatusCode);
    }

    /// <summary>R.3: the runtime ends when the container did, not when it was adopted.</summary>
    [Fact]
    public async Task AdoptAsync_ExitedContainer_ReportsWhenItFinished()
    {
        // Arrange
        const string dockerFinishedAt = "2026-10-06T03:15:00.123456789Z";
        var finishedAt = new DateTimeOffset(2026, 10, 6, 3, 15, 0, TimeSpan.Zero);
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = ExitedState, FinishedAt = dockerFinishedAt });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(finishedAt, Assert.Single(events).TimestampUtc, TimeSpan.FromSeconds(1));
    }

    /// <summary>The restart rule: a kill signal or a host restart interrupted the workload, unless it ran out
    /// of memory.</summary>
    [Theory]
    [InlineData(KilledBySigkillExitCode, false, StartedAfterBootHours, true)]
    [InlineData(KilledBySigtermExitCode, false, StartedAfterBootHours, true)]
    [InlineData(0, false, StartedBeforeBootHours, true)]
    [InlineData(1, false, StartedBeforeBootHours, true)]
    [InlineData(255, false, StartedBeforeBootHours, true)]
    [InlineData(KilledBySigkillExitCode, true, StartedAfterBootHours, false)]
    [InlineData(KilledBySigkillExitCode, true, StartedBeforeBootHours, false)]
    [InlineData(0, false, StartedAfterBootHours, false)]
    [InlineData(1, false, StartedAfterBootHours, false)]
    [InlineData(255, false, StartedAfterBootHours, false)]
    public void WasInterrupted_ExitedContainer_TellsAnInterruptionFromAFinish(long exitCode, bool oomKilled, int startedHoursAfterBoot, bool expected)
    {
        // Arrange
        var state = ExitedContainer(exitCode, HostBootUtc.AddHours(startedHoursAfterBoot), oomKilled);

        // Act
        var interrupted = DockerWorkloadExecutor.WasInterrupted(state, HostBootUtc);

        // Assert
        Assert.Equal(expected, interrupted);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(KilledBySigtermExitCode, true)]
    public void WasInterrupted_BootTimeUnknown_JudgesByTheExitCodeAlone(long exitCode, bool expected)
    {
        // Arrange
        var state = ExitedContainer(exitCode, StartedBeforeBootUtc);

        // Act
        var interrupted = DockerWorkloadExecutor.WasInterrupted(state, hostBootTimeUtc: null);

        // Assert
        Assert.Equal(expected, interrupted);
    }

    /// <summary>R.1: the same container keeps its output volume, so a checkpointing workload resumes.</summary>
    [Theory]
    [InlineData(KilledBySigtermExitCode, StartedAfterBootHours)]
    [InlineData(0, StartedBeforeBootHours)]
    public async Task AdoptAsync_InterruptedContainer_StartsTheSameContainerAgain(long exitCode, int startedHoursAfterBoot)
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(exitCode, HostBootUtc.AddHours(startedHoursAfterBoot)));
        var executor = CreateExecutor(containers);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], startedIds);
        Assert.Equal(0, containers.CreateCount);
    }

    [Fact]
    public async Task AdoptAsync_InterruptedContainer_ReportsItRunningAgain()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(KilledBySigkillExitCode, StartedAfterBootUtc));
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        var running = Assert.Single(events);
        Assert.Equal(StatusCode.Running, running.StatusCode);
        Assert.Equal(RestartedStatusText, running.StatusText);
    }

    /// <summary>The handle's container id makes WorkloadStarter register the windows again, so a workload
    /// started again outside its windows is paused at once.</summary>
    [Fact]
    public async Task StartAsync_InterruptedContainer_ReturnsItsHandle()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(0, StartedBeforeBootUtc));
        var executor = CreateExecutor(containers);

        // Act
        var handle = await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ContainerId, handle.ContainerId);
    }

    [Fact]
    public async Task AdoptAsync_InterruptedContainerExitsAgain_ReportsThatExit()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnWait = _ => new ContainerWaitResponse { StatusCode = 0 } };
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(0, StartedBeforeBootUtc));
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([StatusCode.Running, StatusCode.Completed], events.Select(statusChangedEvent => statusChangedEvent.StatusCode));
    }

    [Fact]
    public async Task AdoptAsync_ContainerKilledForMemory_ReportsFailedWithoutStartingIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(KilledBySigkillExitCode, StartedBeforeBootUtc, oomKilled: true));
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
        Assert.Empty(startedIds);
    }

    /// <summary>Docker can't start a dead container (one it failed to remove).</summary>
    [Fact]
    public async Task AdoptAsync_DeadContainerKilledBySignal_ReportsFailedWithoutStartingIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        var deadState = ExitedContainer(KilledBySigkillExitCode, StartedAfterBootUtc);
        deadState.Status = DeadState;
        containers.AddExisting(ContainerId, workloadId, deadState);
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
        Assert.Empty(startedIds);
    }

    /// <summary>An exit this service already reported is final, even if a signal caused it.</summary>
    [Fact]
    public async Task AdoptAsync_KilledContainerWhoseExitWasReported_DoesNotStartItAgain()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.OnWait = _ => new ContainerWaitResponse { StatusCode = KilledBySigtermExitCode };
        var executor = CreateExecutor(containers);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        containers.Containers[ContainerId].State = ExitedContainer(KilledBySigtermExitCode, StartedAfterBootUtc);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], startedIds);
    }

    /// <summary>The watcher is still waiting to report the kill, so this service is up and saw the exit.</summary>
    [Fact]
    public async Task AdoptAsync_KilledContainerWhoseExitIsStillBeingReported_ReportsFailedWithoutStartingIt()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.OnWait = _ => new ContainerWaitResponse { StatusCode = KilledBySigkillExitCode };
        var executor = CreateExecutor(containers, killedExitReportDelaySeconds: 60);
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        containers.Containers[ContainerId].State = ExitedContainer(KilledBySigkillExitCode, StartedAfterBootUtc);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], startedIds);
        Assert.Equal(StatusCode.Failed, events[^1].StatusCode);
    }

    /// <summary>A host shutdown stops this service within the delay, so the kill is never reported and
    /// adoption starts the workload again after the restart.</summary>
    [Fact]
    public async Task StartAsync_ContainerKilledBySignal_DoesNotReportTheExitBeforeTheDelay()
    {
        // Arrange
        var containers = new FakeContainerOperations
        {
            OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
            OnWait = _ => new ContainerWaitResponse { StatusCode = KilledBySigtermExitCode },
        };
        var executor = CreateExecutor(containers, killedExitReportDelaySeconds: 60);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Running, Assert.Single(events).StatusCode);
    }

    /// <summary>R.3: after the cleanup removed its container, a Backend API that missed the final status
    /// still gets it, with the time the workload finished.</summary>
    [Fact]
    public async Task AdoptAsync_CleanedUpWorkload_ReportsItsRecordedFinalStatus()
    {
        // Arrange
        using var archive = new TemporaryWorkloadArchive();
        var record = new WorkloadRecord(Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(-2), StatusCode.Completed, "Container exited on its own");
        await archive.Archive.SaveRecordAsync(record, CancellationToken.None);
        var executor = CreateExecutor(new FakeContainerOperations(), archive: archive.Archive);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(record.WorkloadId), CancellationToken.None);

        // Assert
        var reported = Assert.Single(events);
        Assert.Equal((StatusCode.Completed, record.FinishedAtUtc), (reported.StatusCode, reported.TimestampUtc));
    }

    /// <summary>R.3: a final status reported again carries the CPU time and energy it was first sent with.</summary>
    [Fact]
    public async Task AdoptAsync_CleanedUpWorkloadWithEnergy_ReportsItAgain()
    {
        // Arrange
        using var archive = new TemporaryWorkloadArchive();
        var record = new WorkloadRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(-2), StatusCode.Completed, "Container exited on its own",
            CpuSeconds: 120.5m, EnergyWh: 0.0833m);
        await archive.Archive.SaveRecordAsync(record, CancellationToken.None);
        var executor = CreateExecutor(new FakeContainerOperations(), archive: archive.Archive);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(record.WorkloadId), CancellationToken.None);

        // Assert
        var reported = Assert.Single(events);
        Assert.Equal((record.CpuSeconds, record.EnergyWh), (reported.CpuSeconds, reported.EnergyWh));
    }

    /// <summary>R.3: a final status reported again carries the peak memory it was first sent with.</summary>
    [Fact]
    public async Task AdoptAsync_CleanedUpWorkloadWithPeakMemory_ReportsItAgain()
    {
        // Arrange
        using var archive = new TemporaryWorkloadArchive();
        var record = new WorkloadRecord(Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(-2), StatusCode.Completed, "Container exited on its own", PeakMemoryMb);
        await archive.Archive.SaveRecordAsync(record, CancellationToken.None);
        var executor = CreateExecutor(new FakeContainerOperations(), archive: archive.Archive);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(record.WorkloadId), CancellationToken.None);

        // Assert
        Assert.Equal(PeakMemoryMb, Assert.Single(events).PeakMemoryMb);
    }

    /// <summary>R.1: a finished workload is never run again, even if the Backend API still has it scheduled.</summary>
    [Fact]
    public async Task StartAsync_CleanedUpWorkload_CreatesNoContainer()
    {
        // Arrange
        using var archive = new TemporaryWorkloadArchive();
        var workloadId = Guid.NewGuid();
        await archive.Archive.SaveRecordAsync(
            new WorkloadRecord(workloadId, DateTimeOffset.UtcNow, StatusCode.Failed, "Container exited with code 1"), CancellationToken.None);
        var containers = new FakeContainerOperations();
        var executor = CreateExecutor(containers, archive: archive.Archive);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(0, containers.CreateCount);
    }

    /// <summary>The delivered final status wins over the restart rule, e.g. when removing the container
    /// failed after a kill.</summary>
    [Fact]
    public async Task AdoptAsync_InterruptedContainerWithARecord_ReportsTheRecordedStatusWithoutStartingIt()
    {
        // Arrange
        using var archive = new TemporaryWorkloadArchive();
        var workloadId = Guid.NewGuid();
        await archive.Archive.SaveRecordAsync(
            new WorkloadRecord(workloadId, StartedAfterBootUtc, StatusCode.Failed, "Container exited with code 137"), CancellationToken.None);
        var startedIds = new List<string>();
        var containers = ContainersRecordingStarts(startedIds);
        containers.AddExisting(ContainerId, workloadId, ExitedContainer(KilledBySigkillExitCode, StartedAfterBootUtc));
        var executor = CreateExecutor(containers, archive: archive.Archive);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
        Assert.Empty(startedIds);
    }

    /// <summary>R.3: the Backend API only adopts a workload it believes is still active, so it missed the
    /// final status and gets it again.</summary>
    [Fact]
    public async Task AdoptAsync_ExitedContainerAlreadyReported_ReportsItAgain()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = ExitedState, ExitCode = 0 });
        var executor = CreateExecutor(containers);
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Completed, Assert.Single(events).StatusCode);
    }

    /// <summary>R.1: a workload that already ran is never started again from scratch on top of its data.</summary>
    [Fact]
    public async Task AdoptAsync_NoContainer_ReportsFailedWithoutCreatingOne()
    {
        // Arrange
        var containers = new FakeContainerOperations();
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var handle = await executor.AdoptAsync(NewStartCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Equal(StatusCode.Failed, failed.StatusCode);
        Assert.Equal(MissingContainerStatusText, failed.StatusText);
        Assert.Equal(string.Empty, handle.ContainerId);
        Assert.Equal(0, containers.CreateCount);
    }

    [Fact]
    public async Task AdoptAsync_PausedContainer_LaterResumeUnpausesThatContainer()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        string? unpausedContainerId = null;
        var containers = new FakeContainerOperations { OnUnpause = containerId => unpausedContainerId = containerId };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = PausedState });
        var executor = CreateExecutor(containers);
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.ResumeAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(ContainerId, unpausedContainerId);
    }

    /// <summary>R.2: e.g. a container Docker is restarting or removing.</summary>
    [Fact]
    public async Task AdoptAsync_ContainerInAnUnexpectedState_ReportsFailed()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations();
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RestartingState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.AdoptAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
    }

    [Fact]
    public async Task StartAsync_ContainerCreatedButDockerRefusesToStartIt_ReportsFailed()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations { OnStart = _ => false };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = CreatedState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
    }

    /// <summary>A stop that arrives after a restart, before the workload was adopted, still stops it.</summary>
    [Fact]
    public async Task StopAsync_ContainerFromBeforeARestart_StopsItFoundByItsLabel()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var stoppedIds = new List<string>();
        var containers = new FakeContainerOperations { OnStop = (containerId, _) => stoppedIds.Add(containerId) };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        var executor = CreateExecutor(containers);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal([ContainerId], stoppedIds);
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
    public async Task PauseAsync_ContainerAlreadyExited_ReportsNoFailedStatus()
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
        await Record.ExceptionAsync(() => executor.PauseAsync(workloadId, CancellationToken.None));

        // Assert
        Assert.Equal(
            StatusCode.Completed,
            Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode is StatusCode.Completed or StatusCode.Failed).StatusCode);
    }

    /// <summary>R.1: the container is left as it was and the caller retries; the workload isn't failed.</summary>
    [Fact]
    public async Task PauseAsync_DockerFails_ThrowsWithoutReportingAStatus()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnPause = _ => throw new DockerApiException(HttpStatusCode.InternalServerError, "cgroup freeze failed"),
        };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = RunningState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.PauseAsync(workloadId, CancellationToken.None));

        // Assert
        Assert.IsType<DockerApiException>(exception);
        Assert.Empty(events);
    }

    [Fact]
    public async Task ResumeAsync_DockerFails_ThrowsWithoutReportingAStatus()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnUnpause = _ => throw new DockerApiException(HttpStatusCode.InternalServerError, "cgroup thaw failed"),
        };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = PausedState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.ResumeAsync(workloadId, CancellationToken.None));

        // Assert
        Assert.IsType<DockerApiException>(exception);
        Assert.Empty(events);
    }

    /// <summary>E.g. an earlier pause timed out but took effect, and Docker now answers 409.</summary>
    [Fact]
    public async Task PauseAsync_DockerFailsButTheContainerIsPaused_ReportsPaused()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnPause = _ => throw new DockerApiException(HttpStatusCode.Conflict, "container is already paused"),
        };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = PausedState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(StatusCode.Paused, Assert.Single(events).StatusCode);
    }

    [Fact]
    public async Task ResumeAsync_ContainerRemoved_ReportsFailed()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        var containers = new FakeContainerOperations
        {
            OnUnpause = _ => throw new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"),
        };
        containers.AddExisting(ContainerId, workloadId, new ContainerState { Status = PausedState });
        var executor = CreateExecutor(containers);
        var events = RecordEvents(executor);

        // Act
        await executor.ResumeAsync(workloadId, CancellationToken.None);

        // Assert
        var failed = Assert.Single(events);
        Assert.Equal(StatusCode.Failed, failed.StatusCode);
        Assert.Equal(MissingContainerStatusText, failed.StatusText);
    }

    /// <summary>Without Docker the container's state is unknown, so the caller retries.</summary>
    [Fact]
    public async Task PauseAsync_ContainerLookupFails_Throws()
    {
        // Arrange
        var containers = new FakeContainerOperations { OnList = _ => throw new InvalidOperationException(DaemonUnreachable) };
        var executor = CreateExecutor(containers);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.PauseAsync(Guid.NewGuid(), CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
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

    /// <summary>R.1: the output volume is created once at start, never by pause or resume.</summary>
    [Fact]
    public async Task ResumeAsync_AfterSeveralPauses_NeverCreatesTheOutputVolumeAgain()
    {
        // Arrange
        var volumes = new FakeVolumeOperations();
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers, volumes: volumes);
        var workloadId = Guid.NewGuid();
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);
        await executor.PauseAsync(workloadId, CancellationToken.None);
        await executor.ResumeAsync(workloadId, CancellationToken.None);
        await executor.PauseAsync(workloadId, CancellationToken.None);

        // Act
        await executor.ResumeAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Single(volumes.Creates);
    }

    [Fact]
    public async Task StopAsync_UntrackedWorkload_ReportsFailedWithoutThrowing()
    {
        // Arrange
        var executor = CreateExecutor(new FakeContainerOperations());
        var events = RecordEvents(executor);

        // Act
        var exception = await Record.ExceptionAsync(() => executor.StopAsync(Guid.NewGuid(), CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.Equal(StatusCode.Failed, Assert.Single(events).StatusCode);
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

    [Fact]
    public async Task StopAsync_SampledContainer_ReportsItsPeakMemoryWithCompleted()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        using var cgroup = new TemporaryCgroupHierarchy();
        cgroup.WriteMemory(ContainerId, PeakMemoryMb * BytesPerMegabyte, inactiveFileBytes: 0);
        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers, cgroupPath: cgroup.CgroupPath);
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert
        Assert.Equal(PeakMemoryMb, Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed).PeakMemoryMb);
    }

    /// <summary>The Backend API learns the CPU time and energy measured while the workload ran.</summary>
    [Fact]
    public async Task StopAsync_MeasuredContainer_ReportsItsCpuTimeAndEnergyWithCompleted()
    {
        // Arrange
        var workloadId = Guid.NewGuid();
        using var cgroup = new TemporaryCgroupHierarchy();
        cgroup.WriteCpuUsage(ContainerId, 0);
        cgroup.WriteHostCpuUsage(0);
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var energy = CreateEnergyTracker(timeProvider, cgroup.CgroupPath);
        using (var stopSampling = new CancellationTokenSource())
        {
            var sampling = energy.SampleUntilCancelledAsync(workloadId, ContainerId, stopSampling.Token);
            cgroup.WriteCpuUsage(ContainerId, 30 * MicrosecondsPerSecond);
            cgroup.WriteHostCpuUsage(60 * MicrosecondsPerSecond);
            timeProvider.Advance(TimeSpan.FromSeconds(EnergySampleIntervalSeconds));
            await stopSampling.CancelAsync();
            await sampling;
        }

        var containers = new FakeContainerOperations { OnCreate = _ => new CreateContainerResponse { ID = ContainerId } };
        var executor = CreateExecutor(containers, energy: energy);
        var events = RecordEvents(executor);
        await executor.StartAsync(NewStartCommand(workloadId), CancellationToken.None);

        // Act
        await executor.StopAsync(workloadId, CancellationToken.None);

        // Assert: no RAPL zone, so the energy is unknown.
        var completed = Assert.Single(events, statusChangedEvent => statusChangedEvent.StatusCode == StatusCode.Completed);
        Assert.Equal((30.0m, (decimal?)null), (completed.CpuSeconds, completed.EnergyWh));
    }

    private static DockerWorkloadExecutor CreateExecutor(
        FakeContainerOperations containers, int stopGraceSeconds = 10, FakeImageOperations? images = null,
        string? registryUrl = null, string? registryUsername = null, string? registryPassword = null,
        FakeVolumeOperations? volumes = null, ushort? blkioWeight = null, ILogger<DockerWorkloadExecutor>? logger = null,
        int killedExitReportDelaySeconds = 0, WorkloadArchive? archive = null, string? cgroupPath = null,
        EnergyTracker? energy = null, long? pidsLimit = null, string? user = null) =>
        new(containers,
            images ?? new FakeImageOperations(),
            volumes ?? new FakeVolumeOperations(),
            archive ?? EmptyArchive(),
            Options.Create(new DockerWorkloadExecutorOptions
            {
                StopGraceSeconds = stopGraceSeconds,
                KilledExitReportDelaySeconds = killedExitReportDelaySeconds,
                BlkioWeight = blkioWeight ?? new DockerWorkloadExecutorOptions().BlkioWeight,
                PidsLimit = pidsLimit ?? new DockerWorkloadExecutorOptions().PidsLimit,
                User = user ?? new DockerWorkloadExecutorOptions().User,
                RegistryUrl = registryUrl,
                RegistryUsername = registryUsername,
                RegistryPassword = registryPassword,
            }),
            new HostBootTime(() => [$"btime {HostBootUtc.ToUnixTimeSeconds()}"]),
            new PeakMemoryTracker(
                containers,
                TimeProvider.System,
                Options.Create(new PeakMemoryTrackerOptions { CgroupPath = cgroupPath ?? Path.Combine(Path.GetTempPath(), $"no-cgroup-{Guid.NewGuid()}") }),
                NullLogger<PeakMemoryTracker>.Instance),
            energy ?? CreateEnergyTracker(TimeProvider.System, cgroupPath ?? Path.Combine(Path.GetTempPath(), $"no-cgroup-{Guid.NewGuid()}")),
            logger ?? NullLogger<DockerWorkloadExecutor>.Instance);

    private static EnergyTracker CreateEnergyTracker(TimeProvider timeProvider, string cgroupPath) =>
        new(timeProvider,
            Options.Create(new EnergyTrackerOptions
            {
                CgroupPath = cgroupPath,
                RaplPath = Path.Combine(Path.GetTempPath(), $"no-rapl-{Guid.NewGuid()}"),
                SampleIntervalSeconds = EnergySampleIntervalSeconds,
            }),
            NullLogger<EnergyTracker>.Instance);

    /// <summary>An archive in a directory that is never created, so it holds nothing.</summary>
    private static WorkloadArchive EmptyArchive() =>
        new(Options.Create(new WorkloadRetentionOptions { DataPath = Path.Combine(Path.GetTempPath(), $"empty-archive-{Guid.NewGuid()}") }));

    private static ContainerState ExitedContainer(long exitCode, DateTimeOffset startedAtUtc, bool oomKilled = false) => new()
    {
        Status = ExitedState,
        ExitCode = exitCode,
        StartedAt = startedAtUtc.ToString("o"),
        OOMKilled = oomKilled,
    };

    private static FakeContainerOperations ContainersRecordingStarts(List<string> startedIds) => new()
    {
        OnCreate = _ => new CreateContainerResponse { ID = ContainerId },
        OnStart = containerId =>
        {
            startedIds.Add(containerId);
            return true;
        },
    };

    private static DockerWorkloadExecutor CreateExecutorWithRegistry(FakeImageOperations images, string registryUrl = RegistryUrl) =>
        CreateExecutor(new FakeContainerOperations(), images: images,
            registryUrl: registryUrl, registryUsername: RegistryUsername, registryPassword: RegistryPassword);

    /// <summary>Docker's response when the image isn't on the host.</summary>
    private static FakeContainerOperations ContainersWithoutTheImage() => new()
    {
        OnCreate = _ => throw new DockerImageNotFoundException(HttpStatusCode.NotFound, NoSuchImage),
    };

    /// <summary>Makes the first lookup find nothing, as if the container was created right after it.</summary>
    private static void HideContainersFromTheFirstLookup(FakeContainerOperations containers) =>
        containers.OnList = _ =>
        {
            containers.OnList = null;
            return [];
        };

    private static List<StatusChangedEvent> RecordEvents(DockerWorkloadExecutor executor)
    {
        var events = new List<StatusChangedEvent>();
        executor.StatusChanged += (_, statusChangedEvent) => events.Add(statusChangedEvent);
        return events;
    }

    private static StartCommand NewStartCommand(
        Guid workloadId, string dockerImage = "example/workload:latest", string? outputPath = null) => new(
        workloadId,
        DockerImage: dockerImage,
        VCpu: 1,
        RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))],
        OutputPath: outputPath);

    private static FakeContainerOperations RecordingCreate(Action<CreateContainerParameters> onCreate) => new()
    {
        OnCreate = parameters =>
        {
            onCreate(parameters);
            return new CreateContainerResponse { ID = ContainerId };
        },
    };
}
