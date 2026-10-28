using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExecutionController.Logging;

/// <summary>
/// Copies the Execution Controller's own log messages at Information and above to its CouchDB log database,
/// via <see cref="CouchDbLogQueue"/>, so events that are only logged with ILogger are kept there too. A
/// message's WorkloadId parameter, if any, becomes the entry's workloadId.
/// </summary>
public sealed class CouchDbLoggerProvider(CouchDbLogQueue queue, TimeProvider timeProvider) : ILoggerProvider
{
    internal const string NoWorkloadId = "n/a";
    private const string WorkloadIdParameter = "WorkloadId";
    private const string OwnCategoryPrefix = "ExecutionController.";

    // The log repository's own failures would loop back into CouchDB.
    private const string LoggingCategoryPrefix = "ExecutionController.Logging.";

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith(OwnCategoryPrefix, StringComparison.Ordinal)
        && !categoryName.StartsWith(LoggingCategoryPrefix, StringComparison.Ordinal)
            ? new CouchDbLogger(queue, timeProvider)
            : NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class CouchDbLogger(CouchDbLogQueue queue, TimeProvider timeProvider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (exception is not null)
            {
                message += $" ({exception.GetType().Name}: {exception.Message})";
            }

            queue.Enqueue(new LogEntry(
                WorkloadIdOf(state) ?? NoWorkloadId, timeProvider.GetUtcNow(), SeverityOf(logLevel), "execution-controller", message));
        }

        private static string? WorkloadIdOf<TState>(TState state) =>
            state is IEnumerable<KeyValuePair<string, object?>> parameters
                ? parameters.FirstOrDefault(parameter => parameter.Key == WorkloadIdParameter).Value?.ToString()
                : null;

        private static string SeverityOf(LogLevel logLevel) => logLevel switch
        {
            LogLevel.Information => LogSeverity.Info,
            LogLevel.Warning => LogSeverity.Warning,
            _ => LogSeverity.Error,
        };
    }
}
