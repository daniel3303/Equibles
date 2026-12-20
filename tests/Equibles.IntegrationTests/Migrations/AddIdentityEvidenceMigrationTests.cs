using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddIdentityEvidenceMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeMigration = "20261219145738_AddSecArchiveDocument";
    private const string Migration = "20261220161712_AddIdentityEvidence";

    [Fact]
    public async Task UpThenDown_GuardsEveryTableAndLeavesNothingBehind()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, BeforeMigration);
        var migrator = database.Context.GetService<IMigrator>();

        await migrator.MigrateAsync(Migration);
        (await GuardedTables(database))
            .Should()
            .Equal("IdentityCapture", "IdentityObservation", "IdentityObservationSet");

        await migrator.MigrateAsync(BeforeMigration);
        (await GuardedTables(database)).Should().BeEmpty();
        (
            await database
                .Context.Database.SqlQuery<int>(
                    $"""SELECT count(*)::int AS "Value" FROM pg_proc WHERE proname = 'identity_evidence_append_only'"""
                )
                .SingleAsync()
        )
            .Should()
            .Be(0);

        await migrator.MigrateAsync(Migration);
        (await GuardedTables(database)).Should().HaveCount(3);
    }

    private static Task<List<string>> GuardedTables(IsolatedMigrationDatabase database) =>
        database
            .Context.Database.SqlQuery<string>(
                $"""
                SELECT c.relname::text AS "Value"
                FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid
                WHERE t.tgname LIKE 'TR_Identity%_AppendOnly' AND t.tgenabled = 'O'
                ORDER BY 1
                """
            )
            .ToListAsync();
}
