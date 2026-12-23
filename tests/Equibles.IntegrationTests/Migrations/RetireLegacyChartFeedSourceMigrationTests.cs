using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Migrations;

/// <summary>
/// The split trigger reads a changed Source as a revised event and clears its price stamp and
/// share-count verdict. Rewriting the rows still stored under the legacy name must keep both, and
/// afterwards the trigger compares the stored text again. Down recreates the previous release's
/// state (both names compared as one source) for Up to run against.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RetireLegacyChartFeedSourceMigrationTests : ParadeDbMcpTestBase
{
    private static readonly DateTime Applied = new(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc);

    public RetireLegacyChartFeedSourceMigrationTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task RewritingLegacyRows_KeepsTheSplitStampAndVerdict()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CFRT");
        // The listing trigger checks a dividend's currency against its listing's.
        issuer.Presentation.Listing.TradingCurrency = "USD";
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var listingId = issuer.Presentation.EquityListingId;
        var split = new StockSplit
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = listingId,
            PriceSeriesTicker = "CFRT",
            EffectiveDate = new DateOnly(2026, 8, 3),
            Numerator = 4m,
            Denominator = 1m,
            Source = StockSplitSource.ChartFeed,
            PriceAdjustmentAppliedTime = Applied,
            ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
            ShareCountEvidenceAsOf = new DateOnly(2026, 9, 30),
            ShareCountEvidenceTime = Applied,
        };
        var dividend = new CashDividend
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = listingId,
            Currency = "USD",
            ExDate = new DateOnly(2026, 8, 14),
            AmountPerShare = 0.25m,
            Source = CashDividendSource.ChartFeed,
        };
        DbContext.AddRange(split, dividend);
        await DbContext.SaveChangesAsync();
        var migration = new RetireLegacyChartFeedSource();
        // The database is shared, and this migration's trigger predates later releases' columns.
        var currentTrigger = await TriggerDefinition();

        try
        {
            try
            {
                await Run(migration.DownOperations);
                await StoreLegacyName(split.Id, dividend.Id);
                await AssertKept(split.Id);
            }
            finally
            {
                await Run(migration.UpOperations);
            }

            (await StoredSources(split.Id, dividend.Id)).Should().Be(("ChartFeed", "ChartFeed"));
            await AssertKept(split.Id);

            await StoreLegacyName(split.Id, dividend.Id);
            (await Stamps(split.Id)).Should().Be((null, null, null, null));
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(currentTrigger);
        }
    }

    private Task<string> TriggerDefinition() =>
        DbContext
            .Database.SqlQueryRaw<string>(
                """
                SELECT pg_get_functiondef('public."InvalidateRevisedStockSplitAdjustment"'::regproc) AS "Value"
                """
            )
            .SingleAsync();

    private async Task AssertKept(Guid splitId) =>
        (await Stamps(splitId))
            .Should()
            .Be((Applied, "Confirmed", new DateOnly(2026, 9, 30), Applied));

    // Read raw: this release's model refuses the legacy name, which these rows hold mid-test.
    private async Task<(
        DateTime? Applied,
        string Evidence,
        DateOnly? EvidenceAsOf,
        DateTime? EvidenceTime
    )> Stamps(Guid splitId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT \"PriceAdjustmentAppliedTime\", \"ShareCountEvidence\", \"ShareCountEvidenceAsOf\", "
                + "\"ShareCountEvidenceTime\" FROM \"StockSplit\" WHERE \"Id\" = @split",
            connection
        );
        command.Parameters.AddWithValue("split", splitId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (
            reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTime>(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTime>(3)
        );
    }

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        foreach (var command in DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations))
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }

    private async Task StoreLegacyName(Guid splitId, Guid dividendId)
    {
        await DbContext.Database.ExecuteSqlRawAsync(
            "UPDATE \"StockSplit\" SET \"Source\" = 'Yahoo' WHERE \"Id\" = {0}",
            splitId
        );
        await DbContext.Database.ExecuteSqlRawAsync(
            "UPDATE \"CashDividend\" SET \"Source\" = 'Yahoo' WHERE \"Id\" = {0}",
            dividendId
        );
    }

    private async Task<(string Split, string Dividend)> StoredSources(Guid splitId, Guid dividendId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT \"Source\" FROM \"StockSplit\" WHERE \"Id\" = @split), "
                + "(SELECT \"Source\" FROM \"CashDividend\" WHERE \"Id\" = @dividend)",
            connection
        );
        command.Parameters.AddWithValue("split", splitId);
        command.Parameters.AddWithValue("dividend", dividendId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetString(1));
    }
}
