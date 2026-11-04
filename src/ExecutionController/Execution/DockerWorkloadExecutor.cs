using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Contracts;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusCode = Contracts.StatusCode;

namespace ExecutionController.Execution;

/// <summary>
/// The only class that calls Docker.DotNet. A failure for one workload is turned into a Failed
/// StatusChangedEvent and never thrown (R.2), except a failed container lookup at start, which leaves the
/// workload's state unknown, and a failed pause or resume, which leaves the container as it was; both are
/// thrown so the caller retries. Uses IContainerOperations, the container lifecycle subset of IDockerClient,
/// IImageOperations to pull workload images and IVolumeOperations for output volumes. A final status
/// carries the container's peak memory, if <see cref="PeakMemoryTracker"/> could sample it, and its CPU time and
/// energy, if <see cref="EnergyTracker"/> could measure them.
///
/// Containers carry the <see cref="WorkloadContainerLookup.WorkloadIdLabel"/> label, so a workload's
/// container is found in Docker rather than only in memory: a repeated start adopts it, with the output
/// volume it was created with, instead of creating another one, and starts it again if it was interrupted
/// (<see cref="WasInterrupted"/>) rather than finished. Each container is also named after its workload
/// (<see cref="ContainerName"/>), so Docker rejects a second one when two starts race, and the later start
/// adopts the container the earlier one created. A workload with a <see cref="WorkloadRecord"/>, whose
/// final status was delivered, is never started: a start reports the recorded final status instead.
/// </summary>
public sealed class DockerWorkloadExecutor : IWorkloadExecutor
{
    internal const string ContainerNamePrefix = "cawss-workload-";
    internal const string MissingContainerStatusText =
        "Its container no longer exists, so it can't be resumed; start it again as a new workload";
    internal const string RestartedStatusText = "Container was interrupted before it finished; started again";

    private const string RunningDockerState = "running";
    private const string PausedDockerState = "paused";
    private const string CreatedDockerState = "created";
    private const string NoNetwork = "none";
    private const string TmpPath = "/tmp";

    // 128 + signal number: what Docker reports for a process killed by SIGKILL or SIGTERM.
    private const long KilledBySigkillExitCode = 137;
    private const long KilledBySigtermExitCode = 143;

    private readonly IContainerOperations _containers;
    private readonly IImageOperations _images;
    private readonly IVolumeOperations _volumes;
    private readonly WorkloadArchive _archive;
    private readonly DockerWorkloadExecutorOptions _options;
    private readonly ILogger<DockerWorkloadExecutor> _logger;
    private readonly HostBootTime _hostBootTime;
    private readonly PeakMemoryTracker _peakMemory;
    private readonly EnergyTracker _energy;
    private readonly ConcurrentDictionary<Guid, string> _containerIdsByWorkload = new();

    private const UnixFileMode AnyUserReadWriteExecute =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    // Null unless the system registry's URL and credentials are all configured.
    private readonly AuthConfig? _registryAuth;

    // Ensures a terminal status is reported exactly once, whether from StopAsync or the exit watcher.
    private readonly ConcurrentDictionary<Guid, byte> _terminalStatusReported = new();

    // Containers with a running exit watcher, so adopting one again doesn't add a second watcher.
    private readonly ConcurrentDictionary<string, byte> _watchedContainers = new();

    public event EventHandler<StatusChangedEvent>? StatusChanged;

    public DockerWorkloadExecutor(
        IContainerOperations containers,
        IImageOperations images,
        IVolumeOperations volumes,
        WorkloadArchive archive,
        IOptions<DockerWorkloadExecutorOptions> options,
        HostBootTime hostBootTime,
        PeakMemoryTracker peakMemory,
        EnergyTracker energy,
        ILogger<DockerWorkloadExecutor> logger)
    {
        _containers = containers;
        _images = images;
        _volumes = volumes;
        _archive = archive;
        _options = options.Value;
        _logger = logger;
        _hostBootTime = hostBootTime;
        _peakMemory = peakMemory;
        _energy = energy;
        _registryAuth = BuildRegistryAuth(_options);
    }

    public Task<ExecutionHandle> StartAsync(StartCommand command, CancellationToken cancellationToken) =>
        StartOrAdoptAsync(command, createIfMissing: true, cancellationToken);

    public Task<ExecutionHandle> AdoptAsync(StartCommand command, CancellationToken cancellationToken) =>
        StartOrAdoptAsync(command, createIfMissing: false, cancellationToken);

    private async Task<ExecutionHandle> StartOrAdoptAsync(StartCommand command, bool createIfMissing, CancellationToken cancellationToken)
    {
        if (await _archive.FindRecordAsync(command.WorkloadId, cancellationToken) is { } record)
        {
            // Its final status was delivered: never started again (R.1), not even an interrupted
            // container, but reported again in case the Backend API lost it (R.3).
            RaiseTerminal(new StatusChangedEvent(
                command.WorkloadId, record.StatusCode, record.StatusText, record.FinishedAtUtc,
                PeakMemoryMb: record.PeakMemoryMb, CpuSeconds: record.CpuSeconds, EnergyWh: record.EnergyWh));
            return new ExecutionHandle(command.WorkloadId, string.Empty);
        }

        var existing = await FindContainerAsync(command.WorkloadId, cancellationToken);
        if (existing is not null)
        {
            return await AdoptContainerAsync(command.WorkloadId, existing, cancellationToken);
        }

        if (!createIfMissing)
        {
            _logger.LogWarning("No container to adopt for workload {WorkloadId}", command.WorkloadId);
            RaiseTerminalOnce(command.WorkloadId, StatusCode.Failed, MissingContainerStatusText);
            return new ExecutionHandle(command.WorkloadId, string.Empty);
        }

        return await CreateAndStartAsync(command, cancellationToken);
    }

    internal static string ContainerName(Guid workloadId) => $"{ContainerNamePrefix}{workloadId}";

    private async Task<ExecutionHandle> CreateAndStartAsync(StartCommand command, CancellationToken cancellationToken)
    {
        try
        {
            var pullError = await TryPullImageAsync(command.DockerImage, cancellationToken);
            var outputVolume = await CreateOutputVolumeAsync(command.WorkloadId, cancellationToken);
            var outputPath = command.OutputPath ?? OutputVolume.DefaultPath;

            CreateContainerResponse response;
            try
            {
                response = await _containers.CreateContainerAsync(new CreateContainerParameters
                {
                    Name = ContainerName(command.WorkloadId),
                    Image = command.DockerImage,
                    User = _options.User,
                    Labels = new Dictionary<string, string> { [WorkloadContainerLookup.WorkloadIdLabel] = command.WorkloadId.ToString() },
                    HostConfig = new HostConfig
                    {
                        // A CPU-time quota (docker run --cpus), not dedicated cores.
                        NanoCPUs = command.VCpu * 1_000_000_000L,
                        Memory = command.RamMb * 1024L * 1024L,
                        RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
                        BlkioWeight = _options.BlkioWeight,
                        // The workload runs untrusted code: no network, no capabilities, no privilege gain
                        // and nothing writable but its output volume and /tmp.
                        NetworkMode = NoNetwork,
                        CapDrop = ["ALL"],
                        SecurityOpt = ["no-new-privileges"],
                        PidsLimit = _options.PidsLimit,
                        ReadonlyRootfs = true,
                        // Counts towards the container's memory limit.
                        Tmpfs = outputPath == TmpPath ? null : new Dictionary<string, string> { [TmpPath] = "rw,nosuid,nodev" },
                        Mounts =
                        [
                            new Mount { Type = "volume", Source = outputVolume, Target = outputPath },
                        ],
                    },
                }, cancellationToken);
            }
            catch (DockerImageNotFoundException) when (pullError is not null)
            {
                // "No such image" alone hides why: report the pull's own error instead.
                throw new InvalidOperationException($"Image {command.DockerImage} could not be pulled: {pullError}");
            }
            catch (DockerApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                return await AdoptConcurrentlyCreatedAsync(command.WorkloadId, cancellationToken);
            }

            foreach (var warning in response.Warnings ?? [])
            {
                // E.g. that the kernel discards BlkioWeight; the container still runs.
                _logger.LogWarning("Docker warning for workload {WorkloadId}: {Warning}", command.WorkloadId, warning);
            }

            _containerIdsByWorkload[command.WorkloadId] = response.ID;

            var started = await _containers.StartContainerAsync(response.ID, new ContainerStartParameters(), cancellationToken);
            if (!started)
            {
                throw new InvalidOperationException($"Docker refused to start container {response.ID}");
            }

            Raise(command.WorkloadId, StatusCode.Running, "Container started");
            WatchForExit(command.WorkloadId, response.ID);
            return new ExecutionHandle(command.WorkloadId, response.ID);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "StartAsync failed for workload {WorkloadId}", command.WorkloadId);
            Raise(command.WorkloadId, StatusCode.Failed, $"Start failed: {exception.Message}");
            return new ExecutionHandle(command.WorkloadId, string.Empty);
        }
    }

    /// <summary>
    /// Adopts the container a concurrent start created between this start's lookup and its create. One that
    /// is still only created is left to that start, which starts it and reports it as running.
    /// </summary>
    private async Task<ExecutionHandle> AdoptConcurrentlyCreatedAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        var container = await FindContainerAsync(workloadId, cancellationToken)
            ?? throw new InvalidOperationException($"Container name {ContainerName(workloadId)} is taken by a container without the workload's label");

        _logger.LogInformation("Workload {WorkloadId}'s container was created by a concurrent start; adopting it", workloadId);
        if (container.State?.Status != CreatedDockerState)
        {
            return await AdoptContainerAsync(workloadId, container, cancellationToken);
        }

        _containerIdsByWorkload[workloadId] = container.ID;
        return new ExecutionHandle(workloadId, container.ID);
    }

    private async Task<ContainerInspectResponse?> FindContainerAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        var containerId = await _containers.FindNewestWorkloadContainerIdAsync(workloadId, cancellationToken);
        return containerId is null ? null : await _containers.InspectContainerAsync(containerId, cancellationToken);
    }

    /// <summary>
    /// Tracks an existing container and reports its actual state: running and paused containers are
    /// watched for exit again, an exited one is started again if it was interrupted and otherwise reported
    /// as Completed or Failed by its exit code, and one that was created but never started is started.
    /// </summary>
    private async Task<ExecutionHandle> AdoptContainerAsync(Guid workloadId, ContainerInspectResponse container, CancellationToken cancellationToken)
    {
        _containerIdsByWorkload[workloadId] = container.ID;
        var state = container.State;
        _logger.LogInformation("Adopting container {ContainerId} ({State}) for workload {WorkloadId}", container.ID, state?.Status, workloadId);

        switch (state?.Status)
        {
            case "running":
                Raise(workloadId, StatusCode.Running, "Existing container adopted; running");
                WatchForExit(workloadId, container.ID);
                break;
            case "paused":
                Raise(workloadId, StatusCode.Paused, "Existing container adopted; paused");
                WatchForExit(workloadId, container.ID);
                break;
            case "exited" when IsUnreportedInterruption(workloadId, container):
                _logger.LogWarning(
                    "Container {ContainerId} of workload {WorkloadId} was interrupted (exit code {ExitCode}, started {StartedAt}); starting it again",
                    container.ID, workloadId, state.ExitCode, state.StartedAt);
                await StartExistingContainerAsync(workloadId, container.ID, RestartedStatusText, cancellationToken);
                break;
            case "exited" or "dead":
                // Reported even if it already was, since the Backend API asks because it missed it.
                RaiseTerminal(WithMeasurements(NewEvent(
                    workloadId,
                    state.ExitCode == 0 ? StatusCode.Completed : StatusCode.Failed,
                    state.ExitCode == 0 ? "Container exited on its own" : $"Container exited with code {state.ExitCode}",
                    DockerTimestamp.Parse(state.FinishedAt))));
                break;
            case "created":
                await StartExistingContainerAsync(workloadId, container.ID, "Container started", cancellationToken);
                break;
            default:
                RaiseTerminalOnce(workloadId, StatusCode.Failed, $"Container is in unexpected state '{state?.Status}'");
                break;
        }

        return new ExecutionHandle(workloadId, container.ID);
    }

    /// <summary>Whether an exited container was interrupted and this service, since it started, neither
    /// reported a final status for the workload nor is still handling the exit in its watcher.</summary>
    private bool IsUnreportedInterruption(Guid workloadId, ContainerInspectResponse container) =>
        !_terminalStatusReported.ContainsKey(workloadId)
        && !_watchedContainers.ContainsKey(container.ID)
        && WasInterrupted(container.State, _hostBootTime.ReadUtc());

    /// <summary>
    /// Whether an exited container was ended by something other than its own program finishing: killed by
    /// SIGKILL or SIGTERM (exit code 137 or 143) without running out of memory, e.g. by a host or daemon
    /// shutdown or <c>docker kill</c>; or last started before the host's current boot, so a shutdown or
    /// crash came between its start and now. An out-of-memory kill is the workload's own failure.
    /// </summary>
    internal static bool WasInterrupted(ContainerState state, DateTimeOffset? hostBootTimeUtc) =>
        !state.OOMKilled
        && (state.ExitCode is KilledBySigkillExitCode or KilledBySigtermExitCode
            || DockerTimestamp.Parse(state.StartedAt) < hostBootTimeUtc);

    /// <summary>Starts an existing container: one created but never started, or an interrupted one, which
    /// keeps its output and checkpoints.</summary>
    private async Task StartExistingContainerAsync(Guid workloadId, string containerId, string statusText, CancellationToken cancellationToken)
    {
        try
        {
            if (!await _containers.StartContainerAsync(containerId, new ContainerStartParameters(), cancellationToken))
            {
                throw new InvalidOperationException($"Docker refused to start container {containerId}");
            }

            Raise(workloadId, StatusCode.Running, statusText);
            WatchForExit(workloadId, containerId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Starting the existing container failed for workload {WorkloadId}", workloadId);
            RaiseTerminalOnce(workloadId, StatusCode.Failed, $"Start failed: {exception.Message}");
        }
    }

    /// <summary>Creates the workload's output volume, labelled with its id, and lets the workload's non-root
    /// user write to it. Docker returns the existing volume when it is already there.</summary>
    private async Task<string> CreateOutputVolumeAsync(Guid workloadId, CancellationToken cancellationToken)
    {
        var volume = await _volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = WorkloadOutputVolume.NameFor(workloadId),
            Labels = new Dictionary<string, string> { [WorkloadContainerLookup.WorkloadIdLabel] = workloadId.ToString() },
        }, cancellationToken);
        MakeWritableByAnyUser(volume);
        return volume.Name;
    }

    /// <summary>Docker creates a volume's directory owned by root. Only the workload's own container mounts it.</summary>
    private static void MakeWritableByAnyUser(VolumeResponse volume)
    {
        if (!Directory.Exists(volume.Mountpoint))
        {
            throw new InvalidOperationException(
                $"Output volume {volume.Name} is not writable at {volume.Mountpoint}; mount the host's Docker volume directory read-write into the Execution Controller.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(volume.Mountpoint, AnyUserReadWriteExecute);
        }
    }

    /// <summary>Pulls the image users pushed from their own machine. Returns the error instead of throwing,
    /// since a local copy can still be used.</summary>
    private async Task<string?> TryPullImageAsync(string image, CancellationToken cancellationToken)
    {
        string? error;
        try
        {
            var progress = new PullErrorRecorder();
            await _images.CreateImageAsync(
                // Without a tag, Docker pulls every tag of the repository.
                new ImagesCreateParameters { FromImage = image, Tag = HasTagOrDigest(image) ? null : "latest" },
                RegistryAuthFor(image),
                progress,
                cancellationToken);
            error = progress.Error;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            error = exception.Message;
        }

        if (error is not null)
        {
            _logger.LogWarning("Could not pull image {Image}, using a local copy if there is one: {Error}", image, error);
        }

        return error;
    }

    private static bool HasTagOrDigest(string image) =>
        image.Contains('@') || image[(image.LastIndexOf('/') + 1)..].Contains(':');

    /// <summary>Credentials only for the system's own registry, so they're never sent to another one.</summary>
    private AuthConfig? RegistryAuthFor(string image) =>
        _registryAuth is not null && image.StartsWith(_registryAuth.ServerAddress + "/", StringComparison.OrdinalIgnoreCase)
            ? _registryAuth
            : null;

    private static AuthConfig? BuildRegistryAuth(DockerWorkloadExecutorOptions options) =>
        string.IsNullOrWhiteSpace(options.RegistryUrl)
        || string.IsNullOrEmpty(options.RegistryUsername)
        || string.IsNullOrEmpty(options.RegistryPassword)
            ? null
            : new AuthConfig
            {
                // Image references name the registry by host[:port], without a scheme.
                ServerAddress = Regex.Replace(options.RegistryUrl.Trim(), "^[a-zA-Z][a-zA-Z0-9+.-]*://", string.Empty).TrimEnd('/'),
                Username = options.RegistryUsername,
                Password = options.RegistryPassword,
            };

    /// <summary>Keeps the first error the daemon streams during a pull. Reports synchronously, unlike
    /// Progress&lt;T&gt;, so the error is set when CreateImageAsync returns.</summary>
    private sealed class PullErrorRecorder : IProgress<JSONMessage>
    {
        public string? Error { get; private set; }

        public void Report(JSONMessage value) =>
            Error ??= value.Error?.Message ?? (string.IsNullOrEmpty(value.ErrorMessage) ? null : value.ErrorMessage);
    }

    public Task PauseAsync(Guid workloadId, CancellationToken cancellationToken) =>
        TransitionAsync(workloadId, PausedDockerState, StatusCode.Paused, "Container paused",
            containerId => _containers.PauseContainerAsync(containerId, cancellationToken));

    public Task ResumeAsync(Guid workloadId, CancellationToken cancellationToken) =>
        TransitionAsync(workloadId, RunningDockerState, StatusCode.Running, "Container resumed",
            containerId => _containers.UnpauseContainerAsync(containerId, cancellationToken));

    /// <summary>
    /// Pauses or resumes the workload's container and reports its new status. A Docker failure is thrown
    /// and never reported as Failed, since the workload itself is unharmed (R.1), unless the container
    /// already is in the requested state, e.g. after a call that timed out but took effect. Only a workload
    /// whose container no longer exists is reported Failed.
    /// </summary>
    private async Task TransitionAsync(Guid workloadId, string dockerState, string statusCode, string statusText, Func<string, Task> transition)
    {
        var containerId = await FindTrackedContainerIdAsync(workloadId);
        if (containerId is null)
        {
            RaiseTerminalOnce(workloadId, StatusCode.Failed, MissingContainerStatusText);
            return;
        }

        try
        {
            await transition(containerId);
        }
        catch (DockerContainerNotFoundException)
        {
            RaiseTerminalOnce(workloadId, StatusCode.Failed, MissingContainerStatusText);
            return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if ((await _containers.InspectContainerAsync(containerId, CancellationToken.None)).State?.Status != dockerState)
            {
                throw;
            }
        }

        Raise(workloadId, statusCode, statusText);
    }

    /// <summary>The workload's container id; an untracked one, e.g. after a restart, is looked up by its label.</summary>
    /// <returns>Null if the workload has no container.</returns>
    private async Task<string?> FindTrackedContainerIdAsync(Guid workloadId)
    {
        if (!_containerIdsByWorkload.TryGetValue(workloadId, out var containerId))
        {
            containerId = await _containers.FindNewestWorkloadContainerIdAsync(workloadId, CancellationToken.None);
            if (containerId is not null)
            {
                _containerIdsByWorkload[workloadId] = containerId;
            }
        }

        return containerId;
    }

    public Task StopAsync(Guid workloadId, CancellationToken cancellationToken) =>
        RunIsolated(workloadId, async containerId =>
        {
            // Sends SIGTERM, then SIGKILL after the grace period.
            await _containers.StopContainerAsync(containerId, new ContainerStopParameters
            {
                WaitBeforeKillSeconds = (uint)_options.StopGraceSeconds,
            }, cancellationToken);
            RaiseTerminalOnce(workloadId, StatusCode.Completed, "Container stopped");
        });

    private void WatchForExit(Guid workloadId, string containerId)
    {
        if (_watchedContainers.TryAdd(containerId, 0))
        {
            _ = WatchForExitAsync(workloadId, containerId);
        }
    }

    /// <summary>
    /// Reports Completed/Failed when the container exits on its own, and samples its memory and energy until then. Runs
    /// for the container's lifetime, independent of StartAsync's cancellation token, and never throws (R.2).
    /// A container killed by SIGKILL/SIGTERM is reported only after KilledExitReportDelaySeconds: a host or
    /// daemon shutdown stops this service too, so its exit is then never reported, and adoption starts the
    /// workload again.
    /// </summary>
    private async Task WatchForExitAsync(Guid workloadId, string containerId)
    {
        try
        {
            var result = await WaitSamplingAsync(workloadId, containerId);
            if (result.StatusCode is KilledBySigkillExitCode or KilledBySigtermExitCode)
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.KilledExitReportDelaySeconds));
            }

            if (result.StatusCode == 0)
            {
                RaiseTerminalOnce(workloadId, StatusCode.Completed, "Container exited on its own");
            }
            else
            {
                RaiseTerminalOnce(workloadId, StatusCode.Failed, $"Container exited with code {result.StatusCode}");
            }
        }
        catch (Exception exception)
        {
            // A failed wait call says nothing about the workload's outcome, so it is only logged.
            _logger.LogWarning(exception, "Could not watch container {ContainerId} for workload {WorkloadId} to exit", containerId, workloadId);
        }
        finally
        {
            // Lets an adoption watch the container again once it is started again.
            _watchedContainers.TryRemove(containerId, out _);
        }
    }

    private async Task<ContainerWaitResponse> WaitSamplingAsync(Guid workloadId, string containerId)
    {
        using var stopSampling = new CancellationTokenSource();
        // Never throw, so they aren't awaited: the exit is reported without waiting for a sample in flight.
        _ = _peakMemory.SampleUntilCancelledAsync(workloadId, containerId, stopSampling.Token);
        _ = _energy.SampleUntilCancelledAsync(workloadId, containerId, stopSampling.Token);
        try
        {
            return await _containers.WaitContainerAsync(containerId, CancellationToken.None);
        }
        finally
        {
            stopSampling.Cancel();
        }
    }

    private void RaiseTerminalOnce(Guid workloadId, string statusCode, string statusText, DateTimeOffset? timestampUtc = null)
    {
        if (_terminalStatusReported.TryAdd(workloadId, 0))
        {
            Raise(WithMeasurements(NewEvent(workloadId, statusCode, statusText, timestampUtc)));
        }
    }

    /// <summary>Reports a terminal status whether or not one was already reported.</summary>
    private void RaiseTerminal(StatusChangedEvent finalEvent)
    {
        _terminalStatusReported[finalEvent.WorkloadId] = 0;
        Raise(finalEvent);
    }

    /// <summary>Adds the workload's peak memory, CPU time and energy to its final event, and forgets them.</summary>
    private StatusChangedEvent WithMeasurements(StatusChangedEvent finalEvent)
    {
        var energy = _energy.TakeUsage(finalEvent.WorkloadId);
        return finalEvent with
        {
            PeakMemoryMb = _peakMemory.TakePeakMegabytes(finalEvent.WorkloadId),
            CpuSeconds = energy?.CpuSeconds,
            EnergyWh = energy?.EnergyWh,
        };
    }

    /// <summary>
    /// Runs a Docker operation on the workload's container and turns any failure, including an unknown
    /// workload, into a Failed event (R.2). Uses RaiseTerminalOnce, so a failure after a terminal status
    /// was already reported (e.g. stopping a container that just exited) is only logged.
    /// </summary>
    private async Task RunIsolated(Guid workloadId, Func<string, Task> operation)
    {
        try
        {
            var containerId = await FindTrackedContainerIdAsync(workloadId)
                ?? throw new InvalidOperationException($"No container for workload {workloadId}");
            await operation(containerId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Operation failed for workload {WorkloadId}", workloadId);
            RaiseTerminalOnce(workloadId, StatusCode.Failed, exception.Message);
        }
    }

    private void Raise(Guid workloadId, string statusCode, string statusText) =>
        Raise(NewEvent(workloadId, statusCode, statusText, timestampUtc: null));

    private void Raise(StatusChangedEvent statusChangedEvent) => StatusChanged?.Invoke(this, statusChangedEvent);

    private static StatusChangedEvent NewEvent(Guid workloadId, string statusCode, string statusText, DateTimeOffset? timestampUtc) =>
        new(workloadId, statusCode, statusText, timestampUtc ?? DateTimeOffset.UtcNow);
}
