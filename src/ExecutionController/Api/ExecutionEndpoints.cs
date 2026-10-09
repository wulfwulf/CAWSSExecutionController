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
        group.MapPost("/start", async (StartCommand command, bool? adoptOnly, IWorkloadExecutor executor, ExecutionWindowScheduler scheduler, DiskSpaceGuard diskSpaceGuard, HttpRequest request, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            if (adoptOnly != true && await diskSpaceGuard.CheckAsync(cancellationToken) is { } refusal)
            {
                return refusal.FreeSpaceUnknown
                    ? Results.Problem(refusal.Detail, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Disk space unknown")
                    : Results.Problem(refusal.Detail, statusCode: StatusCodes.Status507InsufficientStorage, title: "Insufficient storage");
            }

            var handle = adoptOnly == true
                ? await executor.AdoptAsync(command, cancellationToken)
                : await executor.StartAsync(command, cancellationToken);
            if (!string.IsNullOrEmpty(handle.ContainerId))
            {
                // Only registered once a container exists, so a failed start isn't resumed later.
                scheduler.Register(command.WorkloadId, command.ExecutionWindows);
            }

            return Results.Accepted(value: handle);
        });

        group.MapPost("/{workloadId:guid}/pause", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            return await TransitionAsync(() => executor.PauseAsync(workloadId, cancellationToken), "Container not paused");
        });

        group.MapPost("/{workloadId:guid}/resume", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            return await TransitionAsync(() => executor.ResumeAsync(workloadId, cancellationToken), "Container not resumed");
        });

        group.MapPost("/{workloadId:guid}/stop", async (Guid workloadId, IWorkloadExecutor executor, HttpRequest request, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            await executor.StopAsync(workloadId, cancellationToken);
            return Results.Accepted();
        });
    }

    /// <summary>503 when Docker failed; the container is left as it was, so the call can be retried.</summary>
    private static async Task<IResult> TransitionAsync(Func<Task> transition, string failureTitle)
    {
        try
        {
            await transition();
            return Results.Accepted();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: failureTitle);
        }
    }

    // Shared secret header (ADR-0002 #1).
    internal static bool IsAuthorized(HttpRequest request, string expectedSecret) =>
        request.Headers.TryGetValue(SharedSecretHeaderName, out var provided) && provided == expectedSecret;
}
