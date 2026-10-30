using ExecutionController.Logging;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Logging;

public class LogRetentionTests
{
    private const int RetentionDays = 30;
    private const int SweepIntervalHours = 6;
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExecuteAsync_Started_DeletesEntriesOlderThanTheRetention()
    {
        // Arrange
        var logRepository = new FakeLogRepository();
        using var retention = CreateRetention(logRepository, new ManualTimeProvider(Now));

        // Act
        await retention.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => !logRepository.DeleteCutoffs.IsEmpty);
        await retention.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal([Now.AddDays(-RetentionDays)], logRepository.DeleteCutoffs);
    }

    [Fact]
    public async Task ExecuteAsync_SweepIntervalPasses_DeletesAgain()
    {
        // Arrange
        var logRepository = new FakeLogRepository();
        var clock = new ManualTimeProvider(Now);
        using var retention = CreateRetention(logRepository, clock);
        await retention.StartAsync(CancellationToken.None);
        // The sweep's delay must be waiting before the clock moves, or it would start after the advance.
        await WaitUntilAsync(() => logRepository.DeleteCutoffs.Count == 1 && clock.PendingTimerCount == 1);

        // Act
        clock.Advance(TimeSpan.FromHours(SweepIntervalHours));
        await WaitUntilAsync(() => logRepository.DeleteCutoffs.Count == 2);
        await retention.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(Now.AddHours(SweepIntervalHours).AddDays(-RetentionDays), logRepository.DeleteCutoffs.Last());
    }

    private static LogRetention CreateRetention(FakeLogRepository logRepository, ManualTimeProvider clock) =>
        new(logRepository,
            Options.Create(new LogRetentionOptions { RetentionDays = RetentionDays, SweepIntervalHours = SweepIntervalHours }),
            clock,
            NullLogger<LogRetention>.Instance);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
