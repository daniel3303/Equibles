using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddFinraDailyListEvidenceMigrationTests(ParadeDbFixture fixture)
{
    [Fact]
    public async Task Migration_AddsAndRestoresNullableMarkerAndEvidenceTables()
    {
        await using var model = fixture.CreateNativeDbContext();
        var migrations = model.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name =>
            name.EndsWith("_AddFinraDailyListEvidence", StringComparison.Ordinal));
        index.Should().BeGreaterThan(0);

        await using var database = await IsolatedMigrationDatabase.Create(fixture, migrations[index - 1]);
        var migrator = database.Context.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[index]);
        (await MarkerExists(database)).Should().BeTrue();
        await migrator.MigrateAsync(migrations[index - 1]);
        (await MarkerExists(database)).Should().BeFalse();
        await migrator.MigrateAsync(migrations[index]);
        (await MarkerExists(database)).Should().BeTrue();

        await database.Context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "FinraDailyListSnapshot"
                ("Id", "ScopeHash", "ThroughDate", "RetrievedAt", "SourceTotal", "ReceivedTotal", "PageManifestJson", "Digest", "State")
            VALUES (gen_random_uuid(), 'synthetic', '2026-03-05', now(), 0, 0, json_build_object()::text, 'synthetic', 1)
            """
        );

        await ((Func<Task>)(() => migrator.MigrateAsync(migrations[index - 1])))
            .Should().ThrowAsync<PostgresException>()
            .WithMessage("*would drop stored FINRA Daily List evidence*");
        (await MarkerExists(database)).Should().BeTrue();
    }

    private static Task<bool> MarkerExists(IsolatedMigrationDatabase database) =>
        database.Context.Database.SqlQuery<bool>(
            $"""
            SELECT EXISTS (
                SELECT FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = 'ShortInterest'
                  AND column_name = 'OtcExtensionId'
                  AND is_nullable = 'YES'
                  AND column_default IS NULL
            ) AS "Value"
            """
        ).SingleAsync();
}
