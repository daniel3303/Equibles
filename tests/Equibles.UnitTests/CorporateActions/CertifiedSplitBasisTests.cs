using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

public class CertifiedSplitBasisTests
{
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

    private static ComparablePriceWindow Window(params StockSplit[] splits) =>
        CertifiedSplitBasis.WindowOnEvidence(Start, End, splits, splits, ListingId);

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
}
