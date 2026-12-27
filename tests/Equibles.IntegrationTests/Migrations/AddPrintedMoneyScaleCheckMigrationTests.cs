using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddPrintedMoneyScaleCheckMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeMigration = "20261227022451_AddNCenPerShareValues";
    private const string Migration = "20261227063756_AddPrintedMoneyScaleCheck";

    [Fact]
    public async Task UpThenDownThenUp_LeavesOnlyTheNewTable()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, BeforeMigration);
        var migrator = database.Context.GetService<IMigrator>();
        (await TableExists(database)).Should().BeFalse();

        await migrator.MigrateAsync(Migration);
        (await TableExists(database)).Should().BeTrue();

        await migrator.MigrateAsync(BeforeMigration);
        (await TableExists(database)).Should().BeFalse();

        await migrator.MigrateAsync(Migration);
        (await TableExists(database)).Should().BeTrue();
    }

    private static Task<bool> TableExists(IsolatedMigrationDatabase database) =>
        database
            .Context.Database.SqlQuery<bool>(
                $"""SELECT to_regclass('public."PrintedMoneyScaleCheck"') IS NOT NULL AS "Value" """
            )
            .SingleAsync();
}
