using System.Buffers;
using System.IO.Pipelines;
using Contracts;
using ExecutionController.Execution;

namespace ExecutionController.Transport;

/// <summary>
/// A workload's output or logs being sent to the Backend API one chunk per "read" request. The writer runs in
/// the background into a pipe, which holds it back once 64 KB are unread, so content is never buffered whole.
/// </summary>
public sealed class WorkloadDownload : IAsyncDisposable
{
    private readonly Pipe _pipe = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _writing;

    public WorkloadDownload(ContentWriter writer) => _writing = Task.Run(() => WriteAsync(writer));

    /// <returns>Up to <see cref="ExecutionChunk.MaxDataLength"/> bytes; none once everything was read.</returns>
    /// <exception cref="Exception">Whatever made the writer fail.</exception>
    public async Task<byte[]> ReadChunkAsync(CancellationToken cancellationToken)
    {
        var result = await _pipe.Reader.ReadAsync(cancellationToken);
        var length = (int)Math.Min(result.Buffer.Length, ExecutionChunk.MaxDataLength);
        var data = result.Buffer.Slice(0, length).ToArray();
        _pipe.Reader.AdvanceTo(result.Buffer.GetPosition(length));
        return data;
    }

    private async Task WriteAsync(ContentWriter writer)
    {
        try
        {
            await writer(_pipe.Writer.AsStream(leaveOpen: true), _cancellation.Token);
            await _pipe.Writer.CompleteAsync();
        }
        catch (Exception exception)
        {
            await _pipe.Writer.CompleteAsync(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync();
        await _pipe.Reader.CompleteAsync();
        await _writing;
        _cancellation.Dispose();
    }
}
