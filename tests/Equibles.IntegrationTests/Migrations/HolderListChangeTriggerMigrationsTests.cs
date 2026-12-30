using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Migrations;

/// <summary>
/// The holder list's change triggers are installed and dropped on tables the importers write all
/// day. Queued behind a long write, the migration's lock would hold every write of that table
/// behind it, so each direction gives up after its lock timeout and the deploy can be run again.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HolderListChangeTriggerMigrationsTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<string, bool> BusyMigrations =>
        new()
        {
            { nameof(TrackInsiderHolderListChanges), true },
            { nameof(TrackInsiderHolderListChanges), false },
            { nameof(TrackHoldingHolderListChanges), true },
            { nameof(TrackHoldingHolderListChanges), false },
            { nameof(TrackQuarterFilersChanges), true },
            { nameof(TrackQuarterFilersChanges), false },
        };

    [Theory]
    [MemberData(nameof(BusyMigrations))]
    public async Task ABusyTableMakesTheMigrationGiveUpAfterItsLockTimeout(
        string migrationName,
        bool up
    )
    {
        (Migration Migration, string LockTable) operation = migrationName switch
        {
            nameof(TrackInsiderHolderListChanges) => (
                new TrackInsiderHolderListChanges(),
                """LOCK TABLE "InsiderTransaction" IN ACCESS EXCLUSIVE MODE"""
            ),
            nameof(TrackHoldingHolderListChanges) => (
                new TrackHoldingHolderListChanges(),
                """LOCK TABLE "InstitutionalHolding" IN ACCESS EXCLUSIVE MODE"""
            ),
            nameof(TrackQuarterFilersChanges) => (
                new TrackQuarterFilersChanges(),
                """LOCK TABLE "InstitutionalFiling" IN ACCESS EXCLUSIVE MODE"""
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(migrationName)),
        };
        await using var writer = fixture.CreateDbContext();
        await using var write = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlRawAsync(operation.LockTable);

        // The migrator runs each migration's commands in one transaction, which SET LOCAL lasts for.
        await using var migrator = fixture.CreateDbContext();
        var commands = migrator
            .GetService<IMigrationsSqlGenerator>()
            .Generate(up ? operation.Migration.UpOperations : operation.Migration.DownOperations);
        await using var migrating = await migrator.Database.BeginTransactionAsync();
        var run = async () =>
        {
            foreach (var command in commands)
                await migrator.Database.ExecuteSqlRawAsync(command.CommandText);
        };

        // Without the timeout the wait would last until the command timeout, a different error.
        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
    }
}
