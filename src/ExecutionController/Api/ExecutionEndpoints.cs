using Contracts;
using ExecutionController.Execution;

namespace ExecutionController.Api;

/// <summary>
/// REST endpoints for Backend API's commands (contracts.md). Handlers check the shared secret and call
/// IWorkloadExecutor.
/// </summary>
public static class ExecutionEndpoints
{
    private const string SharedSecretHeaderName = "X-Execution-Controller-Secret";

    public static void MapExecutionEndpoints(this WebApplication app, string sharedSecret)
    {
        var group = app.MapGroup("/api/execution");

        // adoptOnly: the workload already ran, so only its existing container may be adopted, never a new one created.
        group.MapPost("/start", async (StartCommand command, bool? adoptOnly, IWorkloadExecutor executor, ExecutionWindowScheduler scheduler, HttpRequest request, CancellationToken ct) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            var handle = adoptOnly == true
                ? await executor.AdoptAsync(command, ct)
                : await executor.StartAsync(command, ct);
            if (!string.IsNullOrEmpty(handle.ContainerId))
            {
                // Only registered once a container exists, so a failed start isn't resumed later.
                scheduler.Register(command.WorkloadId, command.ExecutionWindows);
            }

            return Results.Accepted(value: handle);
        });

        group.MapPost("/{workloadId:guid}/pause", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken ct) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            await executor.PauseAsync(workloadId, ct);
            return Results.Accepted();
        });

        group.MapPost("/{workloadId:guid}/resume", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken ct) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            await executor.ResumeAsync(workloadId, ct);
            return Results.Accepted();
        });

        group.MapPost("/{workloadId:guid}/stop", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken ct) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            await executor.StopAsync(workloadId, ct);
            return Results.Accepted();
        });
    }

    // Shared secret header (ADR-0002 #1).
    private static bool IsAuthorized(HttpRequest request, string expectedSecret) =>
        request.Headers.TryGetValue(SharedSecretHeaderName, out var provided) && provided == expectedSecret;
}
