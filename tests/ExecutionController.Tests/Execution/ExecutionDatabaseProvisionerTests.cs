using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ExecutionController.Tests.Execution;

/// <summary>Tests the DDL sent and the connection string returned, against FakeSystemDatabaseAdmin.</summary>
public class ExecutionDatabaseProvisionerTests
{
    private const string BaseConnectionString = "Host=postgres;Port=5432;Database=CAWSS;Username=postgres;Password=admin1234";

    [Fact]
    public void NamesFor_WorkloadId_DerivesSchemaAndRoleFromItsHexDigits()
    {
        // Arrange
        var workloadId = Guid.NewGuid();

        // Act
        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        // Assert
        Assert.Equal($"execdb_{workloadId:N}", schemaName);
        Assert.Equal($"execdb_user_{workloadId:N}", roleName);
    }

    [Fact]
    public async Task ProvisionAsync_NoConnectionString_ThrowsWithoutTouchingTheDatabase()
    {
        // Arrange
        var admin = new FakeSystemDatabaseAdmin();
        var provisioner = CreateProvisioner(admin, connectionString: string.Empty);

        // Act
        var act = () => provisioner.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Empty(admin.ExecutedSql);
    }

    [Fact]
    public async Task ProvisionAsync_Workload_SendsDdlForASchemaAndARoleScopedToIt()
    {
        // Arrange
        var admin = new FakeSystemDatabaseAdmin();
        var provisioner = CreateProvisioner(admin);
        var workloadId = Guid.NewGuid();
        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        // Act
        await provisioner.ProvisionAsync(workloadId, CancellationToken.None);

        // Assert
        var sql = Assert.Single(admin.ExecutedSql);
        Assert.Contains($"CREATE SCHEMA IF NOT EXISTS \"{schemaName}\"", sql);
        Assert.Contains($"CREATE ROLE \"{roleName}\"", sql);
        Assert.Contains($"GRANT USAGE, CREATE ON SCHEMA \"{schemaName}\" TO \"{roleName}\"", sql);
        Assert.Contains($"ALTER ROLE \"{roleName}\" SET search_path = \"{schemaName}\"", sql);
    }

    [Fact]
    public async Task ProvisionAsync_Workload_ReturnsConnectionStringForItsRoleOnTheSameServer()
    {
        // Arrange
        var provisioner = CreateProvisioner(new FakeSystemDatabaseAdmin());
        var workloadId = Guid.NewGuid();
        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        // Act
        var handle = await provisioner.ProvisionAsync(workloadId, CancellationToken.None);

        // Assert
        var builder = new NpgsqlConnectionStringBuilder(handle.ConnectionString);
        Assert.Equal("postgres", builder.Host);
        Assert.Equal(5432, builder.Port);
        Assert.Equal("CAWSS", builder.Database);
        Assert.Equal(roleName, builder.Username);
        Assert.Equal(schemaName, builder.SearchPath);
        Assert.False(string.IsNullOrEmpty(builder.Password));
    }

    [Fact]
    public async Task ProvisionAsync_Workload_ReturnsLibpqUrlForTheSameRole()
    {
        // Arrange
        var provisioner = CreateProvisioner(new FakeSystemDatabaseAdmin());
        var workloadId = Guid.NewGuid();
        var (_, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        // Act
        var handle = await provisioner.ProvisionAsync(workloadId, CancellationToken.None);

        // Assert
        var password = new NpgsqlConnectionStringBuilder(handle.ConnectionString).Password;
        Assert.Equal($"postgresql://{roleName}:{password}@postgres:5432/CAWSS", handle.Url);
    }

    [Fact]
    public async Task ProvisionAsync_Workload_ReturnsThePasswordSentInTheDdl()
    {
        // Arrange
        var admin = new FakeSystemDatabaseAdmin();
        var provisioner = CreateProvisioner(admin);

        // Act
        var handle = await provisioner.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        var password = new NpgsqlConnectionStringBuilder(handle.ConnectionString).Password!;
        Assert.Contains(password, Assert.Single(admin.ExecutedSql));
    }

    [Fact]
    public async Task ProvisionAsync_SecondWorkload_GetsADifferentPassword()
    {
        // Arrange
        var provisioner = CreateProvisioner(new FakeSystemDatabaseAdmin());
        var first = await provisioner.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        // Act
        var second = await provisioner.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.NotEqual(
            new NpgsqlConnectionStringBuilder(first.ConnectionString).Password,
            new NpgsqlConnectionStringBuilder(second.ConnectionString).Password);
    }

    [Fact]
    public async Task ProvisionAsync_DatabaseCallFails_PropagatesTheException()
    {
        // Arrange
        var admin = new FakeSystemDatabaseAdmin { OnExecute = (_, _) => throw new InvalidOperationException("simulated Postgres failure") };
        var provisioner = CreateProvisioner(admin);

        // Act
        var act = () => provisioner.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    private static ExecutionDatabaseProvisioner CreateProvisioner(FakeSystemDatabaseAdmin admin, string connectionString = BaseConnectionString) =>
        new(admin, connectionString, NullLogger.Instance);
}
