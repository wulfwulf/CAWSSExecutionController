using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>
/// Refuses new workloads when the file system holding the output volumes runs low, so one workload's
/// output can't fill the disk the platform runs on (R.2). Running workloads are not affected.
/// </summary>
public sealed class DiskSpaceGuard
{
    private const double BytesPerGigabyte = 1024d * 1024 * 1024;

    private readonly DiskSpaceGuardOptions _options;
    private readonly ILogger<DiskSpaceGuard> _logger;
    private readonly Func<string, long> _availableBytes;

    public DiskSpaceGuard(IOptions<DiskSpaceGuardOptions> options, ILogger<DiskSpaceGuard> logger)
        : this(options, logger, path => new DriveInfo(path).AvailableFreeSpace)
    {
    }

    internal DiskSpaceGuard(IOptions<DiskSpaceGuardOptions> options, ILogger<DiskSpaceGuard> logger, Func<string, long> availableBytes)
    {
        _options = options.Value;
        _logger = logger;
        _availableBytes = availableBytes;
    }

    /// <summary>Why a workload can't start now, or null if it can. If the free space can't be read, the
    /// start is allowed and the error logged, so a misconfigured path doesn't stop every workload.</summary>
    public string? RefusalReason()
    {
        long availableBytes;
        try
        {
            availableBytes = _availableBytes(_options.VolumesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogError(ex, "Could not read the free disk space at {VolumesPath}; allowing the start", _options.VolumesPath);
            return null;
        }

        var availableGigabytes = availableBytes / BytesPerGigabyte;
        return availableGigabytes < _options.MinimumFreeGigabytes
            ? $"Only {availableGigabytes:0.0} GB is free for output volumes; at least {_options.MinimumFreeGigabytes:0.#} GB is required to start a workload."
            : null;
    }
}
