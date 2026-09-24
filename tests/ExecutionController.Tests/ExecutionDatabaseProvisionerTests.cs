using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ExecutionController.Tests;

/// <summary>
/// Tests the DDL sent and the connection string returned, against FakeSystemDatabaseAdmin.
/// </summary>
public class ExecutionDatabaseProvisionerTests
{
    private const string BaseConnectionString = "Host=postgres;Port=5432;Database=CAWSS;Username=postgres;Password=admin1234";

    private static ExecutionDatabaseProvisioner CreateSut(FakeSystemDatabaseAdmin admin, string? connectionString = BaseConnectionString) =>
        new(admin, connectionString ?? string.Empty, NullLogger.Instance);

    [Fact]
    public async Task ProvisionAsync_AlsoReturnsALibpqUrl_ForTheSameRoleHostAndDatabase()
    {
        var sut = CreateSut(new FakeSystemDatabaseAdmin());
        var workloadId = Guid.NewGuid();
        var (_, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        var handle = await sut.ProvisionAsync(workloadId, CancellationToken.None);

        var password = new NpgsqlConnectionStringBuilder(handle.ConnectionString).Password;
        Assert.Equal($"postgresql://{roleName}:{password}@postgres:5432/CAWSS", handle.Url);
    }

    [Fact]
    public void NamesFor_DerivesSchemaAndRoleNamesFromTheWorkloadIdsHexDigits()
    {
        var workloadId = Guid.NewGuid();

        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        Assert.Equal($"execdb_{workloadId:N}", schemaName);
        Assert.Equal($"execdb_user_{workloadId:N}", roleName);
    }

    [Fact]
    public async Task ProvisionAsync_WhenConnectionStringNotConfigured_ThrowsWithoutTouchingTheDatabase()
    {
        var admin = new FakeSystemDatabaseAdmin();
        var sut = CreateSut(admin, connectionString: string.Empty);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Empty(admin.ExecutedSql);
    }

    [Fact]
    public async Task ProvisionAsync_SendsDdlThatCreatesASchemaAndARoleScopedToIt()
    {
        var admin = new FakeSystemDatabaseAdmin();
        var sut = CreateSut(admin);
        var workloadId = Guid.NewGuid();
        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        await sut.ProvisionAsync(workloadId, CancellationToken.None);

        var sql = Assert.Single(admin.ExecutedSql);
        Assert.Contains($"CREATE SCHEMA IF NOT EXISTS \"{schemaName}\"", sql);
        Assert.Contains($"CREATE ROLE \"{roleName}\"", sql);
        Assert.Contains($"GRANT USAGE, CREATE ON SCHEMA \"{schemaName}\" TO \"{roleName}\"", sql);
        Assert.Contains($"ALTER ROLE \"{roleName}\" SET search_path = \"{schemaName}\"", sql);
    }

    [Fact]
    public async Task ProvisionAsync_GeneratesADifferentPasswordEachCall()
    {
        var admin = new FakeSystemDatabaseAdmin();
        var sut = CreateSut(admin);

        var first = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);
        var second = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.NotEqual(first.ConnectionString, second.ConnectionString);
    }

    [Fact]
    public async Task ProvisionAsync_ReturnsAConnectionStringForTheWorkloadsOwnRoleAndSchema_KeepingTheSameHostPortDatabase()
    {
        var admin = new FakeSystemDatabaseAdmin();
        var sut = CreateSut(admin);
        var workloadId = Guid.NewGuid();
        var (schemaName, roleName) = ExecutionDatabaseProvisioner.NamesFor(workloadId);

        var handle = await sut.ProvisionAsync(workloadId, CancellationToken.None);

        var builder = new NpgsqlConnectionStringBuilder(handle.ConnectionString);
        Assert.Equal("postgres", builder.Host);
        Assert.Equal(5432, builder.Port);
        Assert.Equal("CAWSS", builder.Database);
        Assert.Equal(roleName, builder.Username);
        Assert.Equal(schemaName, builder.SearchPath);
        Assert.False(string.IsNullOrEmpty(builder.Password));
    }

    [Fact]
    public async Task ProvisionAsync_TheReturnedPasswordMatchesTheOneSentInTheDdl()
    {
        var admin = new FakeSystemDatabaseAdmin();
        var sut = CreateSut(admin);

        var handle = await sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None);

        var password = new NpgsqlConnectionStringBuilder(handle.ConnectionString).Password;
        Assert.False(string.IsNullOrEmpty(password));
        Assert.Contains(password!, Assert.Single(admin.ExecutedSql));
    }

    [Fact]
    public async Task ProvisionAsync_WhenTheDatabaseCallFails_PropagatesTheException()
    {
        var admin = new FakeSystemDatabaseAdmin { OnExecute = (_, _) => throw new InvalidOperationException("simulated Postgres failure") };
        var sut = CreateSut(admin);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ProvisionAsync(Guid.NewGuid(), CancellationToken.None));
    }
}
