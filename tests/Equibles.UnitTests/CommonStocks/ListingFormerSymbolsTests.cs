using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;

namespace Equibles.UnitTests.CommonStocks;

public class ListingFormerSymbolsTests
{
    private static readonly EquityListingReference Renamed = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "HWM"
    );
    private static readonly EquityListingReference Holder = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "ARNC"
    );

    private static readonly DateOnly WithinSpan = new(2020, 2, 3);

    private static EquityListingFormerSymbol Span(Guid listingId, string ticker = "ARNC") =>
        new()
        {
            EquityListingId = listingId,
            Ticker = ticker,
            HeldFrom = new DateOnly(2020, 1, 17),
            HeldThrough = new DateOnly(2020, 3, 31),
            EvidenceSource = "test",
        };

    private static Dictionary<string, EquityListingReference> Map(
        params EquityListingReference[] listings
    ) => listings.ToDictionary(listing => listing.ListedTicker, StringComparer.Ordinal);

    [Fact]
    public void Overlay_DateWithinTheSpan_AddsTheFormerSymbolForTheListing()
    {
        var map = Map(Renamed);

        var overlaid = new ListingFormerSymbols([Span(Renamed.EquityListingId)]).Overlay(
            map,
            ListingFormerSymbols.Universe(map),
            map,
            WithinSpan
        );

        overlaid["ARNC"].Should().Be(Renamed with { ListedTicker = "ARNC" });
        overlaid["HWM"].Should().Be(Renamed);
        overlaid.Comparer.Should().BeSameAs(StringComparer.Ordinal);
    }

    [Fact]
    public void Overlay_ListingAdmittedForTheSymbolThatDay_KeepsIt()
    {
        var map = Map(Renamed, Holder);

        var overlaid = new ListingFormerSymbols([Span(Renamed.EquityListingId)]).Overlay(
            map,
            ListingFormerSymbols.Universe(map),
            map,
            WithinSpan
        );

        overlaid.Should().BeSameAs(map);
        overlaid["ARNC"].Should().Be(Holder);
    }

    [Fact]
    public void Overlay_TwoListingsSpansReachTheDate_AddsNeither()
    {
        var other = new EquityListingReference(Guid.NewGuid(), Guid.NewGuid(), "ARCO");
        var map = Map(Renamed, other);

        var overlaid = new ListingFormerSymbols([
            Span(Renamed.EquityListingId),
            Span(other.EquityListingId),
        ]).Overlay(map, ListingFormerSymbols.Universe(map), map, WithinSpan);

        overlaid.Should().BeSameAs(map);
    }

    [Fact]
    public void Overlay_DateOutsideTheSpan_ReturnsTheSameMap()
    {
        var map = Map(Renamed);

        new ListingFormerSymbols([Span(Renamed.EquityListingId)])
            .Overlay(map, ListingFormerSymbols.Universe(map), map, new DateOnly(2020, 4, 1))
            .Should()
            .BeSameAs(map);
    }

    [Fact]
    public void Overlay_ListingOutsideTheImportsUniverse_AddsNothing()
    {
        var map = Map(Holder with { ListedTicker = "AAPL" });

        new ListingFormerSymbols([Span(Renamed.EquityListingId)])
            .Overlay(map, ListingFormerSymbols.Universe(map), map, WithinSpan)
            .Should()
            .BeSameAs(map);
    }

    [Fact]
    public void Overlay_SymbolHeldByAListingOutsideTheMap_AddsNothing()
    {
        // An import filtered to the renamed listing still leaves the symbol to today's holder.
        var map = Map(Renamed);

        new ListingFormerSymbols([Span(Renamed.EquityListingId)])
            .Overlay(map, ListingFormerSymbols.Universe(map), Map(Renamed, Holder), WithinSpan)
            .Should()
            .BeSameAs(map);
    }

    [Fact]
    public void Overlay_RangeTheSpanHoldsOnlyInPart_AddsNothing()
    {
        // A week whose last days fall after the span mixes the listing's rows with another's.
        var map = Map(Renamed);

        new ListingFormerSymbols([Span(Renamed.EquityListingId)])
            .Overlay(
                map,
                ListingFormerSymbols.Universe(map),
                map,
                new DateOnly(2020, 3, 30),
                new DateOnly(2020, 4, 5)
            )
            .Should()
            .BeSameAs(map);
    }

    [Fact]
    public void LastUnderAnotherSymbol_CountsOnlyTheListingsOtherSymbols()
    {
        var id = Renamed.EquityListingId;
        var former = new ListingFormerSymbols([Span(id), Span(id, "HWMB")]);

        former.LastUnderAnotherSymbol(id, "HWM").Should().Be(new DateOnly(2020, 3, 31));
        former.LastUnderAnotherSymbol(Holder.EquityListingId, "HWM").Should().BeNull();
        new ListingFormerSymbols([Span(id, "HWMB")])
            .LastUnderAnotherSymbol(id, "HWM-B")
            .Should()
            .BeNull();
    }
}
