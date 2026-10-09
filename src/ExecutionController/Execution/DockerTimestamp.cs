using System.Globalization;

namespace ExecutionController.Execution;

public static class DockerTimestamp
{
    /// <summary>A timestamp from the Docker API, or null when it's unset (year 1) or unreadable.</summary>
    public static DateTimeOffset? Parse(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) && timestamp.Year > 1
            ? timestamp
            : null;
}
