using ExecutionController.Execution;
using Microsoft.AspNetCore.Http.Features;

namespace ExecutionController.Api;

/// <summary>
/// REST endpoints through which Backend API reads what a workload left behind (US 4.7, contracts.md):
/// a zip of its output volume and its container's stdout/stderr. Same shared secret as ExecutionEndpoints.
/// </summary>
public static class WorkloadOutputEndpoints
{
    public static void MapWorkloadOutputEndpoints(this WebApplication app, string sharedSecret)
    {
        var group = app.MapGroup("/api/execution/{workloadId:guid}");

        group.MapGet("/output", (Guid workloadId, IWorkloadOutputStore store, HttpRequest request, CancellationToken cancellationToken) =>
        {
            // ZipArchive flushes each entry synchronously, which Kestrel rejects unless allowed.
            request.HttpContext.Features.GetRequiredFeature<IHttpBodyControlFeature>().AllowSynchronousIO = true;
            return ServeAsync(request, sharedSecret, () => store.FindOutputAsync(workloadId, cancellationToken), "application/zip", cancellationToken);
        });

        group.MapGet("/logs", (Guid workloadId, IWorkloadOutputStore store, HttpRequest request, CancellationToken cancellationToken) =>
            ServeAsync(request, sharedSecret, () => store.FindLogsAsync(workloadId, cancellationToken), "text/plain; charset=utf-8", cancellationToken));
    }

    private static async Task<IResult> ServeAsync(
        HttpRequest request, string sharedSecret, Func<Task<ContentWriter?>> find, string contentType, CancellationToken cancellationToken)
    {
        if (!ExecutionEndpoints.IsAuthorized(request, sharedSecret))
        {
            return Results.Unauthorized();
        }

        var writer = await find();
        return writer is null ? Results.NotFound() : Results.Stream(destination => writer(destination, cancellationToken), contentType);
    }
}
