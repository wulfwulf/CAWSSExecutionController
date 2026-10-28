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

builder.Services.Configure<DockerWorkloadExecutorOptions>(options =>
{
    configuration.GetSection(DockerWorkloadExecutorOptions.SectionName).Bind(options);
    // Optional: lets workload images be pulled from the system registry. Unset = anonymous pulls only.
    options.RegistryUrl = configuration["DOCKER_REGISTRY_PUBLIC_URL"] ?? options.RegistryUrl;
    options.RegistryUsername = configuration["DOCKER_REGISTRY_API_USERNAME"] ?? options.RegistryUsername;
    options.RegistryPassword = configuration["DOCKER_REGISTRY_API_PASSWORD"] ?? options.RegistryPassword;
});

// Docker accepts 10-1000, or 0 for its default; anything else would fail every container create.
builder.Services.AddOptions<DockerWorkloadExecutorOptions>()
    .Validate(options => options.BlkioWeight is 0 or (>= 10 and <= 1000), "DockerWorkloadExecutor:BlkioWeight must be 0 or 10-1000")
    .ValidateOnStart();

builder.Services.Configure<DiskSpaceGuardOptions>(options =>
{
    configuration.GetSection(DiskSpaceGuardOptions.SectionName).Bind(options);
    options.VolumesPath = configuration["DOCKER_VOLUMES_PATH"] ?? options.VolumesPath;
});
builder.Services.AddSingleton<DiskSpaceGuard>();

builder.Services.Configure<WorkloadRetentionOptions>(options =>
{
    configuration.GetSection(WorkloadRetentionOptions.SectionName).Bind(options);
    options.DataPath = configuration["EXECUTION_CONTROLLER_DATA_PATH"] ?? options.DataPath;
    options.RetentionDays = configuration.GetValue("OUTPUT_RETENTION_DAYS", options.RetentionDays);
});
builder.Services.AddOptions<WorkloadRetentionOptions>()
    .Validate(options => options.RetentionDays >= 1, "OUTPUT_RETENTION_DAYS must be at least 1")
    .Validate(options => options.SweepIntervalMinutes >= 1, "WorkloadRetention:SweepIntervalMinutes must be at least 1")
    .ValidateOnStart();
builder.Services.AddSingleton<WorkloadArchive>();
builder.Services.AddSingleton<StatusDelivery>();

builder.Services.Configure<CouchDbOptions>(o =>
{
    o.Url = configuration["COUCHDB_URL"] ?? throw new InvalidOperationException("COUCHDB_URL is required");
    o.Username = configuration["COUCHDB_USERNAME"] ?? throw new InvalidOperationException("COUCHDB_USERNAME is required");
    o.Password = configuration["COUCHDB_PASSWORD"] ?? throw new InvalidOperationException("COUCHDB_PASSWORD is required");
    o.DatabaseName = configuration["COUCHDB_DATABASE_NAME"] ?? o.DatabaseName;
});
builder.Services.Configure<LogRetentionOptions>(options =>
{
    configuration.GetSection(LogRetentionOptions.SectionName).Bind(options);
    options.RetentionDays = configuration.GetValue("LOG_RETENTION_DAYS", options.RetentionDays);
});
builder.Services.AddOptions<LogRetentionOptions>()
    .Validate(options => options.RetentionDays >= 1, "LOG_RETENTION_DAYS must be at least 1")
    .Validate(options => options.SweepIntervalHours >= 1, "LogRetention:SweepIntervalHours must be at least 1")
    .ValidateOnStart();
builder.Services.AddHostedService<LogRetention>();

// DOCKER_HOST is optional; Docker.DotNet defaults to the local socket.
var dockerHost = configuration["DOCKER_HOST"];
var dockerClient = string.IsNullOrWhiteSpace(dockerHost)
    ? new DockerClientConfiguration().CreateClient()
    : new DockerClientConfiguration(new Uri(dockerHost)).CreateClient();

builder.Services.AddSingleton<IDockerClient>(dockerClient);
builder.Services.AddSingleton(sp => sp.GetRequiredService<IDockerClient>().Containers);
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<IDockerClient>().Images);
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<IDockerClient>().Volumes);
builder.Services.AddSingleton<HostBootTime>();

builder.Services.Configure<PeakMemoryTrackerOptions>(options =>
{
    configuration.GetSection(PeakMemoryTrackerOptions.SectionName).Bind(options);
    options.CgroupPath = configuration["HOST_CGROUP_PATH"] ?? options.CgroupPath;
});
builder.Services.AddOptions<PeakMemoryTrackerOptions>()
    .Validate(options => options.SampleIntervalSeconds >= 1, "PeakMemoryTracker:SampleIntervalSeconds must be at least 1")
    .ValidateOnStart();
builder.Services.AddSingleton<PeakMemoryTracker>();
builder.Services.AddSingleton<IWorkloadExecutor, DockerWorkloadExecutor>();
builder.Services.AddSingleton<IWorkloadOutputStore, DockerWorkloadOutputStore>();

builder.Services.AddHttpClient<ILogRepository, CouchDbLogRepository>();
builder.Services.AddSingleton<CouchDbLogQueue>();
builder.Services.AddSingleton<ILoggerProvider, CouchDbLoggerProvider>();
builder.Services.AddHostedService<CouchDbLogWriter>();

builder.Services.Configure<ExecutionWindowSchedulerOptions>(o =>
    configuration.GetSection(ExecutionWindowSchedulerOptions.SectionName).Bind(o));
builder.Services.AddSingleton<IWorkloadProgressReader, ContainerLogProgressReader>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ExecutionWindowScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecutionWindowScheduler>());
builder.Services.AddHostedService<ExecutionControllerHostedService>();
builder.Services.AddHostedService<WorkloadCleanup>();

var app = builder.Build();

app.MapExecutionEndpoints(sharedSecret);
app.MapWorkloadOutputEndpoints(sharedSecret);

app.Run();
