using Docker.DotNet;
using ExecutionController.Execution;
using ExecutionController.Logging;
using ExecutionController.Transport;

// No web server: all traffic goes over the SignalR connection this service opens to the Backend API's hub.
var builder = Host.CreateApplicationBuilder(args);
var configuration = builder.Configuration;

var sharedSecret = configuration["EXECUTION_CONTROLLER_SHARED_SECRET"]
    ?? throw new InvalidOperationException("EXECUTION_CONTROLLER_SHARED_SECRET is required");

builder.Services.Configure<SignalRTransportOptions>(options =>
{
    options.BackendHubUrl = configuration["BACKEND_WEBSOCKET_URL"]
        ?? throw new InvalidOperationException("BACKEND_WEBSOCKET_URL is required");
    options.SharedSecret = sharedSecret;
    configuration.GetSection(SignalRTransportOptions.SectionName).Bind(options);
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
    .Validate(options => options.PidsLimit > 0, "DockerWorkloadExecutor:PidsLimit must be positive")
    .Validate(options => !string.IsNullOrWhiteSpace(options.User) && options.User.Split(':')[0] is not ("0" or "root"),
        "DockerWorkloadExecutor:User must be a non-root user")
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

builder.Services.Configure<CouchDbOptions>(options =>
{
    options.Url = configuration["COUCHDB_URL"] ?? throw new InvalidOperationException("COUCHDB_URL is required");
    options.Username = configuration["COUCHDB_USERNAME"] ?? throw new InvalidOperationException("COUCHDB_USERNAME is required");
    options.Password = configuration["COUCHDB_PASSWORD"] ?? throw new InvalidOperationException("COUCHDB_PASSWORD is required");
    options.DatabaseName = configuration["COUCHDB_DATABASE_NAME"] ?? options.DatabaseName;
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
builder.Services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<IDockerClient>().Containers);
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
builder.Services.Configure<EnergyTrackerOptions>(options =>
{
    configuration.GetSection(EnergyTrackerOptions.SectionName).Bind(options);
    options.CgroupPath = configuration["HOST_CGROUP_PATH"] ?? options.CgroupPath;
    options.RaplPath = configuration["HOST_RAPL_PATH"] ?? options.RaplPath;
    options.IdlePowerWatts = configuration.GetValue("HOST_IDLE_POWER_WATTS", options.IdlePowerWatts);
});
builder.Services.AddOptions<EnergyTrackerOptions>()
    .Validate(options => options.SampleIntervalSeconds >= 1, "EnergyTracker:SampleIntervalSeconds must be at least 1")
    .Validate(options => options.IdlePowerWatts is null or >= 0, "HOST_IDLE_POWER_WATTS must not be negative")
    .ValidateOnStart();
builder.Services.AddSingleton<EnergyTracker>();
builder.Services.AddSingleton<IWorkloadExecutor, DockerWorkloadExecutor>();
builder.Services.AddSingleton<IWorkloadOutputStore, DockerWorkloadOutputStore>();

builder.Services.AddHttpClient<ILogRepository, CouchDbLogRepository>();
builder.Services.AddSingleton<CouchDbLogQueue>();
builder.Services.AddSingleton<ILoggerProvider, CouchDbLoggerProvider>();
builder.Services.AddHostedService<CouchDbLogWriter>();

builder.Services.Configure<ExecutionWindowSchedulerOptions>(options =>
    configuration.GetSection(ExecutionWindowSchedulerOptions.SectionName).Bind(options));
builder.Services.AddSingleton<IWorkloadProgressReader, ContainerLogProgressReader>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ExecutionWindowScheduler>();
builder.Services.AddSingleton<WorkloadStarter>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ExecutionWindowScheduler>());
builder.Services.AddHostedService<ExecutionControllerHostedService>();
builder.Services.AddHostedService<WorkloadCleanup>();

builder.Build().Run();
