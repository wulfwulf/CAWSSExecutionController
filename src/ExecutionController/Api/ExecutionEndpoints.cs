using Contracts;
using ExecutionController.Execution;

namespace ExecutionController.Api;

/// <summary>
/// The REST side of the transport (contracts.md "Backend API -> Execution Controller"). Handlers are
/// intentionally thin: validate the shared-secret header, call straight through to IWorkloadExecutor,
/// no business logic here — per execution-controller-component-design.md.
/// </summary>
public static class ExecutionEndpoints
{
    private const string SharedSecretHeaderName = "X-Execution-Controller-Secret";

    public static void MapExecutionEndpoints(this WebApplication app, string sharedSecret)
    {
        var group = app.MapGroup("/api/execution");

        group.MapPost("/start", async (StartCommand command, IWorkloadExecutor executor, ExecutionWindowScheduler scheduler, HttpRequest request, CancellationToken ct) =>
        {
            if (!IsAuthorized(request, sharedSecret))
            {
                return Results.Unauthorized();
            }

            var handle = await executor.StartAsync(command, ct);
            if (!string.IsNullOrEmpty(handle.ContainerId))
            {
                // Only hand the windows to the scheduler once a container actually exists - StartAsync
                // reports its own failure as a Failed StatusChangedEvent (see DockerWorkloadExecutor),
                // and registering afterwards would incorrectly resurrect the workload as "running".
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

    // Same interim shared-secret mechanism as the WebSocket adapter's handshake header (ADR-0002 #1),
    // just carried as a plain REST header now instead of a WebSocket handshake header.
    private static bool IsAuthorized(HttpRequest request, string expectedSecret) =>
        request.Headers.TryGetValue(SharedSecretHeaderName, out var provided) && provided == expectedSecret;
}
