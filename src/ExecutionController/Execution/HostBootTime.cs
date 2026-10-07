namespace ExecutionController.Execution;

/// <summary>
/// When the Docker host last booted, from the <c>btime</c> line of <c>/proc/stat</c>. /proc/stat isn't
/// namespaced, so inside this service's container it still describes the host.
/// </summary>
public sealed class HostBootTime
{
    private const string BootTimePrefix = "btime ";

    private readonly Func<IEnumerable<string>> _readProcStatLines;

    public HostBootTime()
        : this(() => File.ReadLines("/proc/stat"))
    {
    }

    internal HostBootTime(Func<IEnumerable<string>> readProcStatLines) => _readProcStatLines = readProcStatLines;

    /// <returns>The host's boot time, or null if it can't be read.</returns>
    public DateTimeOffset? ReadUtc()
    {
        try
        {
            var line = _readProcStatLines().FirstOrDefault(candidate => candidate.StartsWith(BootTimePrefix, StringComparison.Ordinal));
            return long.TryParse(line?[BootTimePrefix.Length..].Trim(), out var secondsSinceEpoch)
                ? DateTimeOffset.FromUnixTimeSeconds(secondsSinceEpoch)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
