using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddIdentityEvidenceMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeMigration = "20261220171509_AddClassTitleReadStatus";
    private const string Migration = "20261220194851_AddIdentityEvidence";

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

    [Theory]
    [InlineData(
        """
        INSERT INTO "IdentityCapture" ("Id", "FeedKey", "SubjectKey", "SourceUrl", "RequestedAt", "RequestsSent",
            "CapturedAt", "RecordedAt", "AvailabilityBasis", "ParserVersion", "Outcome", "RowsRead", "RowsUnusable", "RowsKept")
        VALUES (gen_random_uuid(), 'f', 's', 'u', now(), 1, now(), now(), 1, 1, 3, 0, 0, 0)
        """
    )]
    [InlineData(
        """INSERT INTO "IdentityObservation" ("ContentHash", "Standing") VALUES ('h', 1)"""
    )]
    [InlineData(
        """INSERT INTO "IdentityObservationSet" ("SetHash", "ObservationIds", "ObservationCount") VALUES ('h', '{1}', 1)"""
    )]
    public async Task Down_RefusesWhileAnyTableHoldsARow(string insert)
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, Migration);
        await using (var command = database.Context.Database.GetDbConnection().CreateCommand())
        {
            await database.Context.Database.OpenConnectionAsync();
            command.CommandText = insert;
            await command.ExecuteNonQueryAsync();
        }

        var act = () => database.Context.GetService<IMigrator>().MigrateAsync(BeforeMigration);

        (await act.Should().ThrowAsync<PostgresException>())
            .Which.MessageText.Should()
            .Contain("would drop stored identity evidence");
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
