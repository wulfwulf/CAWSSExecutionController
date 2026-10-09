using System.Net;
using ExecutionController.Api;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExecutionController.Tests.Api;

/// <summary>US 4.7: tests the endpoints against a real loopback Kestrel server with FakeWorkloadOutputStore.</summary>
public sealed class WorkloadOutputEndpointsTests : IAsyncDisposable
{
    private const string SecretHeaderName = "X-Execution-Controller-Secret";
    private const string Secret = "test-shared-secret";
    private const string Content = "content";
    private const string ZipMediaType = "application/zip";
    private const string TextMediaType = "text/plain";

    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private readonly FakeWorkloadOutputStore _store = new();

    public WorkloadOutputEndpointsTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IWorkloadOutputStore>(_store);

        _app = builder.Build();
        _app.MapWorkloadOutputEndpoints(Secret);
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
    [InlineData("output", null)]
    [InlineData("output", "wrong-secret")]
    [InlineData("logs", null)]
    [InlineData("logs", "wrong-secret")]
    public async Task Get_MissingOrWrongSecret_Returns401WithoutLookingUp(string resource, string? providedSecret)
    {
        // Arrange
        UseSecret(providedSecret);

        // Act
        var response = await _client.GetAsync($"/api/execution/{Guid.NewGuid()}/{resource}");

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_store.Lookups);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("logs")]
    public async Task Get_NothingStored_Returns404(string resource)
    {
        // Arrange
        UseSecret(Secret);

        // Act
        var response = await _client.GetAsync($"/api/execution/{Guid.NewGuid()}/{resource}");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetOutput_VolumeExists_StreamsItAsAZip()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();
        _store.Outputs[workloadId] = Content;

        // Act
        var response = await _client.GetAsync($"/api/execution/{workloadId}/output");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ZipMediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Content, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetLogs_ContainerExists_StreamsThemAsText()
    {
        // Arrange
        UseSecret(Secret);
        var workloadId = Guid.NewGuid();
        _store.Logs[workloadId] = Content;

        // Act
        var response = await _client.GetAsync($"/api/execution/{workloadId}/logs");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TextMediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Content, await response.Content.ReadAsStringAsync());
    }

    private void UseSecret(string? secret)
    {
        _client.DefaultRequestHeaders.Remove(SecretHeaderName);
        _client.DefaultRequestHeaders.TryAddWithoutValidation(SecretHeaderName, secret);
    }
}
