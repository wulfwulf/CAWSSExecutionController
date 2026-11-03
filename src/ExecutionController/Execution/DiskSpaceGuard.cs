using System.Globalization;
using Microsoft.Extensions.Options;

namespace ExecutionController.Execution;

/// <summary>Why a workload can't start now.</summary>
/// <param name="FreeSpaceUnknown">True when the free space couldn't be read; false when it is too low.</param>
public sealed record DiskSpaceRefusal(bool FreeSpaceUnknown, string Detail);

/// <summary>
/// Refuses new workloads when the file system holding the output volumes runs low (R.5), so one workload's
/// output can't fill the disk the platform runs on (R.2). Running workloads are not affected. A workload
/// only starts when the free space is known: a failed read is retried ReadAttempts times, with a delay
/// doubling from ReadRetryDelayMilliseconds, and then the start is refused too.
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

    /// <returns>Why a workload can't start now, or null if it can.</returns>
    public async Task<DiskSpaceRefusal?> CheckAsync(CancellationToken cancellationToken)
    {
        if (await ReadAvailableBytesAsync(cancellationToken) is not { } availableBytes)
        {
            return new DiskSpaceRefusal(
                FreeSpaceUnknown: true,
                "The free disk space for output volumes couldn't be read, so no workload is started until it can be.");
        }

        var availableGigabytes = availableBytes / BytesPerGigabyte;
        if (availableGigabytes >= _options.MinimumFreeGigabytes)
        {
            return null;
        }

        _logger.LogWarning("Refusing a start: only {AvailableGigabytes:0.0} GB is free at {VolumesPath}, below the {MinimumFreeGigabytes} GB required",
            availableGigabytes, _options.VolumesPath, _options.MinimumFreeGigabytes);
        return new DiskSpaceRefusal(
            FreeSpaceUnknown: false,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Only {availableGigabytes:0.0} GB is free for output volumes; at least {_options.MinimumFreeGigabytes:0.#} GB is required to start a workload."));
    }

    /// <returns>The free bytes at VolumesPath, or null if every attempt to read them failed.</returns>
    private async Task<long?> ReadAvailableBytesAsync(CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, _options.ReadAttempts);
        var retryDelay = TimeSpan.FromMilliseconds(_options.ReadRetryDelayMilliseconds);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return _availableBytes(_options.VolumesPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (attempt == attempts)
                {
                    _logger.LogError(exception, "Could not read the free disk space at {VolumesPath} in {Attempts} attempts; refusing the start",
                        _options.VolumesPath, attempts);
                    return null;
                }

                _logger.LogWarning(exception, "Could not read the free disk space at {VolumesPath} (attempt {Attempt} of {Attempts})",
                    _options.VolumesPath, attempt, attempts);
            }

            await Task.Delay(retryDelay, cancellationToken);
            retryDelay *= 2;
        }
    }
}
