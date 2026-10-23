using System.Net;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Text;
using Contracts;
using ExecutionController.Api;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Api;

/// <summary>Tests the endpoints against a real loopback Kestrel server with FakeWorkloadExecutor.</summary>
public sealed class ExecutionEndpointsTests : IAsyncDisposable
{
    private const string SecretHeaderName = "X-Execution-Controller-Secret";
    private const string Secret = "test-shared-secret";
    private const string StartPath = "/api/execution/start";
    private const string AdoptOnlyStartPath = StartPath + "?adoptOnly=true";
    private const long OneGigabyte = 1024L * 1024 * 1024;

    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private readonly FakeWorkloadExecutor _executor = new();
    private Func<long> _readFreeDiskBytes = () => long.MaxValue;

    public ExecutionEndpointsTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IWorkloadExecutor>(_executor);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IWorkloadProgressReader>(new FakeWorkloadProgressReader());
        builder.Services.AddSingleton<ILogRepository>(new FakeLogRepository());
        builder.Services.AddSingleton<ExecutionWindowScheduler>();
        builder.Services.AddSingleton(new DiskSpaceGuard(
            Options.Create(new DiskSpaceGuardOptions { ReadRetryDelayMilliseconds = 0 }), NullLogger<DiskSpaceGuard>.Instance, _ => _readFreeDiskBytes()));

        _app = builder.Build();
        _app.MapExecutionEndpoints(Secret);
        _app.Start();

        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-secret")]
    public async Task Start_MissingOrWrongSecret_Returns401WithoutStarting(string? providedSecret)
    {
        // Arrange
        UseSecret(providedSecret);

        // Act
        var response = await _client.PostAsJsonAsync(StartPath, NewStartCommand(Guid.NewGuid()));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.StartCalls);
    }

    [Fact]
    public async Task Start_ValidSecret_StartsAndReturnsAcceptedWithHandle()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsJsonAsync(StartPath, NewStartCommand(workloadId));

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(workloadId, (await response.Content.ReadFromJsonAsync<ExecutionHandle>())!.WorkloadId);
        Assert.Equal([workloadId], _executor.StartCalls.Select(command => command.WorkloadId));
    }

    /// <summary>A vCPU may be a fraction of a CPU.</summary>
    [Fact]
    public async Task Start_FractionalVCpu_PassesItToTheExecutor()
    {
        // Arrange
        const decimal vCpu = 0.5m;
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();
        var windowStart = DateTimeOffset.UtcNow;
        var body = $$"""
            {"workloadId":"{{workloadId}}","dockerImage":"example/workload:latest","vCpu":0.5,"ramMb":512,
             "executionWindows":[{"startUtc":"{{windowStart:O}}","endUtc":"{{windowStart.AddHours(1):O}}"}]}
            """;

        // Act
        await _client.PostAsync(StartPath, new StringContent(body, Encoding.UTF8, MediaTypeNames.Application.Json));

        // Assert
        Assert.Equal(vCpu, Assert.Single(_executor.StartCalls).VCpu);
    }

    /// <summary>P.1: /start hands its windows to the scheduler, which pauses a workload started outside them.</summary>
    [Fact]
    public async Task Start_OutsideTheFirstWindow_SchedulerPausesTheWorkload()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();
        var command = NewStartCommand(workloadId, startsInHours: 1);

        // Act
        await _client.PostAsJsonAsync(StartPath, command);
        await WaitForPauseCallAsync();

        // Assert
        Assert.Equal([workloadId], _executor.PauseCalls);
    }

    [Fact]
    public async Task Start_ExecutorProducesNoContainer_DoesNotRegisterWithTheScheduler()
    {
        // Arrange
        _executor.OnStart = command => new ExecutionHandle(command.WorkloadId, string.Empty);
        UseSecret(Secret);
        var command = NewStartCommand(Guid.NewGuid(), startsInHours: 1);

        // Act
        var response = await _client.PostAsJsonAsync(StartPath, command);
        await WaitForPauseCallAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(_executor.PauseCalls);
    }

    /// <summary>R.2: no container is created once the output volumes' disk is nearly full.</summary>
    [Fact]
    public async Task Start_TooLittleFreeDiskSpace_Returns507WithoutStarting()
    {
        // Arrange
        const string expectedDetail = "1.0 GB is free";
        UseSecret(Secret);
        _readFreeDiskBytes = () => OneGigabyte;

        // Act
        var response = await _client.PostAsJsonAsync(StartPath, NewStartCommand(Guid.NewGuid()));

        // Assert
        Assert.Equal(HttpStatusCode.InsufficientStorage, response.StatusCode);
        Assert.Contains(expectedDetail, (await response.Content.ReadFromJsonAsync<ProblemDetailsBody>())!.Detail);
        Assert.Empty(_executor.StartCalls);
    }

    /// <summary>No start unless there is known to be space; 503 tells it apart from a full disk.</summary>
    [Fact]
    public async Task Start_FreeDiskSpaceUnreadable_Returns503WithoutStarting()
    {
        // Arrange
        const string expectedTitle = "Disk space unknown";
        UseSecret(Secret);
        _readFreeDiskBytes = () => throw new DriveNotFoundException("no such path");

        // Act
        var response = await _client.PostAsJsonAsync(StartPath, NewStartCommand(Guid.NewGuid()));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedTitle, (await response.Content.ReadFromJsonAsync<ProblemDetailsBody>())!.Title);
        Assert.Empty(_executor.StartCalls);
    }

    [Fact]
    public async Task Start_AdoptOnly_AdoptsInsteadOfStarting()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsJsonAsync(AdoptOnlyStartPath, NewStartCommand(workloadId));

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.AdoptCalls.Select(command => command.WorkloadId));
        Assert.Empty(_executor.StartCalls);
    }

    /// <summary>Adopting an existing container needs no new disk space, so it isn't refused.</summary>
    [Fact]
    public async Task Start_AdoptOnlyWithTooLittleFreeDiskSpace_StillAdopts()
    {
        // Arrange
        UseSecret(Secret);
        _readFreeDiskBytes = () => OneGigabyte;
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsJsonAsync(AdoptOnlyStartPath, NewStartCommand(workloadId));

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.AdoptCalls.Select(command => command.WorkloadId));
    }

    /// <summary>P.1: an adopted workload's windows are registered again, so it is paused outside them.</summary>
    [Fact]
    public async Task Start_AdoptOnlyOutsideTheFirstWindow_SchedulerPausesTheAdoptedWorkload()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();
        var command = NewStartCommand(workloadId, startsInHours: 1);

        // Act
        await _client.PostAsJsonAsync(AdoptOnlyStartPath, command);
        await WaitForPauseCallAsync();

        // Assert
        Assert.Equal([workloadId], _executor.PauseCalls);
    }

    [Fact]
    public async Task Pause_ValidSecret_PausesAndReturnsAccepted()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsync($"/api/execution/{workloadId}/pause", content: null);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.PauseCalls);
    }

    [Fact]
    public async Task Resume_ValidSecret_ResumesAndReturnsAccepted()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsync($"/api/execution/{workloadId}/resume", content: null);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.ResumeCalls);
    }

    /// <summary>The container is left as it was, so the caller can retry.</summary>
    [Fact]
    public async Task Pause_DockerFails_Returns503()
    {
        // Arrange
        UseSecret(Secret);
        _executor.FailingPauseCount = 1;

        // Act
        var response = await _client.PostAsync($"/api/execution/{Guid.NewGuid()}/pause", content: null);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Resume_DockerFails_Returns503()
    {
        // Arrange
        UseSecret(Secret);
        _executor.FailingResumeCount = 1;

        // Act
        var response = await _client.PostAsync($"/api/execution/{Guid.NewGuid()}/resume", content: null);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Stop_ValidSecret_StopsAndReturnsAccepted()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();

        // Act
        var response = await _client.PostAsync($"/api/execution/{workloadId}/stop", content: null);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.StopCalls);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("stop")]
    public async Task WorkloadCommand_NoSecret_Returns401WithoutCallingTheExecutor(string command)
    {
        // Arrange
        var path = $"/api/execution/{Guid.NewGuid()}/{command}";

        // Act
        var response = await _client.PostAsync(path, content: null);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.PauseCalls.Concat(_executor.ResumeCalls).Concat(_executor.StopCalls));
    }

    private sealed record ProblemDetailsBody(string Title, string Detail);

    private void UseSecret(string? secret)
    {
        _client.DefaultRequestHeaders.Remove(SecretHeaderName);
        _client.DefaultRequestHeaders.TryAddWithoutValidation(SecretHeaderName, secret);
    }

    /// <summary>Register() evaluates on a background task; waits up to 2 s for its first pause.</summary>
    private async Task WaitForPauseCallAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (_executor.PauseCalls.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private static StartCommand NewStartCommand(Guid workloadId, int startsInHours = 0) => new(
        workloadId, "example/workload:latest", VCpu: 1, RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow.AddHours(startsInHours), DateTimeOffset.UtcNow.AddHours(startsInHours + 1))]);
}
