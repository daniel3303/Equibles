using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.CommonStocks;

public class UsListingIdTests
{
    private const string Id = "2941c5b6-02bc-4810-a9ee-bba26eb5b3dd";

    // An ID can never pass for a ticker or a venue symbol, so accepting it in the ticker slot changes no other request.
    [Theory]
    [InlineData(Id)]
    [InlineData("  2941C5B6-02BC-4810-A9EE-BBA26EB5B3DD ")]
    public void TryParse_AnId_IsNoTickerAndNoVenueSymbol(string symbol)
    {
        UsListingId.TryParse(symbol, out var listingId).Should().BeTrue();

        listingId.Should().Be(Guid.Parse(Id));
        TickerNormalizer.Normalize(symbol).Should().BeNull();
        EquityListingSymbol.TryParse(symbol, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("LO")]
    [InlineData("XPAR:AIR")]
    [InlineData("2941c5b602bc4810a9eebba26eb5b3dd")]
    [InlineData("{2941c5b6-02bc-4810-a9ee-bba26eb5b3dd}")]
    [InlineData("2941c5b6-02bc-4810-a9ee-bba26eb5b3d")]
    [InlineData("2941c5b6-02bc-4810-a9ee-bba26eb5b3dz")]
    public void TryParse_AnythingElse_IsNoId(string symbol) =>
        UsListingId.TryParse(symbol, out _).Should().BeFalse();

    [Fact]
    public void Describe_SaysWhatBecameOfTheListing()
    {
        var listing = new EquityListing
        {
            Id = Guid.Parse(Id),
            Ticker = "TWTR",
            Active = true,
        };
        UsListingId
            .Describe("Twitter, Inc.", listing)
            .Should()
            .Be($"Twitter, Inc. (TWTR), active, listing ID {Id}");

        listing.Active = false;
        UsListingId
            .Describe("Twitter, Inc.", listing)
            .Should()
            .Be($"Twitter, Inc. (TWTR), delisted, no date on record, listing ID {Id}");

        listing.DelistedOn = new DateOnly(2022, 10, 31);
        UsListingId
            .Describe("Twitter, Inc.", listing)
            .Should()
            .Be($"Twitter, Inc. (TWTR), delisted on 2022-10-31, listing ID {Id}");
    }

    [Theory]
    [InlineData(false, "META", "now listed as META")]
    [InlineData(false, "FB", "delisted on 2022-06-08")]
    [InlineData(false, " ", "delisted on 2022-06-08")]
    [InlineData(true, "META", "active")]
    public void Describe_NamesTheCurrentTickerOfAnEndedListingUnderAnotherOne(
        bool active,
        string currentUsTicker,
        string status
    )
    {
        var listing = new EquityListing
        {
            Id = Guid.Parse(Id),
            Ticker = "FB",
            Active = active,
            DelistedOn = active ? null : new DateOnly(2022, 6, 8),
        };

        UsListingId
            .Describe("Meta Platforms, Inc.", listing, currentUsTicker)
            .Should()
            .Be($"Meta Platforms, Inc. (FB), {status}, listing ID {Id}");
    }
}
