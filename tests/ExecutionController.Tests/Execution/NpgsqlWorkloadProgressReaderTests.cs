using ExecutionController.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Execution;

public sealed class NpgsqlWorkloadProgressReaderTests
{
    [Fact]
    public void BuildQuery_SchemaName_ReadsTheNewestPercentFromThatSchema()
    {
        // Arrange
        var (schemaName, _) = ExecutionDatabaseProvisioner.NamesFor(Guid.NewGuid());

        // Act
        var sql = NpgsqlWorkloadProgressReader.BuildQuery(schemaName);

        // Assert
        Assert.Equal($"""SELECT percent_complete FROM "{schemaName}".progress ORDER BY updated_at DESC LIMIT 1""", sql);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(42.5, 42.5)]
    [InlineData(130, 100)]
    public void Clamp_ReportedProgress_KeepsItWithin0To100(decimal reported, decimal expected)
    {
        // Arrange
        var progress = reported;

        // Act
        var clamped = NpgsqlWorkloadProgressReader.Clamp(progress);

        // Assert
        Assert.Equal(expected, clamped);
    }

    [Fact]
    public async Task ReadProgressPercentAsync_DatabaseUnreachable_ReturnsNull()
    {
        // Arrange
        var reader = new NpgsqlWorkloadProgressReader(
            Options.Create(new ExecutionDatabaseProvisionerOptions
            {
                SystemDatabaseConnectionString = "Host=127.0.0.1;Port=1;Username=x;Password=y;Timeout=1",
            }),
            NullLogger<NpgsqlWorkloadProgressReader>.Instance);

        // Act
        var progress = await reader.ReadProgressPercentAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(progress);
    }
}
