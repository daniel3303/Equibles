using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: register-led claims and second lines never touch each other. A share whose home market still awaits prices is
// not held yet, and a register claim neither takes, moves, reopens, releases nor ends a second line.
public partial class EquitySecondLineImportTests
{
    private static readonly DateOnly RegisterEnd = new(2026, 12, 19);

    [Fact]
    public async Task AShareHomedOnAMarketAwaitingPrices_GainsASecondLineOnceThatMarketOpens()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        var home = await Identities(services).ImportListing(ViennaLine(Bawag, "BG", "WBAH"));
        await SetState(home, EquityIdentityState.Legacy);

        var staged = await Import(services, Xetra);

        staged.SecondLines.Should().Be(Admitted.Length);
        (await XetraLines()).Should().NotContain(line => line.Ticker == "0B2");

        // The first pass after the opening verifies the line.
        await SetState(home, EquityIdentityState.Verified);
        var before = await Companies();

        var open = await Import(services, Xetra);

        (open.SecondLines, open.Imported, open.Failed).Should().Be((Admitted.Length + 1, 1, 0));
        var second = (await XetraLines()).Single(line => line.Ticker == "0B2");
        (second.Active, second.IsSecondLine, second.SecondLineIsin)
            .Should()
            .Be((true, true, Bawag));
        (await Companies()).Should().Be(before);

        (await EndClaim(services, Bawag, "BG", "WBAH")).Should().BeTrue();
        await Import(services, Xetra);

        (await XetraLines()).Single(line => line.Ticker == "0B2").Active.Should().BeFalse();
    }

    // The same share, then another share, on a register market under the second line's own ticker.
    [Theory]
    [InlineData(Nokia)]
    [InlineData(Bawag)]
    public async Task ARegisterLineWithASecondLinesTicker_LeavesItAsItWas(string isin)
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        var second = await SecondLine("NOA3");
        var line = ViennaLine(isin, "NOA3", "WBAH");
        line.TakeSuspendedRegisterTicker = true;

        var id = await Identities(services).ImportListing(line);
        line.MarketIdentifierCode = "WBDM";
        (await Identities(services).ImportListing(line)).Should().Be(id);
        (await EndClaim(services, isin, "NOA3", "WBDM")).Should().BeTrue();

        id.Should().NotBe(second.Id);
        (await SecondLine("NOA3")).Should().BeEquivalentTo(second);
    }

    // A register directory may also state a market that lists second lines.
    [Theory]
    [InlineData("NOA3")]
    [InlineData("NOK1")]
    public async Task ARegisterClaimOnTheSecondLinesVenue_IsRefused(string ticker)
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        var second = await SecondLine("NOA3");
        var claim = ViennaLine(Nokia, ticker, "XETR");
        claim.MarketCountryCode = "DE";

        var write = () => Identities(services).ImportListing(claim);

        await write.Should().ThrowAsync<InvalidDataException>();
        (await XetraLines()).Count.Should().Be(Admitted.Length);
        (await SecondLine("NOA3")).Should().BeEquivalentTo(second);
    }

    // The strongest hold a register can have on a second line: its own claim, on its own market, with the line suspended.
    [Theory]
    [InlineData("take")]
    [InlineData("move")]
    [InlineData("reopen")]
    [InlineData("release")]
    [InlineData("end")]
    public async Task ARegisterClaimBoundToASecondLine_ChangesNothing(string attempt)
    {
        await using var services = Services();
        await SeedHeld();
        var line = ViennaLine(Nokia, "NOKIA", "WBAH");
        var id = await Identities(services).ImportListing(line);
        await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.IsSecondLine, true)
                    .SetProperty(row => row.SecondLineIsin, Nokia)
                    .SetProperty(row => row.IdentityState, EquityIdentityState.Legacy)
                    .SetProperty(row => row.Active, attempt != "reopen")
                    .SetProperty(
                        row => row.DelistedOn,
                        attempt == "reopen" ? RegisterEnd : (DateOnly?)null
                    )
            );
        var before = await Line(id);

        if (attempt == "end")
            (await EndClaim(services, Nokia, "NOKIA", "WBAH")).Should().BeFalse();
        else
        {
            if (attempt == "move")
                line.MarketIdentifierCode = "WBDM";
            if (attempt == "release")
            {
                line = ViennaLine(Bawag, "NOKIA", "WBAH");
                line.TakeSuspendedRegisterTicker = true;
            }
            var write = () => Identities(services).ImportListing(line);
            await write.Should().ThrowAsync<InvalidDataException>();
        }

        (await Line(id)).Should().BeEquivalentTo(before);
    }

    // A line of a market that awaits prices is stored unverified, whichever market of the catalog still does.
    private Task<int> SetState(Guid id, EquityIdentityState state) =>
        DbContext
            .Set<EquityListing>()
            .Where(line => line.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.IdentityState, state));

    private static EquityDirectoryIdentityImporter Identities(ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>());

    private static Task<bool> EndClaim(
        ServiceProvider services,
        string isin,
        string ticker,
        string venue
    )
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var end = new EquityDirectoryWithdrawalInput
        {
            Source = EquityMarketCatalog.RegisterDirectorySource,
            SourceRecordKey = "register:" + isin,
            PayloadJson = "{}",
            MarketCountryCode = "AT",
            MarketIdentifierCode = venue,
            Isin = isin,
            Ticker = ticker,
            ListingIdentifier = "register:" + isin,
            EffectiveEnd = RegisterEnd,
        };
        return new EquityDirectorySnapshotManager(scopes).WithdrawRegisterClaim(
            end,
            (_, _) => Task.FromResult<DateOnly?>(RegisterEnd)
        );
    }

    private static EquityDirectoryListingInput ViennaLine(
        string isin,
        string ticker,
        string venue
    ) =>
        new()
        {
            Source = EquityMarketCatalog.RegisterDirectorySource,
            SourceIssuerIdentifier = Register[isin].Lei,
            SourceSecurityIdentifier = "register:" + isin,
            SourceListingIdentifier = "register:" + isin,
            IssuerName = "Register name of " + isin,
            LegalEntityIdentifier = Register[isin].Lei,
            RelatedIsins = [isin],
            Isin = isin,
            Ticker = ticker,
            MarketIdentifierCode = venue,
            MarketCountryCode = "AT",
            HomeListing = true,
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://registers.esma.europa.eu/" + isin,
            PayloadJson = "{}",
        };

    private async Task<LineState> SecondLine(string ticker) =>
        await Line((await XetraLines()).Single(line => line.Ticker == ticker).Id);

    private async Task<LineState> Line(Guid id)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListing>()
            .Where(line => line.Id == id)
            .Select(line => new LineState(
                line.Id,
                line.EquitySecurityId,
                line.Security.Isin,
                line.Ticker,
                line.MarketIdentifierCode,
                line.Active,
                line.IsDirectoryListed,
                line.IsSecondLine,
                line.SecondLineIsin,
                line.DelistedOn,
                line.IdentityState,
                line.IdentitySourceUrl,
                line.SourceIdentifiers.Count(claim => claim.IsDirectoryListed)
            ))
            .SingleAsync();
    }

    private sealed record LineState(
        Guid Id,
        Guid SecurityId,
        string Isin,
        string Ticker,
        string Venue,
        bool Active,
        bool Listed,
        bool IsSecondLine,
        string SecondLineIsin,
        DateOnly? DelistedOn,
        EquityIdentityState State,
        string SourceUrl,
        int Claims
    );
}
