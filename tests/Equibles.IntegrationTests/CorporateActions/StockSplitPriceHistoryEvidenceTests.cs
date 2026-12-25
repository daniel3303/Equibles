using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CorporateActions;

/// <summary>
/// When the database itself takes a split's price-history evidence away. The changes are plain SQL, so
/// nothing but the triggers can have cleared it.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockSplitPriceHistoryEvidenceTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Ticker = "JUDGED";

    private static readonly DateOnly From = new(2023, 6, 1);
    private static readonly DateOnly To = new(2026, 12, 1);

    [Theory]
    [InlineData("\"Numerator\" = 3")]
    [InlineData("\"EffectiveDate\" = DATE '2025-03-04'")]
    [InlineData("\"PriceAdjustmentAppliedTime\" = NULL")]
    public async Task RevisedSplitOrWithdrawnAdjustment_LosesItsEvidence(string change)
    {
        var judged = await Judged();

        await Change(judged, change);

        await Expect(judged, cleared: true);
    }

    [Theory]
    [InlineData("\"PriceAdjustmentAppliedTime\" = now()")]
    [InlineData("\"ShareCountEvidenceTime\" = now()")]
    [InlineData("\"Numerator\" = \"Numerator\"")]
    public async Task UpdateThatRevisesNothing_KeepsTheEvidence(string change)
    {
        var judged = await Judged();

        await Change(judged, change);

        await Expect(judged, cleared: false);
    }

    [Theory]
    [InlineData("2023-05-31", false)]
    [InlineData("2023-06-01", true)]
    [InlineData("2026-12-01", true)]
    [InlineData("2026-12-02", false)]
    public async Task SplitRecordedLater_ClearsTheEvidenceOnlyInsideItsDays(
        string day,
        bool cleared
    )
    {
        var judged = await Judged();

        DbContext.Add(Split(judged.EquityIssuerId, judged.EquityListingId, Ticker, day));
        await DbContext.SaveChangesAsync();

        await Expect(judged, cleared);
    }

    [Theory]
    [InlineData("2024-02-01", "UPDATE \"StockSplit\" SET \"Denominator\" = 7 WHERE \"Id\" = {0}")]
    [InlineData("2024-02-01", "DELETE FROM \"StockSplit\" WHERE \"Id\" = {0}")]
    [InlineData(
        "2024-02-01",
        "UPDATE \"StockSplit\" SET \"EffectiveDate\" = DATE '2022-02-01' WHERE \"Id\" = {0}"
    )]
    [InlineData(
        "2022-02-01",
        "UPDATE \"StockSplit\" SET \"EffectiveDate\" = DATE '2024-02-01' WHERE \"Id\" = {0}"
    )]
    public async Task OtherSplitRevisedInsideTheDays_ClearsTheEvidence(string day, string sql)
    {
        var judged = await Judged(day);
        var other = await DbContext.Set<StockSplit>().SingleAsync(row => row.Id != judged.Id);

        await DbContext.Database.ExecuteSqlRawAsync(sql, other.Id);

        await Expect(judged, cleared: true);
    }

    [Fact]
    public async Task SplitOfAnotherListing_KeepsTheEvidence()
    {
        var judged = await Judged();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OTHER");
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        DbContext.Add(Split(issuer.Id, issuer.Presentation.EquityListingId, "OTHER", "2024-02-01"));
        await DbContext.SaveChangesAsync();

        await Expect(judged, cleared: false);
    }

    // A judged split and, before it was judged, another one of its listing.
    private async Task<StockSplit> Judged(string otherDay = null)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: Ticker);
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var listingId = issuer.Presentation.EquityListingId;
        if (otherDay != null)
        {
            DbContext.Add(Split(issuer.Id, listingId, Ticker, otherDay));
            await DbContext.SaveChangesAsync();
        }

        var judged = Split(issuer.Id, listingId, Ticker, "2025-03-03");
        judged.PriceAdjustmentAppliedTime = new DateTime(2025, 3, 5, 8, 0, 0, DateTimeKind.Utc);
        judged.PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous;
        judged.PriceHistoryEvidenceFrom = From;
        judged.PriceHistoryEvidenceTo = To;
        judged.PriceHistoryEvidenceTime = new DateTime(2026, 12, 8, 6, 0, 0, DateTimeKind.Utc);
        DbContext.Add(judged);
        await DbContext.SaveChangesAsync();
        return judged;
    }

    private Task Change(StockSplit split, string change) =>
        DbContext.Database.ExecuteSqlRawAsync(
            $"UPDATE \"StockSplit\" SET {change} WHERE \"Id\" = {{0}}",
            split.Id
        );

    private async Task Expect(StockSplit split, bool cleared)
    {
        await using var db = Fixture.CreateNativeDbContext();
        var stored = await db.Set<StockSplit>().SingleAsync(row => row.Id == split.Id);
        StockSplitPriceHistoryEvidence? evidence = cleared ? null : split.PriceHistoryEvidence;
        DateOnly? from = cleared ? null : From;
        DateOnly? to = cleared ? null : To;
        DateTime? time = cleared ? null : split.PriceHistoryEvidenceTime;

        stored.PriceHistoryEvidence.Should().Be(evidence);
        stored.PriceHistoryEvidenceFrom.Should().Be(from);
        stored.PriceHistoryEvidenceTo.Should().Be(to);
        stored.PriceHistoryEvidenceTime.Should().Be(time);
    }

    private static StockSplit Split(Guid issuerId, Guid? listingId, string ticker, string day) =>
        new()
        {
            EquityIssuerId = issuerId,
            EquityListingId = listingId,
            PriceSeriesTicker = ticker,
            EffectiveDate = DateOnly.Parse(day),
            Numerator = 2m,
            Denominator = 1m,
            Source = StockSplitSource.ChartFeed,
        };
}
