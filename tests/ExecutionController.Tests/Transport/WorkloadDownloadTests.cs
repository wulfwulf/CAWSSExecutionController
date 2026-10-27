using Contracts;
using ExecutionController.Transport;

namespace ExecutionController.Tests.Transport;

public sealed class WorkloadDownloadTests
{
    [Fact]
    public async Task ReadChunkAsync_ContentLargerThanAChunk_SplitsItIntoChunksOfAtMostTheMaximum()
    {
        // Arrange
        var content = new byte[ExecutionChunk.MaxDataLength + 10];
        Random.Shared.NextBytes(content);
        await using var download = new WorkloadDownload((destination, cancellationToken) => destination.WriteAsync(content, cancellationToken).AsTask());

        // Act
        var chunks = new[]
        {
            await download.ReadChunkAsync(CancellationToken.None),
            await download.ReadChunkAsync(CancellationToken.None),
            await download.ReadChunkAsync(CancellationToken.None),
        };

        // Assert
        Assert.Equal([ExecutionChunk.MaxDataLength, 10, 0], chunks.Select(chunk => chunk.Length));
        Assert.Equal(content, chunks[0].Concat(chunks[1]));
    }

    [Fact]
    public async Task ReadChunkAsync_WriterFails_ThrowsItsException()
    {
        // Arrange
        await using var download = new WorkloadDownload((_, _) => throw new IOException("volume unreadable"));

        // Act
        var act = () => download.ReadChunkAsync(CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<IOException>(act);
    }

    /// <summary>A writer held back because nothing reads is released, so disposing doesn't hang.</summary>
    [Fact]
    public async Task DisposeAsync_WriterWaitingForTheReader_Completes()
    {
        // Arrange
        var content = new byte[4 * ExecutionChunk.MaxDataLength];
        var download = new WorkloadDownload((destination, cancellationToken) => destination.WriteAsync(content, cancellationToken).AsTask());
        await Task.Delay(50);

        // Act
        var dispose = download.DisposeAsync().AsTask();

        // Assert
        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))));
    }
}
