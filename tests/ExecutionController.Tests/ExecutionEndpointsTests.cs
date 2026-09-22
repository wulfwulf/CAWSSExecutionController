using System.Net;
using System.Net.Http.Json;
using Contracts;
using ExecutionController.Api;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExecutionController.Tests;

/// <summary>
/// ExecutionEndpoints is the REST side of the transport (Backend API -> Execution Controller,
/// CLAUDE.md §4's "Kendt uoverensstemmelse" note). Its own doc comment says handlers are "intentionally
/// thin: validate the shared-secret header, call straight through to IWorkloadExecutor, no business
/// logic here" - these tests verify exactly that thinness against a real (loopback, dynamic-port)
/// Kestrel server, using FakeWorkloadExecutor instead of a live Docker daemon. No new test package is
/// needed for this: WebApplication/Kestrel already ship as part of ExecutionController.csproj's
/// Microsoft.NET.Sdk.Web framework reference, which flows transitively into this test project.
/// </summary>
public sealed class ExecutionEndpointsTests : IAsyncDisposable
{
    private const string SecretHeaderName = "X-Execution-Controller-Secret";
    private const string Secret = "test-shared-secret";

    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private readonly FakeWorkloadExecutor _executor = new();

    public ExecutionEndpointsTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IWorkloadExecutor>(_executor);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ExecutionWindowScheduler>();

        _app = builder.Build();
        _app.MapExecutionEndpoints(Secret);
        _app.Start();

        var address = _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private static StartCommand NewStartCommand(Guid workloadId) => new(
        workloadId, "example/workload:latest", VCpu: 1, RamMb: 512,
        ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))]);

    [Fact]
    public async Task Start_WithoutSharedSecret_ReturnsUnauthorized_AndDoesNotCallExecutor()
    {
        var response = await _client.PostAsJsonAsync("/api/execution/start", NewStartCommand(Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.StartCalls);
    }

    [Fact]
    public async Task Start_WithWrongSharedSecret_ReturnsUnauthorized()
    {
        _client.DefaultRequestHeaders.Add(SecretHeaderName, "wrong-secret");

        var response = await _client.PostAsJsonAsync("/api/execution/start", NewStartCommand(Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Start_WithValidSharedSecret_CallsExecutorAndReturnsAcceptedWithHandle()
    {
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();

        var response = await _client.PostAsJsonAsync("/api/execution/start", NewStartCommand(workloadId));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var handle = await response.Content.ReadFromJsonAsync<ExecutionHandle>();
        Assert.Equal(workloadId, handle!.WorkloadId);
        Assert.Equal([workloadId], _executor.StartCalls.Select(c => c.WorkloadId));
    }

    [Fact]
    public async Task Start_WithValidSharedSecret_RegistersWindowsWithTheScheduler_SoAWorkloadStartingOutsideItsWindowGetsPausedAutomatically()
    {
        // End-to-end regression test for the P.1 gap (backlog.md #1): ExecutionWindows used to be
        // recorded on StartAsync and never read again. This exercises the real HTTP handler wiring
        // (not just ExecutionWindowScheduler in isolation) to catch a regression where /start stops
        // handing its windows to the scheduler.
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();
        var futureWindow = new ExecutionWindow(DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow.AddHours(2));
        var command = new StartCommand(workloadId, "example/workload:latest", VCpu: 1, RamMb: 512, ExecutionWindows: [futureWindow]);

        var response = await _client.PostAsJsonAsync("/api/execution/start", command);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        // Register() evaluates immediately on its own fire-and-forget Task rather than being awaited by
        // the endpoint handler, so poll briefly instead of asserting the instant the HTTP call returns.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (_executor.PauseCalls.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal([workloadId], _executor.PauseCalls);
    }

    [Fact]
    public async Task Start_WhenTheExecutorFailsToProduceAContainer_DoesNotRegisterWithTheScheduler()
    {
        _executor.OnStart = command => new ExecutionHandle(command.WorkloadId, string.Empty);
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();
        var futureWindow = new ExecutionWindow(DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow.AddHours(2));
        var command = new StartCommand(workloadId, "example/workload:latest", VCpu: 1, RamMb: 512, ExecutionWindows: [futureWindow]);

        var response = await _client.PostAsJsonAsync("/api/execution/start", command);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await Task.Delay(200); // give a wrongly-registered scheduler entry a chance to misfire
        Assert.Empty(_executor.PauseCalls);
    }

    [Fact]
    public async Task Pause_WithValidSharedSecret_CallsExecutorAndReturnsAccepted()
    {
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();

        var response = await _client.PostAsync($"/api/execution/{workloadId}/pause", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.PauseCalls);
    }

    [Fact]
    public async Task Pause_WithoutSharedSecret_ReturnsUnauthorized_AndDoesNotCallExecutor()
    {
        var response = await _client.PostAsync($"/api/execution/{Guid.NewGuid()}/pause", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.PauseCalls);
    }

    [Fact]
    public async Task Resume_WithValidSharedSecret_CallsExecutorAndReturnsAccepted()
    {
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();

        var response = await _client.PostAsync($"/api/execution/{workloadId}/resume", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.ResumeCalls);
    }

    [Fact]
    public async Task Resume_WithoutSharedSecret_ReturnsUnauthorized_AndDoesNotCallExecutor()
    {
        var response = await _client.PostAsync($"/api/execution/{Guid.NewGuid()}/resume", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.ResumeCalls);
    }

    [Fact]
    public async Task Stop_WithValidSharedSecret_CallsExecutorAndReturnsAccepted()
    {
        _client.DefaultRequestHeaders.Add(SecretHeaderName, Secret);
        var workloadId = Guid.NewGuid();

        var response = await _client.PostAsync($"/api/execution/{workloadId}/stop", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal([workloadId], _executor.StopCalls);
    }

    [Fact]
    public async Task Stop_WithoutSharedSecret_ReturnsUnauthorized_AndDoesNotCallExecutor()
    {
        var response = await _client.PostAsync($"/api/execution/{Guid.NewGuid()}/stop", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_executor.StopCalls);
    }
}
