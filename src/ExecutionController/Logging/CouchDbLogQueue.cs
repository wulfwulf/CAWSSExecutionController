using System.Threading.Channels;

namespace ExecutionController.Logging;

/// <summary>Log entries waiting for <see cref="CouchDbLogWriter"/>. Bounded, so an unreachable CouchDB can't
/// exhaust memory: when full, the oldest entry is dropped.</summary>
public sealed class CouchDbLogQueue
{
    internal const int Capacity = 10_000;

    private readonly Channel<LogEntry> _channel = Channel.CreateBounded<LogEntry>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public ChannelReader<LogEntry> Reader => _channel.Reader;

    public void Enqueue(LogEntry entry) => _channel.Writer.TryWrite(entry);
}
