using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

public class CertifiedSplitBasisTests
{
    private const string Ticker = "TEST";
    private static readonly Guid ListingId = Guid.NewGuid();
    private static readonly DateOnly Start = new(2021, 12, 23);
    private static readonly DateOnly End = new(2026, 12, 23);
    private static readonly DateOnly Older = new(2023, 6, 1);
    private static readonly DateOnly Newer = new(2025, 3, 3);

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 10)]
    [InlineData(21, 20)]
    public void WindowOnEvidence_ContinuousSplit_IsCrossedWhateverItsRatioOrCountry(
        int numerator,
        int denominator
    )
    {
        var split = Split(Newer, from: Start);
        split.Numerator = numerator;
        split.Denominator = denominator;

        var window = Window(split);

        window.Start.Should().Be(Start);
        window.IsSplitLimited.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StockSplitPriceHistoryEvidence.Contradicted)]
    [InlineData(StockSplitPriceHistoryEvidence.Unproven)]
    public void WindowOnEvidence_AnyOtherVerdict_StartsAtTheSplit(
        StockSplitPriceHistoryEvidence? evidence
    )
    {
        var split = Split(Newer, from: Start);
        split.PriceHistoryEvidence = evidence;

        var window = Window(split);

        window.Start.Should().Be(Newer);
        window.SplitBoundaryDate.Should().Be(Newer);
    }

    [Fact]
    public void WindowOnEvidence_EvidenceBeginsAfterTheRequestedDay_StartsWhereItBegins()
    {
        var firstCovered = new DateOnly(2024, 1, 2);

        var window = Window(Split(Newer, from: firstCovered));

        window.Start.Should().Be(firstCovered);
        window.SplitBoundaryDate.Should().Be(Newer);
    }

    [Fact]
    public void WindowOnEvidence_EverySplitContinuous_CrossesThemAll()
    {
        var window = Window(Split(Older, from: Start), Split(Newer, from: Older));

        window.Start.Should().Be(Start);
        window.IsSplitLimited.Should().BeFalse();
    }

    [Fact]
    public void WindowOnEvidence_OlderSplitUnproven_StartsAtTheOlderSplit()
    {
        var older = Split(Older, from: Start);
        older.PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Unproven;

        var window = Window(older, Split(Newer, from: Older));

        window.Start.Should().Be(Older);
        window.SplitBoundaryDate.Should().Be(Older);
    }

    [Fact]
    public void WindowOnEvidence_EvidenceStopsShortOfTheSplitBefore_StartsWhereItBegins()
    {
        var firstCovered = Older.AddMonths(4);

        var window = Window(Split(Older, from: Start), Split(Newer, from: firstCovered));

        window.Start.Should().Be(firstCovered);
        window.SplitBoundaryDate.Should().Be(Newer);
    }

    // The second record names no listing, so nothing says which of the two ratios the closes follow.
    [Fact]
    public void WindowOnEvidence_TwoRecordsOnOneDay_StartsAtThatDay()
    {
        var unattributed = new StockSplit { EffectiveDate = Newer };

        var window = Window(Split(Newer, from: Start), unattributed);

        window.Start.Should().Be(Newer);
        window.SplitBoundaryDate.Should().Be(Newer);
    }

    [Fact]
    public void WindowOnEvidence_EvidenceOfAnotherListing_StartsAtTheSplit()
    {
        var split = Split(Newer, from: Start);
        split.EquityListingId = Guid.NewGuid();

        Window(split).Start.Should().Be(Newer);
    }

    [Fact]
    public void WindowOnEvidence_SplitTheReaderAlreadyCrosses_NeedsNoEvidence()
    {
        var crossed = new StockSplit { EquityListingId = ListingId, EffectiveDate = Older };
        var continuous = Split(Newer, from: Older);

        var window = CertifiedSplitBasis.WindowOnEvidence(
            Start,
            End,
            [crossed, continuous],
            [continuous],
            ListingId
        );

        window.Start.Should().Be(Start);
        window.IsSplitLimited.Should().BeFalse();
    }

    [Fact]
    public void ChartWindow_EvidenceCoversPartOfTheWay_StartsAtTheSplit()
    {
        var window = CertifiedSplitBasis.ChartWindow(
            Start,
            End,
            [Listed(Split(Newer, from: Newer.AddMonths(-6)))],
            Ticker
        );

        window.Start.Should().Be(Newer);
        window.SplitBoundaryDate.Should().Be(Newer);
    }

    [Fact]
    public void ChartWindow_OlderSplitUnproven_CrossesOnlyTheNewerOne()
    {
        var older = Listed(Split(Older, from: Start));
        older.PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Unproven;

        var window = CertifiedSplitBasis.ChartWindow(
            Start,
            End,
            [older, Listed(Split(Newer, from: Older))],
            Ticker
        );

        window.Start.Should().Be(Older);
        window.SplitBoundaryDate.Should().Be(Older);
    }

    // The stamp of a small ratio says nothing about the closes, which a chart shows and a single figure hides.
    [Theory]
    [InlineData(null, true)]
    [InlineData(StockSplitPriceHistoryEvidence.Continuous, false)]
    public void RangeWindow_SmallRatioStampedRestated_NeedsEvidenceWhereAChartDoesNot(
        StockSplitPriceHistoryEvidence? evidence,
        bool splitLimited
    )
    {
        var split = Listed(Split(Newer, from: Start));
        split.Numerator = 3m;
        split.Denominator = 2m;
        split.PriceAdjustmentAppliedTime = Newer.AddDays(2).ToDateTime(TimeOnly.MinValue);
        split.PriceHistoryEvidence = evidence;

        var range = CertifiedSplitBasis.RangeWindow(Start, End, [split], Ticker);
        var chart = CertifiedSplitBasis.ChartWindow(Start, End, [split], Ticker);

        range.IsSplitLimited.Should().Be(splitLimited);
        chart.IsSplitLimited.Should().BeFalse();
    }

    // Two listings under one symbol leave open whose closes the figure reads.
    [Fact]
    public void ChartWindow_SplitsOfTwoListingsOfTheSymbol_StartsAtTheNewestSplit()
    {
        var other = Listed(Split(Newer, from: Older));
        other.EquityListingId = Guid.NewGuid();

        var window = CertifiedSplitBasis.ChartWindow(
            Start,
            End,
            [Listed(Split(Older, from: Start)), other],
            Ticker
        );

        window.Start.Should().Be(Newer);
    }

    // Judged closes carry a history over a split only where the judgments themselves were checked.
    [Theory]
    [InlineData("JP", false)]
    [InlineData("CA", false)]
    [InlineData("KR", true)]
    [InlineData("US", true)]
    [InlineData(null, true)]
    public void VenueWindow_ContinuousSplit_IsCrossedOnlyInACheckedMarket(
        string country,
        bool splitLimited
    )
    {
        var window = VenueWindow(country, Split(Newer, from: Start));

        window.IsSplitLimited.Should().Be(splitLimited);
        window.Start.Should().Be(splitLimited ? Newer : Start);
    }

    // The worker's mark opens a US chart; nobody checks it against the closes on another exchange.
    [Fact]
    public void VenueWindow_SplitMarkedRestatedWithoutEvidence_StartsAtTheSplit()
    {
        var split = Split(Newer, from: Start);
        split.PriceAdjustmentAppliedTime = Newer.AddDays(2).ToDateTime(TimeOnly.MinValue);
        split.PriceHistoryEvidence = null;

        VenueWindow("JP", split).Start.Should().Be(Newer);
    }

    [Fact]
    public void VenueWindow_EvidenceCoversPartOfTheWay_StartsThereUnlessTheReaderNamesTheSplit()
    {
        var firstCovered = new DateOnly(2024, 1, 2);

        var window = VenueWindow("CA", Split(Newer, from: firstCovered));

        window.Start.Should().Be(firstCovered);
        window.SplitBoundaryDate.Should().Be(Newer);
        window.FromSplit().Start.Should().Be(Newer);
        window.FromSplit().SplitBoundaryDate.Should().Be(Newer);
    }

    // A split of the company recorded without a listing may be this line's own.
    [Fact]
    public void VenueWindow_LaterSplitWithoutAListing_StartsAtThatSplit()
    {
        var unattributed = new StockSplit { EffectiveDate = Newer.AddMonths(3) };

        VenueWindow("JP", Split(Newer, from: Start), unattributed)
            .Start.Should()
            .Be(unattributed.EffectiveDate);
    }

    [Fact]
    public void UnconfirmedRestatements_NamesEachSplitWithoutAProvenYearBeforeIt()
    {
        var proven = Listed(Split(Older, from: Start));
        var halfAYear = Listed(Split(Newer, from: Newer.AddMonths(-6)));
        var unjudged = Listed(Split(Newer.AddYears(1), from: Newer));
        unjudged.PriceHistoryEvidence = null;

        CertifiedSplitBasis
            .UnconfirmedRestatements([proven, halfAYear, unjudged], Ticker)
            .Should()
            .Equal(halfAYear, unjudged);
    }

    [Fact]
    public void UnconfirmedRestatements_ProvenSplitSoonAfterAnUnprovenOne_NamesOnlyTheUnproven()
    {
        var earlier = Newer.AddMonths(-3);
        var unproven = Listed(Split(earlier, from: Start));
        unproven.PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Unproven;

        CertifiedSplitBasis
            .UnconfirmedRestatements([unproven, Listed(Split(Newer, from: earlier))], Ticker)
            .Should()
            .Equal(unproven);
    }

    // A split list never calls a split unconfirmed that the same listing's price history runs through.
    [Theory]
    [InlineData("JP", 0)]
    [InlineData("KR", 1)]
    public void UnconfirmedRestatements_VenueListing_FollowsItsPriceHistory(
        string country,
        int unconfirmed
    )
    {
        var split = Listed(Split(Newer, from: Start), country);

        CertifiedSplitBasis
            .UnconfirmedRestatements([split], Ticker)
            .Should()
            .HaveCount(unconfirmed);
    }

    private static ComparablePriceWindow Window(params StockSplit[] splits) =>
        CertifiedSplitBasis.WindowOnEvidence(Start, End, splits, splits, ListingId);

    private static ComparablePriceWindow VenueWindow(string country, params StockSplit[] splits) =>
        CertifiedSplitBasis.VenueWindow(
            Start,
            End,
            splits,
            new EquityListing { Id = ListingId, MarketCountryCode = country }
        );

    private static StockSplit Split(DateOnly date, DateOnly from) =>
        new()
        {
            EquityListingId = ListingId,
            EffectiveDate = date,
            Numerator = 2m,
            Denominator = 1m,
            PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous,
            PriceHistoryEvidenceFrom = from,
            PriceHistoryEvidenceTo = End.AddDays(-7),
            PriceHistoryEvidenceTime = DateTime.UtcNow,
        };

    private static StockSplit Listed(StockSplit split, string country = "US")
    {
        split.Listing = new EquityListing
        {
            Id = ListingId,
            Ticker = Ticker,
            MarketCountryCode = country,
        };
        return split;
    }
}
