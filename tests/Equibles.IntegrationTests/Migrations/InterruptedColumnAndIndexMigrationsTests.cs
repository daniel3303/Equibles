using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.Migrations;

/// <summary>
/// Both migrations add a column and then build an index outside the transaction, which commits the
/// column first: stopped during the build, they run again on a table that already has it.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InterruptedColumnAndIndexMigrationsTests(ParadeDbFixture fixture)
{
    [Theory]
    [InlineData(
        "20260805170853_PerListing13FIdentity",
        "20260805182558_AddHoldingValueSourceAndPendingIndex",
        "InstitutionalHolding",
        "ValueSource",
        "CREATE INDEX \"IX_InstitutionalHolding_ValuePending_Pairs\" ON \"InstitutionalHolding\" (\"CommonStockId\")"
    )]
    [InlineData(
        "20261017194651_AddHolderProfiles",
        "20261017205920_AddFinancialFactSource",
        "FinancialFact",
        "Source",
        "CREATE INDEX \"IX_FinancialFact_FilingXbrlFill\" ON \"FinancialFact\" (\"EquityIssuerId\")"
    )]
    public async Task InterruptedDuringTheIndexBuild_AppliesOnRetry(
        string before,
        string migration,
        string table,
        string column,
        string createLeftover
    )
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, before);
        await OutdatedDatabaseFixture.Execute(
            database.ConnectionString,
            $"""
            ALTER TABLE "{table}" ADD "{column}" integer NOT NULL DEFAULT 0;
            {createLeftover};
            UPDATE pg_index SET indisvalid = false
            WHERE indexrelid = to_regclass('{createLeftover.Split(' ')[2]}');
            """
        );

        await database.Context.GetService<IMigrator>().MigrateAsync(migration);

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var invalid = new NpgsqlCommand(
            "SELECT count(*) FROM pg_index WHERE NOT indisvalid",
            connection
        );
        (await invalid.ExecuteScalarAsync()).Should().Be(0L);
        (await database.Context.Database.GetAppliedMigrationsAsync()).Should().Contain(migration);
    }
}
