using Docker.DotNet;
using ExecutionController.Api;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Transport;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;

var httpPort = configuration["HTTP_PORT"]
    ?? throw new InvalidOperationException("HTTP_PORT is required");
builder.WebHost.UseUrls($"http://0.0.0.0:{httpPort}");

var sharedSecret = configuration["EXECUTION_CONTROLLER_SHARED_SECRET"]
    ?? throw new InvalidOperationException("EXECUTION_CONTROLLER_SHARED_SECRET is required");

builder.Services.Configure<WebSocketTransportOptions>(o =>
{
    o.BackendWebSocketUrl = configuration["BACKEND_WEBSOCKET_URL"]
        ?? throw new InvalidOperationException("BACKEND_WEBSOCKET_URL is required");
    o.SharedSecret = sharedSecret;
    configuration.GetSection(WebSocketTransportOptions.SectionName).Bind(o);
});

builder.Services.Configure<DockerWorkloadExecutorOptions>(o =>
    configuration.GetSection(DockerWorkloadExecutorOptions.SectionName).Bind(o));

// Per-workload Execution Database: a schema + role inside the SAME System Database Postgres server
// Backend API uses (architects' decision, 22/09/2026 - no longer a separately spawned Postgres
// container). Reuses the exact env var name Backend API's own Postgres connection uses.
builder.Services.Configure<ExecutionDatabaseProvisionerOptions>(o =>
{
    o.SystemDatabaseConnectionString = configuration["POSTGRES_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("POSTGRES_CONNECTION_STRING is required");
});

builder.Services.Configure<CouchDbOptions>(o =>
{
    o.Url = configuration["COUCHDB_URL"] ?? throw new InvalidOperationException("COUCHDB_URL is required");
    o.Username = configuration["COUCHDB_USERNAME"] ?? throw new InvalidOperationException("COUCHDB_USERNAME is required");
    o.Password = configuration["COUCHDB_PASSWORD"] ?? throw new InvalidOperationException("COUCHDB_PASSWORD is required");
    o.DatabaseName = configuration["COUCHDB_DATABASE_NAME"] ?? o.DatabaseName;
});

// DOCKER_HOST (env-vars.md) is optional; Docker.DotNet defaults to the local platform socket/pipe when
// no URI is given, which is the common case for a self-hosted Linux Docker host (CLAUDE.md §2).
var dockerHost = configuration["DOCKER_HOST"];
var dockerClient = string.IsNullOrWhiteSpace(dockerHost)
    ? new DockerClientConfiguration().CreateClient()
    : new DockerClientConfiguration(new Uri(dockerHost)).CreateClient();

builder.Services.AddSingleton<IDockerClient>(dockerClient);
builder.Services.AddSingleton(sp => sp.GetRequiredService<IDockerClient>().Containers);
builder.Services.AddSingleton<IWorkloadExecutor, DockerWorkloadExecutor>();

builder.Services.AddHttpClient<ILogRepository, CouchDbLogRepository>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ExecutionWindowScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecutionWindowScheduler>());
builder.Services.AddHostedService<ExecutionControllerHostedService>();

var app = builder.Build();

app.MapExecutionEndpoints(sharedSecret);

app.Run();
