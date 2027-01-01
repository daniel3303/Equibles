using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

public class PriceSeriesSplitScopeTests
{
    private static readonly DateOnly LegacyDate = new(2025, 1, 2);
    private static readonly DateOnly PrimaryDate = new(2025, 2, 3);
    private static readonly DateOnly SecondaryDate = new(2025, 3, 4);

    [Fact]
    public void ForListing_Primary_IncludesOnlyExactAttribution()
    {
        var result = PriceSeriesSplitScope.ForListing(
            Splits(),
            primaryTicker: "BRK-A",
            listedTicker: "brk-a"
        );

        result.Select(split => split.EffectiveDate).Should().Equal(PrimaryDate);
    }

    [Fact]
    public void ForListing_Secondary_IncludesOnlyItsExactAttribution()
    {
        var result = PriceSeriesSplitScope.ForListing(
            Splits(),
            primaryTicker: "BRK-A",
            listedTicker: "BRK-B"
        );

        result.Select(split => split.EffectiveDate).Should().Equal(SecondaryDate);
    }

    // A split that names only the ticker is the line's when it alone held the ticker that day.
    [Fact]
    public void OfLine_TakesATickerOnlySplitOnlyWhileTheLineHeldTheTicker()
    {
        var line = new EquityListing { Ticker = "BACK", MarketCountryCode = "US" };
        var closed = new UsListingDays(null, new DateOnly(2009, 3, 2));
        var current = new UsListingDays(new DateOnly(2020, 1, 2), null);
        StockSplit[] splits =
        [
            new() { PriceSeriesTicker = "BACK", EffectiveDate = new DateOnly(2008, 6, 1) },
            new() { PriceSeriesTicker = "BACK", EffectiveDate = new DateOnly(2015, 6, 1) },
            new() { PriceSeriesTicker = "BACK", EffectiveDate = new DateOnly(2022, 6, 1) },
            new() { PriceSeriesTicker = "OTHER", EffectiveDate = new DateOnly(2022, 6, 2) },
        ];

        PriceSeriesSplitScope
            .OfLine(splits, line, closed with { Siblings = [current] })
            .Should()
            .Equal(splits[0], splits[3]);
        PriceSeriesSplitScope
            .OfLine(splits, line, current with { Siblings = [closed] })
            .Should()
            .Equal(splits[2], splits[3]);

        // Beside a sibling of no known date nobody can say whose split it was: no ratio, and the basis stays unresolved.
        var shared = PriceSeriesSplitScope.OfLine(
            [splits[2]],
            line,
            current with
            {
                Siblings = [UsListingDays.Open],
            }
        );
        PriceSeriesSplitScope.ForListing(shared, "BACK", "BACK").Should().BeEmpty();
        PriceSeriesSplitScope
            .HasUnresolvedBasis(shared, "BACK", new DateOnly(2021, 1, 4))
            .Should()
            .BeTrue();
    }

    private static StockSplit[] Splits() =>
        [
            new StockSplit { PriceSeriesTicker = null, EffectiveDate = LegacyDate },
            new StockSplit { PriceSeriesTicker = "BRK-A", EffectiveDate = PrimaryDate },
            new StockSplit { PriceSeriesTicker = "BRK-B", EffectiveDate = SecondaryDate },
            new StockSplit
            {
                PriceSeriesTicker = "BRK-C",
                EffectiveDate = new DateOnly(2025, 4, 5),
            },
        ];

    [Fact]
    public void NativeListing_RetainsRenameIdentityAndSeparatesEqualVenueSymbols()
    {
        var domestic = NativeSplit("US", "CURRENT");
        domestic.PriceSeriesTicker = "OLD";
        var foreign = NativeSplit("PT", "CURRENT");
        StockSplit[] events = [domestic, foreign, new() { PriceSeriesTicker = null }];

        PriceSeriesSplitScope.ForListing(events, "CURRENT", "CURRENT").Should().Equal(domestic);
        PriceSeriesSplitScope
            .ForListing(events, foreign.EquityListingId.Value)
            .Should()
            .Equal(foreign);
        SplitBasisResolver
            .TryResolveFactor(
                new DateOnly(2024, 1, 1),
                events[..2],
                null,
                "CURRENT",
                [],
                out var factor
            )
            .Should()
            .BeTrue();
        factor.Should().Be(2);
    }

    [Fact]
    public void EqualUsSymbols_RefuseUnqualifiedScopeAndBasis()
    {
        StockSplit[] events = [NativeSplit("US", "SAME"), NativeSplit("US", "SAME")];

        PriceSeriesSplitScope.ForListing(events, "SAME", "SAME").Should().BeEmpty();
        SplitBasisResolver
            .TryResolveFactor(new DateOnly(2024, 1, 1), events, null, "SAME", [], out var factor)
            .Should()
            .BeFalse();
        factor.Should().Be(1);
        PriceSeriesSplitScope
            .ForListing(events, events[0].EquityListingId.Value)
            .Should()
            .Equal(events[0]);
    }

    private static StockSplit NativeSplit(string country, string ticker)
    {
        var listing = new EquityListing { Ticker = ticker, MarketCountryCode = country };
        return new StockSplit
        {
            Listing = listing,
            EquityListingId = listing.Id,
            PriceSeriesTicker = ticker,
            EffectiveDate = new DateOnly(2025, 1, 1),
            Numerator = 2,
            Denominator = 1,
            PriceAdjustmentAppliedTime = new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc),
        };
    }

    [Fact]
    public void UnknownAttribution_BoundsPricesWithoutSupplyingARestatementRatio()
    {
        var unknown = new StockSplit
        {
            EffectiveDate = LegacyDate,
            Numerator = 20,
            Denominator = 1,
        };
        var own = NativeSplit("US", "CURRENT");
        var foreign = NativeSplit("PT", "CURRENT");
        StockSplit[] events = [unknown, own, foreign];

        PriceSeriesSplitScope.ForPriceComparison(events, "CURRENT").Should().Equal(unknown, own);
        PriceSeriesSplitScope.ForPriceComparison(events, "SIBLING").Should().Equal(unknown);
        PriceSeriesSplitScope.ForListing(events, own.EquityListingId.Value).Should().Equal(own);
    }

    [Fact]
    public void DuplicateBeforeObservation_DoesNotSuppressAValidLaterSplit()
    {
        var oldNative = NativeSplit("US", "CURRENT");
        oldNative.EffectiveDate = new DateOnly(2024, 1, 1);
        var oldUnresolved = new StockSplit
        {
            PriceSeriesTicker = "CURRENT",
            EffectiveDate = oldNative.EffectiveDate,
            Numerator = 2,
            Denominator = 1,
        };
        var later = NativeSplit("US", "CURRENT");
        later.Listing = oldNative.Listing;
        later.EquityListingId = oldNative.EquityListingId;
        later.EffectiveDate = new DateOnly(2026, 1, 1);
        StockSplit[] events = [oldNative, oldUnresolved, later];
        var observedOn = new DateOnly(2025, 1, 1);
        PriceSeriesSplitScope.HasUnresolvedBasis(events, "CURRENT", observedOn).Should().BeFalse();
        var scoped = PriceSeriesSplitScope.ForListing(events, "CURRENT", "CURRENT");
        scoped.Should().Equal(later);
        SplitAdjustment.ShareCountFactor(observedOn, scoped).Should().Be(2);
        PriceSeriesSplitScope
            .HasUnresolvedBasis(events, "CURRENT", new DateOnly(2023, 1, 1))
            .Should()
            .BeTrue();
    }

    // A venue series must not cross its own split or one whose listing is unknown; a sibling listing's split is not its boundary.
    [Fact]
    public void ForPriceComparison_Venue_KeepsItsOwnAndUnattributedSplits()
    {
        var venue = NativeSplit("FR", "AIR");
        var sibling = NativeSplit("US", "AIR");
        var unattributed = new StockSplit { PriceSeriesTicker = "AIR", EffectiveDate = LegacyDate };
        var orphaned = new StockSplit
        {
            EquityListingId = Guid.NewGuid(),
            PriceSeriesTicker = "AIR",
            EffectiveDate = PrimaryDate,
        };
        StockSplit[] events = [venue, sibling, unattributed, orphaned];

        PriceSeriesSplitScope
            .ForPriceComparison(events, venue.EquityListingId.Value)
            .Should()
            .BeEquivalentTo([venue, unattributed, orphaned]);
    }
}
