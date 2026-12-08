using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.CommonStocks;

// Every save that moves a company's presentation records the move, and a move onto a line of another currency, unit or
// security withholds the stored market cap in that same save, whichever writer moved it.
[Collection(ParadeDbCollection.Name)]
public class EquityPresentationMoveRecorderTests : ParadeDbMcpTestBase
{
    public EquityPresentationMoveRecorderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // Recorded 2026-12-08: Flagship Communities' units, 539.6M stated in dollars on its Toronto -U line, move to its
    // Canadian dollar line. The rule moves only the navigation, as the reconciler and importer do.
    [Fact]
    public async Task AMoveToAnotherCurrency_IsRecordedAndWithholdsTheCapInTheSameSave()
    {
        var issuer = new EquityIssuer
        {
            Name = "Flagship Communities Real Estate Investment Trust",
        };
        var units = new EquitySecurity
        {
            Issuer = issuer,
            Isin = "CA33843T1084",
            SecurityType = EquitySecurityKind.TrustUnit,
            SharesOutstanding = 24_979_467,
            MarketCapitalization = 539_556_487.2,
        };
        issuer.Securities.Add(units);
        var dollars = Line(units, "CA", "XTSE", "MHC.U", "USD");
        var canadian = Line(units, "CA", "XTSE", "MHC.UN", "CAD");
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = dollars };
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        EquityPresentationRule
            .Apply([issuer], [], EquityMarketCatalog.MarketCurrencies)
            .Should()
            .Be(1);
        await DbContext.SaveChangesAsync();

        DbContext.ChangeTracker.Clear();
        var move = await DbContext.Set<EquityPresentationMove>().SingleAsync();
        (move.EquityIssuerId, move.FromListingId, move.ToListingId)
            .Should()
            .Be((issuer.Id, dollars.Id, canadian.Id));
        (move.WithheldSharesOutstanding, move.WithheldMarketCapitalization, move.SettledAt)
            .Should()
            .Be((24_979_467L, 539_556_487.2, (DateTime?)null));
        var stored = await DbContext.Set<EquitySecurity>().SingleAsync();
        (stored.SharesOutstanding, stored.MarketCapitalization).Should().Be((24_979_467L, 0d));
        var former = await new EquityPresentationMoveRepository(DbContext)
            .GetFormerPresentations()
            .ToListAsync();
        var formerLine = former.Should().ContainSingle().Subject;
        (formerLine.ListingId, formerLine.EquityIssuerId).Should().Be((dollars.Id, issuer.Id));
    }

    // The SEC sync presents a company's U.S. line through UsEquityDirectory and saves synchronously; a euro pair stated on
    // its Paris line must not stand beside the dollar line.
    [Fact]
    public void AMoveToTheUsLineOfTheSameShare_SavedSynchronously_WithholdsTheCap()
    {
        var issuer = new EquityIssuer { Name = "Venue Plc", Cik = "0009990002" };
        var share = new EquitySecurity
        {
            Issuer = issuer,
            Isin = "NL0000235190",
            SharesOutstanding = 790_000_000,
            MarketCapitalization = 120_000_000_000,
        };
        issuer.Securities.Add(share);
        var paris = Line(share, "FR", "XPAR", "VEN", "EUR");
        var us = new EquityListing
        {
            Security = share,
            Ticker = "VENPF",
            MarketCountryCode = "US",
            Active = true,
            IsDirectoryListed = true,
        };
        share.Listings.Add(us);
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = paris };
        DbContext.Add(issuer);
        DbContext.SaveChanges();

        UsEquityDirectory.SelectPrimary(issuer, "VENPF");
        DbContext.SaveChanges();

        DbContext.ChangeTracker.Clear();
        var move = DbContext.Set<EquityPresentationMove>().Single();
        (move.FromListingId, move.ToListingId, move.WithheldMarketCapitalization)
            .Should()
            .Be((paris.Id, us.Id, (double?)120_000_000_000));
        DbContext.Set<EquitySecurity>().Single().MarketCapitalization.Should().Be(0);
    }

    // An extended-session line yields to the regular line of its own share in the same currency and unit: the stored pair
    // still prices the presented line, so the move is recorded and the cap stands.
    [Fact]
    public async Task AMoveWithinOneShareCurrencyAndUnit_IsRecordedAndKeepsTheCap()
    {
        var issuer = new EquityIssuer { Name = "Milan Test S.p.A." };
        var share = new EquitySecurity
        {
            Issuer = issuer,
            Isin = "IT0003132476",
            SharesOutstanding = 3_000_000_000,
            MarketCapitalization = 45_000_000_000,
        };
        issuer.Securities.Add(share);
        var evening = Line(share, "IT", "MTAH", "MTE", "EUR");
        var regular = Line(share, "IT", "XMIL", "MTE", "EUR");
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = evening };
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();

        EquityPresentationRule
            .Apply([issuer], ["MTAH"], EquityMarketCatalog.MarketCurrencies)
            .Should()
            .Be(1);
        await DbContext.SaveChangesAsync();
        await DbContext.SaveChangesAsync();

        DbContext.ChangeTracker.Clear();
        var move = await DbContext.Set<EquityPresentationMove>().SingleAsync();
        (move.FromListingId, move.ToListingId, move.WithheldMarketCapitalization)
            .Should()
            .Be((evening.Id, regular.Id, (double?)null));
        var kept = await DbContext.Set<EquitySecurity>().SingleAsync();
        kept.MarketCapitalization.Should().Be(45_000_000_000);
    }

    // Flagship moves to its Canadian dollar line and back before any pass restores the dollar pair the first move
    // withheld: the move back carries that pair, which the first move's settling would otherwise drop.
    [Fact]
    public async Task AMoveBackBeforeTheWithheldPairIsRestored_CarriesThePairIntoTheNewMove()
    {
        var (issuer, dollars, canadian) = await SeedFlagship();
        EquityPresentationRule.Apply([issuer], [], EquityMarketCatalog.MarketCurrencies);
        await DbContext.SaveChangesAsync();

        issuer.Presentation.Listing = dollars;
        await DbContext.SaveChangesAsync();

        DbContext.ChangeTracker.Clear();
        var moves = await DbContext
            .Set<EquityPresentationMove>()
            .OrderBy(move => move.MovedAt)
            .ToListAsync();
        moves
            .Select(move => (move.FromListingId, move.ToListingId))
            .Should()
            .Equal((dollars.Id, canadian.Id), (canadian.Id, dollars.Id));
        moves[0].SettledAt.Should().NotBeNull();
        var carried = moves[1];
        (carried.WithheldSharesOutstanding, carried.WithheldMarketCapitalization, carried.SettledAt)
            .Should()
            .Be((24_979_467L, 539_556_487.2, (DateTime?)null));
        (await DbContext.Set<EquitySecurity>().SingleAsync()).MarketCapitalization.Should().Be(0);
    }

    // A writer that replaces the presentation row in one save, rather than moving it, still moves the company.
    [Fact]
    public async Task AReplacedPresentationRow_IsRecordedAndWithholdsTheCap()
    {
        var (issuer, dollars, canadian) = await SeedFlagship();

        DbContext.Remove(issuer.Presentation);
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = canadian };
        await DbContext.SaveChangesAsync();

        DbContext.ChangeTracker.Clear();
        var move = await DbContext.Set<EquityPresentationMove>().SingleAsync();
        (move.FromListingId, move.ToListingId, move.WithheldMarketCapitalization)
            .Should()
            .Be((dollars.Id, canadian.Id, (double?)539_556_487.2));
        (await DbContext.Set<EquitySecurity>().SingleAsync()).MarketCapitalization.Should().Be(0);
        var presentation = await DbContext.Set<EquityIssuerPresentation>().SingleAsync();
        presentation.EquityListingId.Should().Be(canadian.Id);
    }

    private async Task<(EquityIssuer, EquityListing, EquityListing)> SeedFlagship()
    {
        var issuer = new EquityIssuer { Name = "Flagship Communities REIT" };
        var units = new EquitySecurity
        {
            Issuer = issuer,
            Isin = "CA33843T1084",
            SecurityType = EquitySecurityKind.TrustUnit,
            SharesOutstanding = 24_979_467,
            MarketCapitalization = 539_556_487.2,
        };
        issuer.Securities.Add(units);
        var dollars = Line(units, "CA", "XTSE", "MHC.U", "USD");
        var canadian = Line(units, "CA", "XTSE", "MHC.UN", "CAD");
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = dollars };
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return (issuer, dollars, canadian);
    }

    private static EquityListing Line(
        EquitySecurity security,
        string country,
        string mic,
        string ticker,
        string currency
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            Ticker = ticker,
            MarketIdentifierCode = mic,
            MarketCountryCode = country,
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.test/directory",
            Active = true,
            IsDirectoryListed = true,
        };
        security.Listings.Add(listing);
        return listing;
    }
}
