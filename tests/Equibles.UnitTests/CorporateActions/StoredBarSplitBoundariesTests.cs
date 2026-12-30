using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

public class StoredBarSplitBoundariesTests
{
    private const string Ticker = "TEST";
    private static readonly DateOnly Day = new(2026, 3, 24);

    private static readonly EquityListing Us = Listing("US", Ticker);
    private static readonly EquityListing Tokyo = Listing("JP", "1234");

    private static EquityListing Listing(string country, string ticker) =>
        new()
        {
            Id = Guid.NewGuid(),
            MarketCountryCode = country,
            Ticker = ticker,
        };

    private static StockSplit Split(
        EquityListing listing,
        DateOnly? day = null,
        bool applied = false,
        bool continuous = false,
        decimal numerator = 1m,
        decimal denominator = 20m
    )
    {
        var effective = day ?? Day;
        return new StockSplit
        {
            EquityListingId = listing?.Id,
            Listing = listing,
            PriceSeriesTicker = listing?.Ticker,
            EffectiveDate = effective,
            Numerator = numerator,
            Denominator = denominator,
            PriceAdjustmentAppliedTime = applied
                ? effective.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
                : null,
            PriceHistoryEvidence = continuous ? StockSplitPriceHistoryEvidence.Continuous : null,
            PriceHistoryEvidenceFrom = continuous ? effective.AddYears(-1) : null,
        };
    }

    private static List<DateOnly> UsDays(params StockSplit[] splits) =>
        StoredBarSplitBoundaries.ForUsSeries(splits, Us.Id, [Ticker]);

    [Fact]
    public void UsSeries_AppliedSplit_IsNoBoundary()
    {
        UsDays(Split(Us, applied: true)).Should().BeEmpty();
    }

    // The verdict rests on closes alone, so the volumes of the two sides are still not known to count the same shares.
    [Fact]
    public void ASplitOnlyItsClosesAreJudgedToRunThrough_StaysABoundary()
    {
        UsDays(Split(Us, continuous: true)).Should().Equal(Day);
        StoredBarSplitBoundaries
            .ForVenue([Split(Tokyo, applied: true, continuous: true)], Tokyo.Id)
            .Should()
            .Equal(Day);
    }

    [Fact]
    public void UsSeries_AppliedSplitWithAnImmaterialRatio_StaysABoundary()
    {
        UsDays(Split(Us, applied: true, numerator: 3m, denominator: 2m)).Should().Equal(Day);
    }

    [Fact]
    public void ASplitOfNoKnownListing_BoundsEverySeriesAndOneOfAnotherListingBoundsNone()
    {
        var other = Split(Listing("US", "OTHR"));
        StockSplit[] splits = [other, Split(null, Day.AddDays(3))];

        UsDays(splits).Should().Equal(Day.AddDays(3));
        StoredBarSplitBoundaries.ForVenue(splits, Tokyo.Id).Should().Equal(Day.AddDays(3));
    }

    [Fact]
    public void TwoSplitsOnOneDay_LeaveOneDayAndEveryAppliedSplitUnproven()
    {
        UsDays(
                Split(Us, applied: true),
                Split(Us, applied: true, denominator: 25m),
                Split(Us, Day.AddYears(-1), applied: true)
            )
            .Should()
            .Equal(Day.AddYears(-1), Day);
    }

    [Fact]
    public void NoSplits_NoBoundaries()
    {
        UsDays(null).Should().BeEmpty();
        StoredBarSplitBoundaries.ForVenue([], Tokyo.Id).Should().BeEmpty();
    }

    // The read resolved another ticker than the one stored by the time the splits were loaded.
    [Fact]
    public void UsSeries_RenamedListing_KeepsItsOwnSplitsAndTheirCertificate()
    {
        StockSplit[] splits = [Split(Us), Split(Us, Day.AddYears(-1), applied: true)];

        StoredBarSplitBoundaries.ForUsSeries(splits, Us.Id, ["OLDT"]).Should().Equal(Day);
    }

    [Fact]
    public void UsSeries_AnotherListingUnderTheSameTicker_NeitherBoundsNorUnsettlesTheCertificate()
    {
        var reused = Listing("US", Ticker);

        UsDays(Split(Us, applied: true), Split(reused, Day.AddDays(1))).Should().BeEmpty();
    }

    // The issuer has two series, so a record that names only a ticker is placed by it, under any spelling known.
    [Fact]
    public void UsSeries_SplitWithoutAListing_BoundsUnderEachOfItsTickersAndNoOther()
    {
        StockSplit Labelled(string ticker, DateOnly day)
        {
            var split = Split(null, day);
            split.PriceSeriesTicker = ticker;
            return split;
        }

        StoredBarSplitBoundaries
            .ForUsSeries(
                [
                    Labelled("OLDT", Day),
                    Labelled("test", Day.AddDays(1)),
                    Labelled("SIBL", Day.AddDays(2)),
                ],
                Us.Id,
                ["OLDT", Ticker]
            )
            .Should()
            .Equal(Day, Day.AddDays(1));
    }
}
