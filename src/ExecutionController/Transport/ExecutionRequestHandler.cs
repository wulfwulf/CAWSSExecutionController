using System.Collections.Concurrent;
using Contracts;
using ExecutionController.Execution;
using Microsoft.Extensions.Logging;

namespace ExecutionController.Transport;

/// <summary>What to send back for a request: a "reply" message, or for a "read" a download chunk.</summary>
public sealed record ExecutionResponse(ExecutionMessage? Reply, byte[]? Chunk);

/// <summary>
/// Translates the Backend API's requests from the WebSocket connection (contracts.md) into calls on
/// WorkloadStarter, IWorkloadExecutor and IWorkloadOutputStore, and their results into replies. One instance
/// per connection: its downloads end with it.
/// </summary>
public sealed class ExecutionRequestHandler(
    WorkloadStarter workloadStarter,
    IWorkloadExecutor executor,
    IWorkloadOutputStore outputStore,
    ILogger<ExecutionRequestHandler> logger) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, WorkloadDownload> _downloads = new();
    private volatile bool _disposed;

    /// <returns>What to send back, or null when nothing is: for "cancel", and for a request without a RequestId.</returns>
    public async Task<ExecutionResponse?> HandleAsync(ExecutionMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestId is not { } requestId)
        {
            logger.LogWarning("Ignored a '{Type}' message from the Backend API without a request id", request.Type);
            return null;
        }

        try
        {
            return request.Type switch
            {
                ExecutionMessageType.Start => await StartAsync(request, requestId, cancellationToken),
                ExecutionMessageType.Stop => await StopAsync(request, requestId, cancellationToken),
                ExecutionMessageType.Output => await OpenDownloadAsync(requestId, request.WorkloadId, outputStore.FindOutputAsync, cancellationToken),
                ExecutionMessageType.Logs => await OpenDownloadAsync(requestId, request.WorkloadId, outputStore.FindLogsAsync, cancellationToken),
                ExecutionMessageType.Read => await ReadAsync(requestId, cancellationToken),
                ExecutionMessageType.Cancel => await CancelAsync(requestId),
                _ => Reply(requestId, ExecutionReplyResult.Failed, $"Unknown request type '{request.Type}'."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The container is left as it was, so the Backend API can retry.
            logger.LogError(exception, "The {Type} request {RequestId} failed", request.Type, requestId);
            return Reply(requestId, ExecutionReplyResult.Failed, exception.Message);
        }
    }

    private async Task<ExecutionResponse> StartAsync(ExecutionMessage request, Guid requestId, CancellationToken cancellationToken)
    {
        if (request.Command is not { } command)
        {
            return Reply(requestId, ExecutionReplyResult.Failed, "A start request needs a command.");
        }

        return await workloadStarter.StartAsync(command, request.AdoptOnly, cancellationToken) is { } refusal
            ? Reply(
                requestId,
                refusal.FreeSpaceUnknown ? ExecutionReplyResult.DiskSpaceUnknown : ExecutionReplyResult.InsufficientStorage,
                refusal.Detail)
            : Reply(requestId, ExecutionReplyResult.Accepted);
    }

    private async Task<ExecutionResponse> StopAsync(ExecutionMessage request, Guid requestId, CancellationToken cancellationToken)
    {
        if (request.WorkloadId is not { } workloadId)
        {
            return Reply(requestId, ExecutionReplyResult.Failed, "A stop request needs a workload id.");
        }

        await executor.StopAsync(workloadId, cancellationToken);
        return Reply(requestId, ExecutionReplyResult.Accepted);
    }

    /// <summary>"not-found" when there is nothing, whether not yet or no longer: the Backend API, which knows
    /// whether the workload finished, tells these apart.</summary>
    private async Task<ExecutionResponse> OpenDownloadAsync(
        Guid requestId, Guid? workloadId, Func<Guid, CancellationToken, Task<ContentWriter?>> find, CancellationToken cancellationToken)
    {
        if (workloadId is null)
        {
            return Reply(requestId, ExecutionReplyResult.Failed, "A download request needs a workload id.");
        }

        if (await find(workloadId.Value, cancellationToken) is not { } writer)
        {
            return Reply(requestId, ExecutionReplyResult.NotFound);
        }

        var download = new WorkloadDownload(writer);
        // After disposal, or under a request id already in use, nothing would ever end the download.
        if (_disposed || !_downloads.TryAdd(requestId, download))
        {
            await download.DisposeAsync();
            return Reply(requestId, ExecutionReplyResult.Failed, "The download can't be opened on this connection.");
        }

        return Reply(requestId, ExecutionReplyResult.Found);
    }

    /// <summary>An unknown download, e.g. one already read to its end, reads as ended.</summary>
    private async Task<ExecutionResponse> ReadAsync(Guid requestId, CancellationToken cancellationToken)
    {
        if (!_downloads.TryGetValue(requestId, out var download))
        {
            return new ExecutionResponse(Reply: null, ExecutionChunk.Encode(requestId, []));
        }

        byte[] data;
        try
        {
            data = await download.ReadChunkAsync(cancellationToken);
        }
        catch
        {
            await CancelAsync(requestId);
            throw;
        }

        if (data.Length == 0)
        {
            await CancelAsync(requestId);
        }

        return new ExecutionResponse(Reply: null, ExecutionChunk.Encode(requestId, data));
    }

    private async Task<ExecutionResponse?> CancelAsync(Guid requestId)
    {
        if (_downloads.TryRemove(requestId, out var download))
        {
            await download.DisposeAsync();
        }

        return null;
    }

    private static ExecutionResponse Reply(Guid requestId, string result, string? detail = null) =>
        new(new ExecutionMessage(ExecutionMessageType.Reply, requestId, Result: result, Detail: detail), Chunk: null);

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var requestId in _downloads.Keys)
        {
            await CancelAsync(requestId);
        }
    }
}
