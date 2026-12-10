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

    public static TheoryData<string, string, bool> BusyTables =>
        new()
        {
            { nameof(TrackInsiderHolderListChanges), "InsiderTransaction", true },
            { nameof(TrackInsiderHolderListChanges), "InsiderTransaction", false },
            { nameof(TrackHoldingHolderListChanges), "InstitutionalHolding", true },
            { nameof(TrackHoldingHolderListChanges), "InstitutionalHolding", false },
        };

    [Theory]
    [MemberData(nameof(BusyTables))]
    public async Task ABusyTableMakesTheMigrationGiveUpAfterItsLockTimeout(
        string migrationName,
        string table,
        bool up
    )
    {
        await using var writer = fixture.CreateDbContext();
        await using var write = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlRawAsync(
            $"""LOCK TABLE "{table}" IN ACCESS EXCLUSIVE MODE"""
        );

        // The migrator runs each migration's commands in one transaction, which SET LOCAL lasts for.
        await using var migrator = fixture.CreateDbContext();
        Migration migration = migrationName switch
        {
            nameof(TrackInsiderHolderListChanges) => new TrackInsiderHolderListChanges(),
            _ => new TrackHoldingHolderListChanges(),
        };
        var commands = migrator
            .GetService<IMigrationsSqlGenerator>()
            .Generate(up ? migration.UpOperations : migration.DownOperations);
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
