using ExecutionController.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

public sealed class NpgsqlWorkloadProgressReaderTests
{
    [Fact]
    public void BuildQuery_ReadsTheNewestPercentFromTheWorkloadsOwnSchema()
    {
        var workloadId = Guid.NewGuid();
        var (schemaName, _) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        var sql = NpgsqlWorkloadProgressReader.BuildQuery(schemaName);

        Assert.Equal(
            $"""SELECT percent_complete FROM "{schemaName}".progress ORDER BY updated_at DESC LIMIT 1""", sql);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(42.5, 42.5)]
    [InlineData(130, 100)]
    public void Clamp_KeepsReportedProgressWithin0To100(decimal reported, decimal expected) =>
        Assert.Equal(expected, NpgsqlWorkloadProgressReader.Clamp(reported));

    [Fact]
    public async Task ReadProgressPercentAsync_WhenTheDatabaseIsUnreachable_ReturnsNull_InsteadOfThrowing()
    {
        var sut = new NpgsqlWorkloadProgressReader(
            Options.Create(new ExecutionDatabaseProvisionerOptions
            {
                SystemDatabaseConnectionString = "Host=127.0.0.1;Port=1;Username=x;Password=y;Timeout=1",
            }),
            NullLogger<NpgsqlWorkloadProgressReader>.Instance);

        Assert.Null(await sut.ReadProgressPercentAsync(Guid.NewGuid(), CancellationToken.None));
    }
}
