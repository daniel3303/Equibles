using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Migrations;

/// <summary>
/// The change log migration installs and drops triggers on tables the holdings worker writes all
/// day. Queued behind a long write, its lock would hold every read of that table behind it, so
/// each direction gives up after its lock timeout and the deploy can be run again.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class TrackHolderListChangesMigrationTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABusyTableMakesTheMigrationGiveUpAfterItsLockTimeout(bool up)
    {
        var migration = new TrackHolderListChanges();
        var sql = (up ? migration.UpOperations : migration.DownOperations)
            .OfType<SqlOperation>()
            .Single()
            .Sql;
        await using var writer = fixture.CreateDbContext();
        await using var write = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlRawAsync(
            """LOCK TABLE "HolderRollup" IN ACCESS EXCLUSIVE MODE"""
        );

        // The migrator runs each migration in its own transaction, which SET LOCAL lasts for.
        await using var migrator = fixture.CreateDbContext();
        await using var migrating = await migrator.Database.BeginTransactionAsync();
        var run = async () => await migrator.Database.ExecuteSqlRawAsync(sql);

        // Without the timeout the wait would last until the command timeout, a different error.
        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
    }
}
