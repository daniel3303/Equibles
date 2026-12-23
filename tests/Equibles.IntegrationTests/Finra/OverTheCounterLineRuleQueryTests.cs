using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using static Equibles.IntegrationTests.Finra.OverTheCounterLineSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// The one question the importer and every reader ask: whether FINRA's record of a symbol for a
/// date belongs to the over-the-counter line that carries the symbol today.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class OverTheCounterLineRuleQueryTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-60);

    public OverTheCounterLineRuleQueryTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData("DUALB", "DUALB")]
    [InlineData("DUALB", "DUAL-B")]
    [InlineData("DUALB", "DUAL.B")]
    [InlineData("DUAL-B", "DUALB")]
    public async Task Takes_NothingWhileAnActiveUsListingHoldsTheSymbolUnderAnySpelling(
        string symbol,
        string usTicker
    )
    {
        var line = Line(DbContext, symbol);
        await DbContext.SaveChangesAsync();
        (await Takes(line)).Should().BeTrue();

        Us(DbContext, usTicker);
        await DbContext.SaveChangesAsync();

        (await Takes(line)).Should().BeFalse();
    }

    // FINRA's casing is identity: a lowercase suffix is another security.
    [Fact]
    public async Task Takes_TheRowsOfASymbolThatDiffersInCasing()
    {
        Us(DbContext, "TPrC");
        var line = Line(DbContext, "TPRC");
        await DbContext.SaveChangesAsync();

        (await Takes(line)).Should().BeTrue();
    }

    [Theory]
    [InlineData("RECYC")]
    [InlineData("REC-YC")]
    public async Task Takes_EveryDateButThoseAWithdrawnUsListingHoldsARowFor(string usTicker)
    {
        var line = Line(DbContext, "RECYC");
        Row(DbContext, Us(DbContext, usTicker, active: false), usTicker, Date);
        await DbContext.SaveChangesAsync();

        (await Takes(line)).Should().BeFalse();
        (await Takes(line, Date.AddDays(15))).Should().BeTrue();
    }

    [Fact]
    public async Task Takes_EveryDateButThoseASpanGivesTheSymbolToAnotherListing()
    {
        var line = Line(DbContext, "RECYC");
        DbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = Us(DbContext, "NEWUS"),
                Ticker = "RECYC",
                HeldFrom = Date.AddDays(-400),
                HeldThrough = Date,
                EvidenceSource = ListingFormerSymbolService.EvidenceSource,
            }
        );
        await DbContext.SaveChangesAsync();

        (await Takes(line)).Should().BeFalse();
        (await Takes(line, Date.AddDays(1))).Should().BeTrue();
    }

    [Theory]
    [InlineData("CLSA")]
    [InlineData("CLS.A")]
    public async Task Takes_NothingWhileAnotherLineHoldsTheSymbolUnderAnySpelling(string other)
    {
        var line = Line(DbContext, "CLS-A");
        var sharing = Line(DbContext, other);
        await DbContext.SaveChangesAsync();

        (await Takes(line)).Should().BeFalse();
        (await Takes(sharing)).Should().BeFalse();
    }

    [Fact]
    public async Task Takes_AWithdrawnLinesHistoryUntilAnotherLineCarriesItsSymbol()
    {
        var withdrawn = Line(DbContext, "MOVED", active: false);
        await DbContext.SaveChangesAsync();
        (await Takes(withdrawn)).Should().BeTrue();

        // The successor settles under the same symbol from the day after.
        Line(DbContext, "MOVED", cusip: "999999991");
        await DbContext.SaveChangesAsync();

        (await Takes(withdrawn)).Should().BeFalse();
    }

    [Fact]
    public async Task Load_KnowsEveryLineAndAnswersOnlyForTheOnesAsked()
    {
        var asked = Line(DbContext, "ASKED");
        var other = Line(DbContext, "OTHER");
        var unverified = Line(DbContext, "LEGCY", EquityIdentityState.Legacy);
        Us(DbContext, "USONE");
        await DbContext.SaveChangesAsync();

        var all = await Rule(DbContext).Load(CancellationToken.None);
        var one = await Rule(DbContext).Load(CancellationToken.None, asked);

        all.ListingIds.Should().BeEquivalentTo([asked, other, unverified]);
        all.Claims.Select(line => line.Listing.ListedTicker)
            .Should()
            .BeEquivalentTo("ASKED", "OTHER");
        one.ListingIds.Should().Equal(asked);
        one.Takes(other, Date).Should().BeFalse();
    }

    private async Task<bool> Takes(Guid listingId, DateOnly? date = null) =>
        (await Rule(DbContext).Load(CancellationToken.None, listingId)).Takes(
            listingId,
            date ?? Date
        );
}
