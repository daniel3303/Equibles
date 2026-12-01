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
/// share-count verdict. Renaming the stored source must keep both, in either direction, while a
/// real revision still clears them. Down recreates the previous release's state (legacy name,
/// plain trigger) for Up to run against.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StoreChartFeedSourceMigrationTests : ParadeDbMcpTestBase
{
    private static readonly DateTime Applied = new(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc);

    public StoreChartFeedSourceMigrationTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task RenamingTheStoredSource_KeepsTheSplitStampAndVerdict()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CFRN");
        // The listing trigger checks a dividend's currency against its listing's.
        issuer.Presentation.Listing.TradingCurrency = "USD";
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var listingId = issuer.Presentation.EquityListingId;
        var split = new StockSplit
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = listingId,
            PriceSeriesTicker = "CFRN",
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
        var migration = new StoreChartFeedSource();

        try
        {
            await Run(migration.DownOperations);
            (await StoredSources(split.Id, dividend.Id)).Should().Be(("Yahoo", "Yahoo"));
            await AssertKept(split.Id);
        }
        finally
        {
            await Run(migration.UpOperations);
        }

        (await StoredSources(split.Id, dividend.Id)).Should().Be(("ChartFeed", "ChartFeed"));
        await AssertKept(split.Id);

        await DbContext.Database.ExecuteSqlRawAsync(
            "UPDATE \"StockSplit\" SET \"Numerator\" = 5 WHERE \"Id\" = {0}",
            split.Id
        );
        var revised = await Split(split.Id);
        revised.PriceAdjustmentAppliedTime.Should().BeNull();
        revised.ShareCountEvidence.Should().BeNull();
        revised.ShareCountEvidenceTime.Should().BeNull();
    }

    private async Task AssertKept(Guid splitId)
    {
        var stored = await Split(splitId);
        stored.PriceAdjustmentAppliedTime.Should().Be(Applied);
        stored.ShareCountEvidence.Should().Be(StockSplitShareCountEvidence.Confirmed);
        stored.ShareCountEvidenceAsOf.Should().Be(new DateOnly(2026, 9, 30));
        stored.ShareCountEvidenceTime.Should().Be(Applied);
    }

    private async Task<StockSplit> Split(Guid id)
    {
        DbContext.ChangeTracker.Clear();
        return await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync(row => row.Id == id);
    }

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        foreach (var command in DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations))
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }

    // The raw text, which the converter would map back to the same member under either name.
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
